using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Microsoft.Data.Sqlite;

namespace Canopy.Core.Domain;

public sealed class LedgerService
{
    public static readonly string[] QueueNames =
    [
        "No confirmed owner",
        "Conflicting answers",
        "Review overdue",
        "Confirmed"
    ];

    private readonly LedgerDatabase _database;
    private readonly CanopyConfig _cfg;

    public LedgerService(LedgerDatabase database, CanopyConfig cfg)
    {
        _database = database;
        _cfg = cfg;
    }

    public static string Fingerprint(object value)
    {
        var json = CanonicalJson.Dump(value);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexStringLower(hash);
    }

    public static long GenerateVersion()
    {
        // Keep within IEEE-754 safe integer range (52 bits < 2^53 - 1) for exact JSON/JS round-trips.
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var raw = BitConverter.ToInt64(bytes) & 0x000FFFFFFFFFFFFFL;
        return raw == 0 ? 1 : raw;
    }

    public async Task<int> ScanAsync(ICloudAdapter cloud, CancellationToken ct = default)
    {
        long baseline;
        using (var readConn = _database.Connect())
        {
            baseline = LedgerDatabase.ExecuteScalar<long>(readConn, "SELECT coalesce(max(seq), 0) FROM audit");
        }

        // Finish paging and validate every record before replacing the previous snapshot.
        var groups = new Dictionary<string, List<(ResourceRecord Record, string Label, string Sub)>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var r in cloud.InventoryAsync(ct))
        {
            var rid = ResourceIdValidator.CheckedId(r.Id, _cfg.Subscriptions);
            var sub = (r.SubscriptionId ?? string.Empty).ToLowerInvariant();
            if (rid.Split('/')[2] != sub || !seen.Add(rid))
            {
                throw new ValidationException("Inconsistent resource identity in snapshot");
            }

            var tags = r.Tags ?? new Dictionary<string, string>();
            var name = TagHelpers.GetTag(tags, "workload") ?? r.ResourceGroup;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ValidationException("Resource missing workload tag and resource group");
            }

            var wid = Fingerprint(new[] { sub, name.ToLowerInvariant() })[..24];
            var posture = string.IsNullOrEmpty(r.PublicNetworkAccess) ? "Unknown" : r.PublicNetworkAccess;

            var record = new ResourceRecord
            {
                Id = rid,
                Workload = wid,
                Name = r.Name,
                Kind = r.Type,
                Tags = tags,
                Posture = posture
            };

            if (!groups.TryGetValue(wid, out var list))
            {
                list = new List<(ResourceRecord, string, string)>();
                groups[wid] = list;
            }
            list.Add((record, name, sub));
        }

        using var conn = _database.Connect();
        LedgerDatabase.WithImmediateTransaction(conn, () =>
        {
            var currentSeq = LedgerDatabase.ExecuteScalar<long>(conn, "SELECT coalesce(max(seq), 0) FROM audit");
            if (currentSeq != baseline)
            {
                throw new ConflictException("Ledger changed during discovery. Retry the scan.");
            }

            LedgerDatabase.ExecuteNonQuery(conn, "DELETE FROM resources");

            foreach (var (wid, rows) in groups)
            {
                var sig = ComputeSignature(rows.Select(x => x.Record), _cfg);
                var existingSig = LedgerDatabase.ExecuteScalar<string>(
                    conn,
                    "SELECT signature FROM workloads WHERE id=$id",
                    ("$id", wid));

                if (existingSig is null)
                {
                    LedgerDatabase.ExecuteNonQuery(
                        conn,
                        "INSERT INTO workloads(id, name, sub, revision, signature) VALUES($id, $name, $sub, $rev, $sig)",
                        ("$id", wid),
                        ("$name", rows[0].Label),
                        ("$sub", rows[0].Sub),
                        ("$rev", GenerateVersion()),
                        ("$sig", sig));
                }
                else if (!string.Equals(existingSig, sig, StringComparison.Ordinal))
                {
                    LedgerDatabase.ExecuteNonQuery(
                        conn,
                        "UPDATE workloads SET revision=$rev, signature=$sig, confirmed=NULL, reviewer=NULL WHERE id=$id",
                        ("$rev", GenerateVersion()),
                        ("$sig", sig),
                        ("$id", wid));
                    LedgerDatabase.WriteAudit(
                        conn,
                        "inventory",
                        "review-invalidated",
                        wid,
                        new Dictionary<string, object> { ["reason"] = "membership or evidence changed" });
                }

                foreach (var (rec, _, _) in rows)
                {
                    LedgerDatabase.ExecuteNonQuery(
                        conn,
                        "INSERT INTO resources(id, workload, name, kind, tags, posture) VALUES($id, $wid, $name, $kind, $tags, $posture)",
                        ("$id", rec.Id),
                        ("$wid", rec.Workload),
                        ("$name", rec.Name),
                        ("$kind", rec.Kind),
                        ("$tags", CanonicalJson.Dump(rec.Tags)),
                        ("$posture", rec.Posture));
                }
            }

            LedgerDatabase.ExecuteNonQuery(
                conn,
                "DELETE FROM workloads WHERE id NOT IN (SELECT workload FROM resources)");
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT OR REPLACE INTO meta VALUES('last_scan', $now)",
                ("$now", LedgerDatabase.NowIso()));
            LedgerDatabase.WriteAudit(
                conn,
                "inventory",
                "scan",
                null,
                new Dictionary<string, object>
                {
                    ["resources"] = seen.Count,
                    ["workloads"] = groups.Count
                });
        });

        return seen.Count;
    }

    public WorkloadView GetWorkload(string wid)
    {
        using var conn = _database.Connect();
        return LoadWorkload(conn, wid);
    }

    public WorkloadView GetScopedWorkload(string wid, bool isOps, IReadOnlySet<string> actorTeams)
    {
        var w = GetWorkload(wid);
        if (!isOps && (w.Assigned is null || !actorTeams.Contains(w.Assigned)))
        {
            throw new NotFoundException($"Workload not found: {wid}");
        }
        return w;
    }

    public WorkloadsListResponse ListWorkloads(
        bool isOps,
        IReadOnlySet<string> actorTeams,
        string? query = null,
        string? queue = null)
    {
        var q = (query ?? string.Empty).Trim().ToLowerInvariant();
        var state = (queue ?? string.Empty).Trim();

        using var conn = _database.Connect();
        var ids = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM workloads ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }

        var items = new List<WorkloadView>();
        foreach (var id in ids)
        {
            var w = LoadWorkload(conn, id);
            if (!isOps && (w.Assigned is null || !actorTeams.Contains(w.Assigned)))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(q))
            {
                var teamDisplayName = w.Assigned is not null && _cfg.Teams.TryGetValue(w.Assigned, out var tc)
                    ? tc.Name
                    : string.Empty;
                var candidates = new List<string> { w.Name, w.Assigned ?? string.Empty, teamDisplayName };
                candidates.AddRange(w.Members.Select(m => m.Id));
                candidates.AddRange(w.Members.Select(m => m.Name));

                if (!candidates.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                w.Matches = w.Members
                    .Where(m => m.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                             || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            items.Add(w);
        }

        var counts = QueueNames.ToDictionary(
            label => label,
            label => items.Count(w => string.Equals(w.Status, label, StringComparison.Ordinal)));

        var filtered = string.IsNullOrEmpty(state)
            ? items
            : items.Where(w => string.Equals(w.Status, state, StringComparison.Ordinal)).ToList();

        var lastScan = LedgerDatabase.ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key='last_scan'");

        return new WorkloadsListResponse
        {
            Items = filtered,
            Query = q,
            Queue = state,
            Counts = counts,
            LastScan = lastScan
        };
    }

    public WorkloadView Decide(
        string wid,
        string actor,
        long revision,
        string action,
        string? team,
        string? classification = null,
        string? criticality = null,
        IEnumerable<string>? exclusions = null)
    {
        using var conn = _database.Connect();
        return LedgerDatabase.WithImmediateTransaction(conn, () =>
        {
            var w = LoadWorkload(conn, wid);
            var assignedMembers = w.Assigned is not null && _cfg.Teams.TryGetValue(w.Assigned, out var assignedTeam)
                ? assignedTeam.Members
                : [];
            var ops = _cfg.Operators.Contains(actor, StringComparer.Ordinal);

            if (!assignedMembers.Contains(actor, StringComparer.Ordinal) && !ops)
            {
                throw new ForbiddenException("Review belongs to another team");
            }

            if (w.Revision != revision)
            {
                throw new ConflictException("This review changed. Reload before responding.");
            }

            if (string.IsNullOrEmpty(team) || !_cfg.Teams.ContainsKey(team))
            {
                throw new ValidationException("Select a configured team");
            }

            object detail;
            if (action == "redirect")
            {
                if (string.Equals(team, w.Assigned, StringComparison.Ordinal))
                {
                    throw new ValidationException("Select a different team");
                }

                LedgerDatabase.ExecuteNonQuery(
                    conn,
                    "UPDATE workloads SET team=$team, revision=$rev, confirmed=NULL, reviewer=NULL WHERE id=$id",
                    ("$team", team),
                    ("$rev", GenerateVersion()),
                    ("$id", wid));

                detail = new Dictionary<string, object?>
                {
                    ["from"] = w.Assigned,
                    ["to"] = team
                };
            }
            else if (action == "confirm")
            {
                if (!string.Equals(team, w.Assigned, StringComparison.Ordinal)
                    || !_cfg.Teams[team].Members.Contains(actor, StringComparer.Ordinal))
                {
                    throw new ForbiddenException("A member of the assigned team must confirm");
                }

                var clsVal = string.IsNullOrWhiteSpace(classification) ? "unknown" : classification;
                var critVal = string.IsNullOrWhiteSpace(criticality) ? "unknown" : criticality;

                if ((clsVal != "unknown" && !_cfg.Classification.ContainsKey(clsVal))
                    || (critVal != "unknown" && !_cfg.Criticality.ContainsKey(critVal)))
                {
                    throw new ValidationException("Invalid classification or criticality");
                }

                var memberIds = w.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                var excluded = (exclusions ?? []).ToHashSet(StringComparer.Ordinal);
                if (!excluded.IsProperSubsetOf(memberIds))
                {
                    throw new ValidationException("Select at least one included resource and only listed resources");
                }

                var sortedExcluded = excluded.OrderBy(x => x, StringComparer.Ordinal).ToList();
                LedgerDatabase.ExecuteNonQuery(
                    conn,
                    """
                    UPDATE workloads
                    SET team=$team, classification=$cls, criticality=$crit, exclusions=$excl,
                        confirmed=$now, reviewer=$actor, revision=$rev
                    WHERE id=$id
                    """,
                    ("$team", team),
                    ("$cls", clsVal),
                    ("$crit", critVal),
                    ("$excl", CanonicalJson.Dump(sortedExcluded)),
                    ("$now", LedgerDatabase.NowIso()),
                    ("$actor", actor),
                    ("$rev", GenerateVersion()),
                    ("$id", wid));

                detail = new Dictionary<string, object>
                {
                    ["team"] = team,
                    ["classification"] = clsVal,
                    ["criticality"] = critVal,
                    ["excluded"] = sortedExcluded
                };
            }
            else
            {
                throw new ValidationException("Unknown decision");
            }

            LedgerDatabase.WriteAudit(conn, actor, action, wid, detail);
            return LoadWorkload(conn, wid);
        });
    }

    public async Task<PlanPreviewResponse> CreatePlanAsync(
        ICloudAdapter cloud,
        string wid,
        string actor,
        CancellationToken ct = default)
    {
        if (!_cfg.Operators.Contains(actor, StringComparer.Ordinal))
        {
            throw new ForbiddenException("Operations access required");
        }

        using var conn = _database.Connect();
        return await _database.RunInTransactionAsync(conn, async () =>
        {
            var w = LoadWorkload(conn, wid);
            if (!string.Equals(w.Status, "Confirmed", StringComparison.Ordinal))
            {
                throw new ConflictException("A current team confirmation is required");
            }

            var exclusionSet = w.Exclusions.ToHashSet(StringComparer.Ordinal);
            var desired = GovernedTags(_cfg, w);
            var entries = new List<PlanEntry>();

            foreach (var r in w.Members)
            {
                if (exclusionSet.Contains(r.Id))
                {
                    continue;
                }

                Dictionary<string, string> tags;
                try
                {
                    tags = await cloud.GetTagsAsync(r.Id, ct);
                }
                catch (Exception exc) when (exc is RequestFailedException or UpstreamAzureException or InvalidOperationException or IOException or ArgumentException or KeyNotFoundException)
                {
                    entries.Add(new PlanEntry
                    {
                        Id = r.Id,
                        Unavailable = exc.GetType().Name
                    });
                    continue;
                }

                var changes = new Dictionary<string, string?[]>(StringComparer.Ordinal);
                foreach (var (k, v) in desired)
                {
                    var current = TagHelpers.GetTag(tags, k);
                    if (!string.Equals(current, v, StringComparison.Ordinal))
                    {
                        changes[k] = [current, v];
                    }
                }

                if (changes.Count > 0)
                {
                    var expected = desired.Keys.ToDictionary(
                        k => k,
                        k => TagHelpers.GetTag(tags, k),
                        StringComparer.Ordinal);

                    entries.Add(new PlanEntry
                    {
                        Id = r.Id,
                        Changes = changes,
                        Expected = expected
                    });
                }
            }

            var pid = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT INTO plans(id, workload, revision, created, entries) VALUES($id, $wid, $rev, $created, $entries)",
                ("$id", pid),
                ("$wid", wid),
                ("$rev", w.Revision),
                ("$created", LedgerDatabase.NowIso()),
                ("$entries", CanonicalJson.Dump(entries)));

            return new PlanPreviewResponse
            {
                PlanId = pid,
                Workload = w,
                Entries = entries
            };
        });
    }

    public async Task<ApplyPlanResponse> ApplyPlanAsync(
        ICloudAdapter cloud,
        string pid,
        string actor,
        CancellationToken ct = default)
    {
        if (!_cfg.Operators.Contains(actor, StringComparer.Ordinal))
        {
            throw new ForbiddenException("Operations access required");
        }

        string planWorkloadId;
        long planRevision;
        string planCreated;
        List<PlanEntry> entries;

        using (var readConn = _database.Connect())
        {
            using var cmd = readConn.CreateCommand();
            cmd.CommandText = "SELECT workload, revision, created, entries FROM plans WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", pid);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                throw new NotFoundException($"Plan not found: {pid}");
            }

            planWorkloadId = reader.GetString(0);
            planRevision = reader.GetInt64(1);
            planCreated = reader.GetString(2);
            entries = JsonSerializer.Deserialize<List<PlanEntry>>(reader.GetString(3)) ?? new List<PlanEntry>();
        }

        var results = new List<ApplyOutcome>();
        using var conn = _database.Connect();

        foreach (var item in entries)
        {
            if (item.Unavailable is not null)
            {
                results.Add(new ApplyOutcome
                {
                    ResourceId = item.Id,
                    State = "skipped: preview unavailable"
                });
                continue;
            }

            // Serialize each entry with reviews and inventory. A failed batch remains resumable.
            var outcome = await _database.RunInTransactionAsync(conn, async () =>
            {
                var w = LoadWorkload(conn, planWorkloadId);
                var createdAt = DateTimeOffset.Parse(planCreated);
                if (w.Revision != planRevision
                    || !string.Equals(w.Status, "Confirmed", StringComparison.Ordinal)
                    || createdAt.AddMinutes(15) <= DateTimeOffset.UtcNow)
                {
                    throw new ConflictException("Preview expired or confirmation changed. Preview again.");
                }

                var rid = item.Id;
                var diff = item.Changes ?? new Dictionary<string, string?[]>();
                var expected = item.Expected ?? new Dictionary<string, string?>();
                var desired = GovernedTags(_cfg, w);

                if (!desired.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected.Keys)
                    || diff.Any(kvp => !desired.TryGetValue(kvp.Key, out var dVal) || dVal != kvp.Value[1]))
                {
                    throw new ConflictException("Governance configuration changed. Preview again.");
                }

                string state;
                try
                {
                    var live = await cloud.GetTagsAsync(rid, ct);
                    var nonDiffDrifted = expected
                        .Where(kvp => !diff.ContainsKey(kvp.Key))
                        .Any(kvp => !string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value, StringComparison.Ordinal));

                    if (nonDiffDrifted)
                    {
                        state = "drift: preview again";
                    }
                    else if (diff.All(kvp => string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[1], StringComparison.Ordinal)))
                    {
                        state = "already applied";
                    }
                    else if (diff.Any(kvp => !string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[0], StringComparison.Ordinal)))
                    {
                        state = "drift: preview again";
                    }
                    else
                    {
                        var patchPayload = diff.ToDictionary(
                            kvp => kvp.Key,
                            kvp => kvp.Value[1] ?? string.Empty,
                            StringComparer.Ordinal);
                        await cloud.PatchTagsAsync(rid, patchPayload, ct);
                        live = await cloud.GetTagsAsync(rid, ct);
                        state = diff.All(kvp => string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[1], StringComparison.Ordinal))
                            ? "applied"
                            : "unverified";
                    }

                    if (state is "applied" or "already applied")
                    {
                        LedgerDatabase.ExecuteNonQuery(
                            conn,
                            "UPDATE resources SET tags=$tags WHERE id=$id",
                            ("$tags", CanonicalJson.Dump(live)),
                            ("$id", rid));

                        var updatedMembers = LoadMembers(conn, w.Id);
                        LedgerDatabase.ExecuteNonQuery(
                            conn,
                            "UPDATE workloads SET signature=$sig WHERE id=$id",
                            ("$sig", ComputeSignature(updatedMembers, _cfg)),
                            ("$id", w.Id));
                    }
                }
                catch (Exception exc) when (exc is RequestFailedException or UpstreamAzureException or InvalidOperationException or IOException or ArgumentException or KeyNotFoundException)
                {
                    // Exception messages can contain sensitive request details.
                    state = "failed: " + exc.GetType().Name;
                }

                LedgerDatabase.WriteAudit(
                    conn,
                    actor,
                    "apply",
                    w.Id,
                    new Dictionary<string, object>
                    {
                        ["resource"] = rid,
                        ["result"] = state,
                        ["keys"] = diff.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                        ["plan"] = pid
                    });

                return new ApplyOutcome { ResourceId = rid, State = state };
            });

            results.Add(outcome);
        }

        var finalWorkload = LoadWorkload(conn, planWorkloadId);
        return new ApplyPlanResponse
        {
            PlanId = pid,
            Workload = finalWorkload,
            Results = results
        };
    }

    public AuditResponse GetAudit(long? before = null)
    {
        var cursor = before ?? long.MaxValue;
        using var conn = _database.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seq, at, actor, event, workload, detail FROM audit WHERE seq < $before ORDER BY seq DESC LIMIT 100";
        cmd.Parameters.AddWithValue("$before", cursor);

        var rows = new List<AuditEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new AuditEntry
            {
                Seq = reader.GetInt64(0),
                At = reader.GetString(1),
                Actor = reader.GetString(2),
                Event = reader.GetString(3),
                Workload = reader.IsDBNull(4) ? null : reader.GetString(4),
                Detail = reader.GetString(5)
            });
        }

        return new AuditResponse
        {
            Rows = rows,
            HasMore = rows.Count == 100,
            NextBefore = rows.Count == 100 ? rows[^1].Seq : null
        };
    }

    public static Dictionary<string, string> GovernedTags(CanopyConfig cfg, WorkloadView w)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [cfg.TagKeys.Owner] = w.Team ?? string.Empty
        };

        if (w.Classification is not null && cfg.Classification.ContainsKey(w.Classification))
        {
            result[cfg.TagKeys.Classification] = w.Classification;
        }

        if (w.Criticality is not null && cfg.Criticality.ContainsKey(w.Criticality))
        {
            result[cfg.TagKeys.Criticality] = w.Criticality;
        }

        return result;
    }

    public static string ComputeSignature(IEnumerable<ResourceRecord> rows, CanopyConfig cfg)
    {
        var keys = cfg.TagKeys.Values();
        var items = rows
            .Select(r => new object?[]
            {
                r.Id,
                keys.Select(k => TagHelpers.GetTag(r.Tags, k)).ToArray(),
                r.Posture
            })
            .OrderBy(x => (string)x[0]!, StringComparer.Ordinal)
            .ToList();
        return Fingerprint(items);
    }

    internal WorkloadView LoadWorkload(SqliteConnection conn, string wid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, sub, revision, signature, team, classification, criticality,
                   confirmed, reviewer, exclusions
            FROM workloads
            WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id", wid);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            throw new NotFoundException($"Workload not found: {wid}");
        }

        var w = new WorkloadView
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Sub = reader.GetString(2),
            Revision = reader.GetInt64(3),
            Signature = reader.GetString(4),
            Team = reader.IsDBNull(5) ? null : reader.GetString(5),
            Classification = reader.IsDBNull(6) ? null : reader.GetString(6),
            Criticality = reader.IsDBNull(7) ? null : reader.GetString(7),
            Confirmed = reader.IsDBNull(8) ? null : reader.GetString(8),
            Reviewer = reader.IsDBNull(9) ? null : reader.GetString(9),
            Exclusions = JsonSerializer.Deserialize<List<string>>(reader.GetString(10)) ?? new List<string>()
        };
        reader.Close();

        w.Members = LoadMembers(conn, wid);
        var exclusionSet = w.Exclusions.ToHashSet(StringComparer.Ordinal);

        foreach (var (field, key) in _cfg.TagKeys.AsDictionary())
        {
            var votes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in w.Members)
            {
                if (exclusionSet.Contains(r.Id))
                {
                    continue;
                }

                var val = TagHelpers.GetTag(r.Tags, key);
                if (val is not null)
                {
                    votes[val] = votes.TryGetValue(val, out var c) ? c + 1 : 1;
                }
            }

            var sortedVotes = votes.OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
            w.Evidence[field] = sortedVotes;

            var allowedKeys = field == "owner"
                ? (ICollection<string>)_cfg.Teams.Keys
                : _cfg.GetTaxonomy(field).Keys;

            if (sortedVotes.Count > 1 || sortedVotes.Keys.Any(v => !allowedKeys.Contains(v)))
            {
                w.Conflicts.Add(field);
            }

            string? suggestion = sortedVotes.Count == 1 && allowedKeys.Contains(sortedVotes.Keys.First())
                ? sortedVotes.Keys.First()
                : null;

            switch (field)
            {
                case "owner":
                    w.SuggestedOwner = suggestion;
                    break;
                case "classification":
                    w.SuggestedClassification = suggestion;
                    break;
                case "criticality":
                    w.SuggestedCriticality = suggestion;
                    break;
            }
        }

        w.Assigned = w.Team is not null && _cfg.Teams.ContainsKey(w.Team)
            ? w.Team
            : w.SuggestedOwner;

        var stale = w.Confirmed is not null
            && DateTimeOffset.Parse(w.Confirmed).AddDays(_cfg.ReviewDays) <= DateTimeOffset.UtcNow;

        if (stale)
        {
            w.Status = "Review overdue";
        }
        else if (w.Confirmed is not null)
        {
            w.Status = "Confirmed";
        }
        else if (w.Conflicts.Count > 0)
        {
            w.Status = "Conflicting answers";
        }
        else
        {
            w.Status = "No confirmed owner";
        }

        return w;
    }

    internal static List<ResourceRecord> LoadMembers(SqliteConnection conn, string wid)
    {
        var list = new List<ResourceRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, workload, name, kind, tags, posture FROM resources WHERE workload=$wid ORDER BY id";
        cmd.Parameters.AddWithValue("$wid", wid);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ResourceRecord
            {
                Id = reader.GetString(0),
                Workload = reader.GetString(1),
                Name = reader.GetString(2),
                Kind = reader.GetString(3),
                Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4)) ?? new Dictionary<string, string>(),
                Posture = reader.GetString(5)
            });
        }

        return list;
    }
}
