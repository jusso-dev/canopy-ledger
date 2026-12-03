using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Inventory;
using Canopy.Core.ThreatIntel;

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

    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ThreatIntelService? _threatIntel;

    public LedgerService(
        LedgerDatabase database,
        CanopyConfig cfg,
        Func<DateTimeOffset>? utcNow = null,
        ThreatIntelService? threatIntel = null)
        : this(new SqliteLedgerRepository(database), cfg, utcNow, threatIntel)
    {
    }

    public LedgerService(
        ILedgerRepository repository,
        CanopyConfig cfg,
        Func<DateTimeOffset>? utcNow = null,
        ThreatIntelService? threatIntel = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _threatIntel = threatIntel;
    }

    public ThreatIntelService? ThreatIntel => _threatIntel;

    private string NowIso() =>
        _utcNow().ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss+00:00");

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
        var baseline = _repository.GetMaxAuditSeq();

        // Finish paging and validate every record before replacing the previous snapshot.
        var groups = new Dictionary<string, List<(ResourceRecord Record, string Label, string Sub)>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var computeUnavailable = new HashSet<string>(StringComparer.Ordinal);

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
            var postureDetails = PostureDetails.Create(
                r.PublicNetworkAccess,
                r.PrivateEndpointCount,
                r.NetworkAclDefaultAction,
                r.DefenderRecommendations,
                r.PostureProvenance);

            var record = new ResourceRecord
            {
                Id = rid,
                Workload = wid,
                Name = r.Name,
                Kind = r.Type,
                Tags = tags,
                Posture = postureDetails.PublicNetworkAccess,
                PostureDetails = postureDetails,
                Compute = r.Compute
            };

            if (r.ComputeUnavailable)
            {
                computeUnavailable.Add(rid);
            }

            if (!groups.TryGetValue(wid, out var list))
            {
                list = new List<(ResourceRecord, string, string)>();
                groups[wid] = list;
            }
            list.Add((record, name, sub));
        }

        // Lifecycle + vulnerability enrichment happens before signatures so end-of-life transitions and
        // exposure changes invalidate confirmations. Feed failures degrade per runtime, never fail the scan.
        if (_threatIntel is not null)
        {
            var profiles = groups.Values
                .SelectMany(rows => rows)
                .Select(x => x.Record.Compute)
                .OfType<ComputeProfile>()
                .ToList();
            await _threatIntel.EnrichAsync(profiles, ct);
        }

        _repository.RunInTransaction(tx =>
        {
            var currentSeq = tx.GetMaxAuditSeq();
            if (currentSeq != baseline)
            {
                throw new ConflictException("Ledger changed during discovery. Retry the scan.");
            }

            // Carry forward stored compute profiles when discovery failed, before the snapshot is replaced.
            if (computeUnavailable.Count > 0)
            {
                foreach (var (wid, rows) in groups)
                {
                    if (!rows.Any(x => computeUnavailable.Contains(x.Record.Id)))
                    {
                        continue;
                    }

                    var previous = tx.GetWorkloadMembers(wid).ToDictionary(m => m.Id, m => m.Compute, StringComparer.Ordinal);
                    foreach (var (rec, _, _) in rows)
                    {
                        if (computeUnavailable.Contains(rec.Id) && previous.TryGetValue(rec.Id, out var prior))
                        {
                            rec.Compute = prior;
                        }
                    }
                }
            }

            tx.DeleteAllResources();

            foreach (var (wid, rows) in groups)
            {
                var sig = ComputeSignature(rows.Select(x => x.Record), _cfg);
                var existingSig = tx.GetWorkloadSignature(wid);

                if (existingSig is null)
                {
                    tx.InsertWorkload(wid, rows[0].Label, rows[0].Sub, GenerateVersion(), sig);
                }
                else if (!string.Equals(existingSig, sig, StringComparison.Ordinal))
                {
                    tx.UpdateWorkloadSignatureAndInvalidate(wid, GenerateVersion(), sig);
                    tx.WriteAudit(
                        "inventory",
                        "review-invalidated",
                        wid,
                        new Dictionary<string, object> { ["reason"] = "membership or evidence changed" });
                }

                foreach (var (rec, _, _) in rows)
                {
                    var serializedPosture = PostureDetails.SerializeForStorage(
                        rec.PostureDetails ?? PostureDetails.FromLegacy(rec.Posture));
                    tx.InsertResource(
                        rec.Id,
                        rec.Workload,
                        rec.Name,
                        rec.Kind,
                        CanonicalJson.Dump(rec.Tags),
                        serializedPosture,
                        ComputeProfile.Serialize(rec.Compute));
                }
            }

            tx.DeleteOrphanWorkloads();
            tx.SetMeta("last_scan", NowIso());
            tx.WriteAudit(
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

    public WorkloadView GetWorkload(string wid) => LoadWorkload(wid);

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

        var ids = _repository.GetAllWorkloadIdsOrderedByName();

        var items = new List<WorkloadView>();
        foreach (var id in ids)
        {
            var w = LoadWorkload(id);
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

        var lastScan = _repository.GetMeta("last_scan");

        return new WorkloadsListResponse
        {
            Items = filtered,
            Query = q,
            Queue = state,
            Counts = counts,
            LastScan = lastScan
        };
    }

    /// <summary>Runtime / CVE / exposure landscape across the workloads the actor can see.</summary>
    public ThreatLandscapeResponse GetThreatLandscape(bool isOps, IReadOnlySet<string> actorTeams)
    {
        var visible = new List<WorkloadView>();
        foreach (var id in _repository.GetAllWorkloadIdsOrderedByName())
        {
            var w = LoadWorkload(id);
            if (isOps || (w.Assigned is not null && actorTeams.Contains(w.Assigned)))
            {
                visible.Add(w);
            }
        }

        return ThreatLandscapeBuilder.Build(visible, _cfg, _threatIntel, _repository.GetMeta("last_scan"));
    }

    public WorkloadView Decide(
        string wid,
        string actor,
        long revision,
        string action,
        string? team,
        string? classification = null,
        string? criticality = null,
        IEnumerable<string>? exclusions = null,
        IReadOnlySet<string>? actorTeams = null,
        bool? isOperator = null)
    {
        return _repository.RunInTransaction(tx =>
        {
            var w = LoadWorkload(tx, wid);
            var assignedMembers = w.Assigned is not null && _cfg.Teams.TryGetValue(w.Assigned, out var assignedTeam)
                ? assignedTeam.Members
                : [];
            var ops = isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal);
            var isAssignedMember = (w.Assigned is not null && actorTeams is not null && actorTeams.Contains(w.Assigned))
                || assignedMembers.Contains(actor, StringComparer.Ordinal);

            if (!isAssignedMember && !ops)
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

                tx.UpdateWorkloadRedirect(wid, team, GenerateVersion());

                detail = new Dictionary<string, object?>
                {
                    ["from"] = w.Assigned,
                    ["to"] = team
                };
            }
            else if (action == "confirm")
            {
                var isConfirmTeamMember = (actorTeams is not null && actorTeams.Contains(team))
                    || _cfg.Teams[team].Members.Contains(actor, StringComparer.Ordinal);
                if (!string.Equals(team, w.Assigned, StringComparison.Ordinal)
                    || !isConfirmTeamMember)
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
                tx.UpdateWorkloadConfirm(
                    wid,
                    team,
                    clsVal,
                    critVal,
                    CanonicalJson.Dump(sortedExcluded),
                    NowIso(),
                    actor,
                    GenerateVersion());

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

            tx.WriteAudit(actor, action, wid, detail);
            return LoadWorkload(tx, wid);
        });
    }

    public async Task<PlanPreviewResponse> CreatePlanAsync(
        ICloudAdapter cloud,
        string wid,
        string actor,
        CancellationToken ct = default,
        bool? isOperator = null)
    {
        if (!(isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal)))
        {
            throw new ForbiddenException("Operations access required");
        }

        return await _repository.RunInTransactionAsync(async tx =>
        {
            var w = LoadWorkload(tx, wid);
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
            tx.InsertPlan(
                pid,
                wid,
                w.Revision,
                NowIso(),
                CanonicalJson.Dump(entries));

            return new PlanPreviewResponse
            {
                PlanId = pid,
                Workload = w,
                Entries = entries
            };
        }, ct);
    }

    public async Task<ApplyPlanResponse> ApplyPlanAsync(
        ICloudAdapter cloud,
        string pid,
        string actor,
        CancellationToken ct = default,
        bool? isOperator = null)
    {
        if (!(isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal)))
        {
            throw new ForbiddenException("Operations access required");
        }

        var plan = _repository.GetPlan(pid)
            ?? throw new NotFoundException($"Plan not found: {pid}");

        var planWorkloadId = plan.Workload;
        var planRevision = plan.Revision;
        var planCreated = plan.Created;
        var entries = JsonSerializer.Deserialize<List<PlanEntry>>(plan.EntriesJson) ?? new List<PlanEntry>();

        var results = new List<ApplyOutcome>();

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
            var outcome = await _repository.RunInTransactionAsync(async tx =>
            {
                var w = LoadWorkload(tx, planWorkloadId);
                var createdAt = DateTimeOffset.Parse(planCreated);
                if (w.Revision != planRevision
                    || !string.Equals(w.Status, "Confirmed", StringComparison.Ordinal)
                    || createdAt.AddMinutes(15) <= _utcNow())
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
                        var updatedMembers = w.Members
                            .Select(m => string.Equals(m.Id, rid, StringComparison.Ordinal)
                                ? new ResourceRecord
                                {
                                    Id = m.Id,
                                    Workload = m.Workload,
                                    Name = m.Name,
                                    Kind = m.Kind,
                                    Tags = live,
                                    Posture = m.Posture,
                                    PostureDetails = m.PostureDetails,
                                    Compute = m.Compute
                                }
                                : m)
                            .ToList();

                        tx.UpdateResourceTagsAndWorkloadSignature(
                            rid,
                            CanonicalJson.Dump(live),
                            w.Id,
                            ComputeSignature(updatedMembers, _cfg));
                    }
                }
                catch (Exception exc) when (exc is RequestFailedException or UpstreamAzureException or InvalidOperationException or IOException or ArgumentException or KeyNotFoundException)
                {
                    // Exception messages can contain sensitive request details.
                    state = "failed: " + exc.GetType().Name;
                }

                tx.WriteAudit(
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
            }, ct);

            results.Add(outcome);
        }

        var finalWorkload = LoadWorkload(planWorkloadId);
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
        var rows = _repository.GetAuditRows(cursor, 100);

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
            .Select(r =>
            {
                var details = r.PostureDetails ?? PostureDetails.ParseStored(r.Posture);
                var item = new List<object?>
                {
                    r.Id,
                    keys.Select(k => TagHelpers.GetTag(r.Tags, k)).ToArray(),
                    details.PublicNetworkAccess,
                    details.PrivateEndpointCount,
                    details.NetworkAclDefaultAction,
                    details.DefenderRecommendations
                };

                // Appended only for compute resources so non-compute signatures stay stable across upgrades.
                if (r.Compute is not null)
                {
                    item.Add(r.Compute.SignatureMaterial());
                }

                return item.ToArray();
            })
            .OrderBy(x => (string)x[0]!, StringComparer.Ordinal)
            .ToList();
        return Fingerprint(items);
    }

    internal WorkloadView LoadWorkload(string wid)
    {
        var row = _repository.GetWorkloadRow(wid)
            ?? throw new NotFoundException($"Workload not found: {wid}");
        var members = _repository.GetWorkloadMembers(wid);
        return BuildWorkloadView(row, members);
    }

    internal WorkloadView LoadWorkload(ILedgerTransaction tx, string wid)
    {
        var row = tx.GetWorkloadRow(wid)
            ?? throw new NotFoundException($"Workload not found: {wid}");
        var members = tx.GetWorkloadMembers(wid);
        return BuildWorkloadView(row, members);
    }

    private WorkloadView BuildWorkloadView(WorkloadRow row, List<ResourceRecord> members)
    {
        foreach (var member in members)
        {
            var details = member.PostureDetails is not null
                ? PostureDetails.Create(
                    member.PostureDetails.PublicNetworkAccess,
                    member.PostureDetails.PrivateEndpointCount,
                    member.PostureDetails.NetworkAclDefaultAction,
                    member.PostureDetails.DefenderRecommendations,
                    member.PostureDetails.Provenance)
                : PostureDetails.ParseStored(member.Posture);
            member.PostureDetails = details;
            member.Posture = details.PublicNetworkAccess;
        }

        var w = new WorkloadView
        {
            Id = row.Id,
            Name = row.Name,
            Sub = row.Sub,
            Revision = row.Revision,
            Signature = row.Signature,
            Team = row.Team,
            Classification = row.Classification,
            Criticality = row.Criticality,
            Confirmed = row.Confirmed,
            Reviewer = row.Reviewer,
            Exclusions = JsonSerializer.Deserialize<List<string>>(row.ExclusionsJson) ?? new List<string>(),
            Members = members
        };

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

        if (w.Members.Any(m => m.Compute is not null))
        {
            w.Risk = WorkloadRisk.Combine(w.Members
                .Where(m => !exclusionSet.Contains(m.Id))
                .Select(m => m.Compute));
        }

        w.Assigned = w.Team is not null && _cfg.Teams.ContainsKey(w.Team)
            ? w.Team
            : w.SuggestedOwner;

        var stale = w.Confirmed is not null
            && DateTimeOffset.Parse(w.Confirmed).AddDays(_cfg.ReviewDays) <= _utcNow();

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
}
