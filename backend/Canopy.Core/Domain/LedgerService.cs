using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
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
    public static readonly string[] QueueNames = ["No confirmed owner", "Conflicting answers", "Review overdue", "Confirmed"];
    private static readonly JsonWriterOptions WriterOpts = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record CachedEntry(WorkloadView Base, DateTimeOffset? ConfirmedAt);
    private sealed record SnapshotCache(string Stamp, string? LastScan, List<CachedEntry> Entries);
    private sealed record LandscapeCache(string Stamp, string ScopeKey, ThreatLandscapeResponse Response);

    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ThreatIntelService? _threatIntel;
    private volatile SnapshotCache? _cache;
    private volatile LandscapeCache? _landscapeCache;

    public LedgerService(LedgerDatabase database, CanopyConfig cfg, Func<DateTimeOffset>? utcNow = null, ThreatIntelService? threatIntel = null)
        : this(new SqliteLedgerRepository(database), cfg, utcNow, threatIntel) { }

    public LedgerService(ILedgerRepository repository, CanopyConfig cfg, Func<DateTimeOffset>? utcNow = null, ThreatIntelService? threatIntel = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _threatIntel = threatIntel;
    }

    public ThreatIntelService? ThreatIntel => _threatIntel;
    private string NowIso() => _utcNow().ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    public static string Fingerprint(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Dump(value))));

    public static long GenerateVersion()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var raw = BitConverter.ToInt64(bytes) & 0x000FFFFFFFFFFFFFL;
        return raw == 0 ? 1 : raw;
    }

    public async Task<int> ScanAsync(ICloudAdapter cloud, CancellationToken ct = default)
    {
        var baseline = _repository.GetMaxAuditSeq();
        var groups = new Dictionary<string, List<(ResourceRecord Record, string Label, string Sub)>>(StringComparer.Ordinal);
        var widCache = new Dictionary<(string Sub, string NameLower), string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var computeUnavailable = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var r in cloud.InventoryAsync(ct))
        {
            var rid = ResourceIdValidator.CheckedId(r.Id, _cfg.Subscriptions);
            var sub = (r.SubscriptionId ?? string.Empty).ToLowerInvariant();
            if (rid.Split('/')[2] != sub || !seen.Add(rid))
                throw new ValidationException("Inconsistent resource identity in snapshot");

            var tags = r.Tags ?? new Dictionary<string, string>();
            var name = TagHelpers.GetTag(tags, "workload") ?? r.ResourceGroup;
            if (string.IsNullOrWhiteSpace(name))
                throw new ValidationException("Resource missing workload tag and resource group");

            var nameLower = name.ToLowerInvariant();
            if (!widCache.TryGetValue((sub, nameLower), out var wid))
                widCache[(sub, nameLower)] = wid = FingerprintPair(sub, nameLower)[..24];

            var details = PostureDetails.Create(r.PublicNetworkAccess, r.PrivateEndpointCount, r.NetworkAclDefaultAction, r.DefenderRecommendations, r.PostureProvenance);
            var record = new ResourceRecord
            {
                Id = rid, Workload = wid, Name = r.Name, Kind = r.Type, Tags = tags,
                Posture = details.PublicNetworkAccess, PostureDetails = details, Compute = r.Compute
            };

            if (r.ComputeUnavailable) computeUnavailable.Add(rid);
            if (!groups.TryGetValue(wid, out var list)) groups[wid] = list = [];
            list.Add((record, name, sub));
        }

        if (_threatIntel is not null)
            await _threatIntel.EnrichAsync(groups.Values.SelectMany(rows => rows).Select(x => x.Record.Compute).OfType<ComputeProfile>().ToList(), ct);

        var scanTime = NowIso();
        var fullHash = computeUnavailable.Count == 0 ? ComputeFullSnapshotHash(groups) : null;
        var rewrote = true;

        _repository.RunInTransaction(tx =>
        {
            if (tx.GetMaxAuditSeq() != baseline)
                throw new ConflictException("Ledger changed during discovery. Retry the scan.");

            // Fast path: when incoming resources, tags, posture, compute, lifecycle, and CVEs are byte-for-byte identical,
            // skip rewriting unchanged rows while still recording last_scan and the scan audit entry.
            if (fullHash is not null && string.Equals(tx.GetMeta("snapshot_hash"), fullHash, StringComparison.Ordinal))
            {
                rewrote = false;
                tx.SetMeta("last_scan", scanTime);
                tx.WriteAudit("inventory", "scan", null, new Dictionary<string, object> { ["resources"] = seen.Count, ["workloads"] = groups.Count });
                return;
            }

            if (computeUnavailable.Count > 0)
            {
                foreach (var (wid, rows) in groups)
                {
                    if (!rows.Any(x => computeUnavailable.Contains(x.Record.Id))) continue;
                    var previous = tx.GetWorkloadMembers(wid).ToDictionary(m => m.Id, m => m.Compute, StringComparer.Ordinal);
                    foreach (var (rec, _, _) in rows)
                        if (computeUnavailable.Contains(rec.Id) && previous.TryGetValue(rec.Id, out var prior)) rec.Compute = prior;
                }
            }

            var existingSigs = tx.GetAllWorkloadSignatures();
            tx.DeleteAllResources();

            var inserts = new List<ResourceInsert>(seen.Count);
            foreach (var (wid, rows) in groups)
            {
                var sig = ComputeSignature(rows.Select(x => x.Record), _cfg);
                if (!existingSigs.TryGetValue(wid, out var existingSig))
                    tx.InsertWorkload(wid, rows[0].Label, rows[0].Sub, GenerateVersion(), sig);
                else if (!string.Equals(existingSig, sig, StringComparison.Ordinal))
                {
                    tx.UpdateWorkloadSignatureAndInvalidate(wid, GenerateVersion(), sig);
                    tx.WriteAudit("inventory", "review-invalidated", wid, new Dictionary<string, object> { ["reason"] = "membership or evidence changed" });
                }

                foreach (var (rec, _, _) in rows)
                {
                    inserts.Add(new ResourceInsert(
                        rec.Id, rec.Workload, rec.Name, rec.Kind,
                        CanonicalJson.Dump(rec.Tags),
                        PostureDetails.SerializeForStorage(rec.PostureDetails ?? PostureDetails.FromLegacy(rec.Posture)),
                        ComputeProfile.Serialize(rec.Compute)));
                }
            }

            tx.InsertResourcesBulk(inserts);
            tx.DeleteOrphanWorkloads();
            tx.SetMeta("snapshot_hash", fullHash ?? ComputeFullSnapshotHash(groups));
            tx.SetMeta("last_scan", scanTime);
            tx.WriteAudit("inventory", "scan", null, new Dictionary<string, object> { ["resources"] = seen.Count, ["workloads"] = groups.Count });
        });

        if (rewrote)
        {
            _cache = null;
            _landscapeCache = null;
        }
        else if (_cache is { } prev && _repository.GetCacheStamp() is { } newStamp)
        {
            _cache = prev with { Stamp = newStamp, LastScan = scanTime };
            _landscapeCache = null;
        }

        return seen.Count;
    }

    private static string ComputeFullSnapshotHash(Dictionary<string, List<(ResourceRecord Record, string Label, string Sub)>> groups)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new ArrayBufferWriter<byte>(512);
        var wids = groups.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        foreach (var wid in wids)
        {
            var rows = groups[wid];
            var ordered = rows.Count <= 1 ? rows : rows.OrderBy(x => x.Record.Id, StringComparer.Ordinal).ToList();
            foreach (var (r, label, sub) in ordered)
            {
                buf.Clear();
                using (var w = new Utf8JsonWriter(buf, WriterOpts))
                {
                    w.WriteStartArray();
                    w.WriteStringValue(wid); w.WriteStringValue(label); w.WriteStringValue(sub);
                    w.WriteStringValue(r.Id); w.WriteStringValue(r.Name); w.WriteStringValue(r.Kind);
                    w.WriteStartArray();
                    foreach (var kvp in r.Tags.OrderBy(k => k.Key, StringComparer.Ordinal)) { w.WriteStringValue(kvp.Key); w.WriteStringValue(kvp.Value); }
                    w.WriteEndArray();
                    var d = r.PostureDetails ?? PostureDetails.FromLegacy(r.Posture);
                    w.WriteStringValue(d.PublicNetworkAccess);
                    WriteNullableInt(w, d.PrivateEndpointCount);
                    w.WriteStringValue(d.NetworkAclDefaultAction);
                    WriteNullableInt(w, d.DefenderRecommendations);
                    foreach (var p in d.Provenance) w.WriteStringValue(p);
                    if (r.Compute is { } c)
                    {
                        w.WriteStringValue(c.HostingKind); WriteNullableString(w, c.Os); WriteNullableString(w, c.Plan); WriteNullableString(w, c.Identity);
                        w.WriteStringValue(c.Network.Exposure);
                        w.WriteBooleanValue(c.Network.HttpsOnly == true);
                        WriteNullableString(w, c.Network.MinTlsVersion); WriteNullableString(w, c.Network.FtpsState);
                        foreach (var img in c.Images) w.WriteStringValue(img);
                        foreach (var rt in c.Runtimes)
                        {
                            w.WriteStringValue(rt.Key); w.WriteStringValue(rt.Raw);
                            WriteNullableString(w, rt.Lifecycle?.Status); WriteNullableString(w, rt.Lifecycle?.EolDate);
                            WriteNullableString(w, rt.Vulnerabilities?.Status); WriteNullableString(w, rt.Vulnerabilities?.AsOf);
                            w.WriteNumberValue(rt.Vulnerabilities?.Total ?? 0); w.WriteNumberValue(rt.Vulnerabilities?.Kev ?? 0);
                            if (rt.Vulnerabilities?.Top is { } top) foreach (var v in top) w.WriteStringValue(v.Id);
                        }
                    }
                    w.WriteEndArray();
                }
                hash.AppendData(buf.WrittenSpan);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string FingerprintPair(string a, string b)
    {
        var buf = new ArrayBufferWriter<byte>(a.Length + b.Length + 16);
        using (var w = new Utf8JsonWriter(buf, WriterOpts)) { w.WriteStartArray(); w.WriteStringValue(a); w.WriteStringValue(b); w.WriteEndArray(); }
        return Convert.ToHexStringLower(SHA256.HashData(buf.WrittenSpan));
    }

    public WorkloadView GetWorkload(string wid) => LoadWorkload(wid);

    public WorkloadView GetScopedWorkload(string wid, bool isOps, IReadOnlySet<string> actorTeams)
    {
        var w = GetWorkload(wid);
        if (!isOps && (w.Assigned is null || !actorTeams.Contains(w.Assigned)))
            throw new NotFoundException($"Workload not found: {wid}");
        return w;
    }

    private SnapshotCache GetOrLoadSnapshot()
    {
        var stamp = _repository.GetCacheStamp();
        if (stamp is not null && _cache is { } cached && cached.Stamp == stamp) return cached;

        var rows = _repository.GetAllWorkloadsWithMembers();
        var entries = new List<CachedEntry>(rows.Count);
        foreach (var (row, members) in rows)
        {
            DateTimeOffset? confirmedAt = row.Confirmed is not null && DateTimeOffset.TryParse(row.Confirmed, out var ts) ? ts : null;
            entries.Add(new CachedEntry(BuildWorkloadView(row, members), confirmedAt));
        }
        var snapshot = new SnapshotCache(stamp ?? string.Empty, _repository.GetMeta("last_scan"), entries);
        if (stamp is not null) _cache = snapshot;
        return snapshot;
    }

    private WorkloadView MaterializeForNow(CachedEntry entry, DateTimeOffset now, List<ResourceRecord>? matches = null)
    {
        var b = entry.Base;
        var teamValid = b.Team is not null && _cfg.Teams.ContainsKey(b.Team);
        var assigned = teamValid ? b.Team : b.SuggestedOwner;
        var confirmedValid = entry.ConfirmedAt.HasValue && teamValid;
        var status = confirmedValid && entry.ConfirmedAt!.Value.AddDays(_cfg.ReviewDays) <= now ? "Review overdue"
            : confirmedValid ? "Confirmed"
            : b.Conflicts.Count > 0 ? "Conflicting answers"
            : "No confirmed owner";

        if (matches is null && status == b.Status && assigned == b.Assigned && b.Matches.Count == 0) return b;
        return new WorkloadView
        {
            Id = b.Id, Name = b.Name, Sub = b.Sub, Revision = b.Revision, Signature = b.Signature,
            Team = b.Team, Classification = b.Classification, Criticality = b.Criticality,
            Confirmed = b.Confirmed, Reviewer = b.Reviewer, Exclusions = b.Exclusions,
            Members = b.Members, Matches = matches ?? [], Evidence = b.Evidence, Conflicts = b.Conflicts,
            SuggestedOwner = b.SuggestedOwner, SuggestedClassification = b.SuggestedClassification,
            SuggestedCriticality = b.SuggestedCriticality, Assigned = assigned, Status = status, Risk = b.Risk
        };
    }

    public WorkloadsListResponse ListWorkloads(bool isOps, IReadOnlySet<string> actorTeams, string? query = null, string? queue = null)
    {
        var q = (query ?? string.Empty).Trim().ToLowerInvariant();
        var state = (queue ?? string.Empty).Trim();
        var now = _utcNow();
        var snap = GetOrLoadSnapshot();

        var counts = new Dictionary<string, int>(QueueNames.Length, StringComparer.Ordinal);
        foreach (var label in QueueNames) counts[label] = 0;
        var filtered = new List<WorkloadView>(snap.Entries.Count);

        foreach (var entry in snap.Entries)
        {
            var b = entry.Base;
            var assigned = b.Team is not null && _cfg.Teams.ContainsKey(b.Team) ? b.Team : b.SuggestedOwner;
            if (!isOps && (assigned is null || !actorTeams.Contains(assigned))) continue;

            List<ResourceRecord>? matches = null;
            if (q.Length > 0)
            {
                var teamName = assigned is not null && _cfg.Teams.TryGetValue(assigned, out var tc) ? tc.Name : string.Empty;
                var hit = b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (assigned is not null && assigned.Contains(q, StringComparison.OrdinalIgnoreCase))
                    || teamName.Contains(q, StringComparison.OrdinalIgnoreCase);
                foreach (var m in b.Members)
                    if (m.Id.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    { hit = true; (matches ??= []).Add(m); }
                if (!hit) continue;
            }

            var w = MaterializeForNow(entry, now, matches);
            counts[w.Status]++;
            if (state.Length == 0 || string.Equals(w.Status, state, StringComparison.Ordinal)) filtered.Add(w);
        }

        return new WorkloadsListResponse { Items = filtered, Query = q, Queue = state, Counts = counts, LastScan = snap.LastScan };
    }

    public ThreatLandscapeResponse GetThreatLandscape(bool isOps, IReadOnlySet<string> actorTeams)
    {
        var snap = GetOrLoadSnapshot();
        var scopeKey = isOps ? "*" : string.Join(",", actorTeams.OrderBy(t => t, StringComparer.Ordinal));
        if (snap.Stamp.Length > 0 && _landscapeCache is { } lc && lc.Stamp == snap.Stamp && lc.ScopeKey == scopeKey) return lc.Response;

        var now = _utcNow();
        var visible = new List<WorkloadView>(snap.Entries.Count);
        foreach (var entry in snap.Entries)
        {
            var w = MaterializeForNow(entry, now);
            if (isOps || (w.Assigned is not null && actorTeams.Contains(w.Assigned))) visible.Add(w);
        }
        var response = ThreatLandscapeBuilder.Build(visible, _cfg, _threatIntel, snap.LastScan);
        if (snap.Stamp.Length > 0) _landscapeCache = new LandscapeCache(snap.Stamp, scopeKey, response);
        return response;
    }

    public WorkloadView Decide(
        string wid, string actor, long revision, string action, string? team,
        string? classification = null, string? criticality = null,
        IEnumerable<string>? exclusions = null, IReadOnlySet<string>? actorTeams = null, bool? isOperator = null)
    {
        var result = _repository.RunInTransaction(tx =>
        {
            var w = LoadWorkload(tx, wid);
            var assignedMembers = w.Assigned is not null && _cfg.Teams.TryGetValue(w.Assigned, out var at) ? at.Members : [];
            var ops = isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal);
            var isAssigned = (w.Assigned is not null && actorTeams is not null && actorTeams.Contains(w.Assigned))
                || assignedMembers.Contains(actor, StringComparer.Ordinal);

            if (!isAssigned && !ops) throw new ForbiddenException("Review belongs to another team");
            if (w.Revision != revision) throw new ConflictException("This review changed. Reload before responding.");
            if (string.IsNullOrEmpty(team) || !_cfg.Teams.ContainsKey(team)) throw new ValidationException("Select a configured team");

            object detail;
            if (action == "redirect")
            {
                if (string.Equals(team, w.Assigned, StringComparison.Ordinal)) throw new ValidationException("Select a different team");
                tx.UpdateWorkloadRedirect(wid, team, GenerateVersion());
                detail = new Dictionary<string, object?> { ["from"] = w.Assigned, ["to"] = team };
            }
            else if (action == "confirm")
            {
                var isConfirmMember = (actorTeams is not null && actorTeams.Contains(team)) || _cfg.Teams[team].Members.Contains(actor, StringComparer.Ordinal);
                if (!string.Equals(team, w.Assigned, StringComparison.Ordinal) || !isConfirmMember)
                    throw new ForbiddenException("A member of the assigned team must confirm");

                var clsVal = string.IsNullOrWhiteSpace(classification) ? "unknown" : classification;
                var critVal = string.IsNullOrWhiteSpace(criticality) ? "unknown" : criticality;
                if ((clsVal != "unknown" && !_cfg.Classification.ContainsKey(clsVal)) || (critVal != "unknown" && !_cfg.Criticality.ContainsKey(critVal)))
                    throw new ValidationException("Invalid classification or criticality");

                var memberIds = w.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                var excluded = (exclusions ?? []).ToHashSet(StringComparer.Ordinal);
                if (!excluded.IsProperSubsetOf(memberIds))
                    throw new ValidationException("Select at least one included resource and only listed resources");

                var sortedExcluded = excluded.OrderBy(x => x, StringComparer.Ordinal).ToList();
                tx.UpdateWorkloadConfirm(wid, team, clsVal, critVal, CanonicalJson.Dump(sortedExcluded), NowIso(), actor, GenerateVersion());
                detail = new Dictionary<string, object> { ["team"] = team, ["classification"] = clsVal, ["criticality"] = critVal, ["excluded"] = sortedExcluded };
            }
            else throw new ValidationException("Unknown decision");

            tx.WriteAudit(actor, action, wid, detail);
            return LoadWorkload(tx, wid);
        });
        _cache = null; _landscapeCache = null;
        return result;
    }

    public async Task<PlanPreviewResponse> CreatePlanAsync(
        ICloudAdapter cloud, string wid, string actor, CancellationToken ct = default, bool? isOperator = null)
    {
        if (!(isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal)))
            throw new ForbiddenException("Operations access required");

        return await _repository.RunInTransactionAsync(async tx =>
        {
            var w = LoadWorkload(tx, wid);
            if (!string.Equals(w.Status, "Confirmed", StringComparison.Ordinal))
                throw new ConflictException("A current team confirmation is required");

            var exclusionSet = w.Exclusions.ToHashSet(StringComparer.Ordinal);
            var desired = GovernedTags(_cfg, w);
            var entries = new List<PlanEntry>();

            foreach (var r in w.Members)
            {
                if (exclusionSet.Contains(r.Id)) continue;
                Dictionary<string, string> tags;
                try { tags = await cloud.GetTagsAsync(r.Id, ct); }
                catch (Exception exc) when (IsCloudReadWriteException(exc)) { entries.Add(new PlanEntry { Id = r.Id, Unavailable = exc.GetType().Name }); continue; }

                var changes = new Dictionary<string, string?[]>(StringComparer.Ordinal);
                foreach (var (k, v) in desired)
                {
                    var current = TagHelpers.GetTag(tags, k);
                    if (!string.Equals(current, v, StringComparison.Ordinal)) changes[k] = [current, v];
                }
                if (changes.Count > 0)
                    entries.Add(new PlanEntry { Id = r.Id, Changes = changes, Expected = desired.Keys.ToDictionary(k => k, k => TagHelpers.GetTag(tags, k), StringComparer.Ordinal) });
            }

            var pid = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            tx.InsertPlan(pid, wid, w.Revision, NowIso(), CanonicalJson.Dump(entries));
            return new PlanPreviewResponse { PlanId = pid, Workload = w, Entries = entries };
        }, ct);
    }

    public async Task<ApplyPlanResponse> ApplyPlanAsync(
        ICloudAdapter cloud, string pid, string actor, CancellationToken ct = default, bool? isOperator = null)
    {
        if (!(isOperator ?? _cfg.Operators.Contains(actor, StringComparer.Ordinal)))
            throw new ForbiddenException("Operations access required");

        var plan = _repository.GetPlan(pid) ?? throw new NotFoundException($"Plan not found: {pid}");
        var entries = JsonSerializer.Deserialize<List<PlanEntry>>(plan.EntriesJson) ?? [];
        var results = new List<ApplyOutcome>(entries.Count);

        foreach (var item in entries)
        {
            if (item.Unavailable is not null) { results.Add(new ApplyOutcome { ResourceId = item.Id, State = "skipped: preview unavailable" }); continue; }

            results.Add(await _repository.RunInTransactionAsync(async tx =>
            {
                var w = LoadWorkload(tx, plan.Workload);
                if (w.Revision != plan.Revision || !string.Equals(w.Status, "Confirmed", StringComparison.Ordinal) || DateTimeOffset.Parse(plan.Created).AddMinutes(15) <= _utcNow())
                    throw new ConflictException("Preview expired or confirmation changed. Preview again.");

                var rid = item.Id;
                var diff = item.Changes ?? new();
                var expected = item.Expected ?? new();
                var desired = GovernedTags(_cfg, w);

                if (!desired.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected.Keys)
                    || diff.Any(kvp => !desired.TryGetValue(kvp.Key, out var dVal) || dVal != kvp.Value[1]))
                    throw new ConflictException("Governance configuration changed. Preview again.");

                string state;
                try
                {
                    var live = await cloud.GetTagsAsync(rid, ct);
                    var nonDiffDrifted = expected.Any(kvp => !diff.ContainsKey(kvp.Key) && !string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value, StringComparison.Ordinal));
                    if (nonDiffDrifted) state = "drift: preview again";
                    else if (diff.All(kvp => string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[1], StringComparison.Ordinal))) state = "already applied";
                    else if (diff.Any(kvp => !string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[0], StringComparison.Ordinal))) state = "drift: preview again";
                    else
                    {
                        await cloud.PatchTagsAsync(rid, diff.ToDictionary(k => k.Key, k => k.Value[1] ?? string.Empty, StringComparer.Ordinal), ct);
                        live = await cloud.GetTagsAsync(rid, ct);
                        state = diff.All(kvp => string.Equals(TagHelpers.GetTag(live, kvp.Key), kvp.Value[1], StringComparison.Ordinal)) ? "applied" : "unverified";
                    }

                    if (state is "applied" or "already applied")
                    {
                        var updatedMembers = w.Members.Select(m => string.Equals(m.Id, rid, StringComparison.Ordinal)
                            ? new ResourceRecord { Id = m.Id, Workload = m.Workload, Name = m.Name, Kind = m.Kind, Tags = live, Posture = m.Posture, PostureDetails = m.PostureDetails, Compute = m.Compute }
                            : m).ToList();
                        tx.UpdateResourceTagsAndWorkloadSignature(rid, CanonicalJson.Dump(live), w.Id, ComputeSignature(updatedMembers, _cfg));
                        tx.SetMeta("snapshot_hash", string.Empty);
                    }
                }
                catch (Exception exc) when (IsCloudReadWriteException(exc)) { state = "failed: " + exc.GetType().Name; }

                tx.WriteAudit(actor, "apply", w.Id, new Dictionary<string, object>
                {
                    ["resource"] = rid, ["result"] = state, ["keys"] = diff.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), ["plan"] = pid
                });
                return new ApplyOutcome { ResourceId = rid, State = state };
            }, ct));
        }

        _cache = null; _landscapeCache = null;
        return new ApplyPlanResponse { PlanId = pid, Workload = LoadWorkload(plan.Workload), Results = results };
    }

    public AuditResponse GetAudit(long? before = null)
    {
        var rows = _repository.GetAuditRows(before ?? long.MaxValue, 100);
        return new AuditResponse { Rows = rows, HasMore = rows.Count == 100, NextBefore = rows.Count == 100 ? rows[^1].Seq : null };
    }

    public static Dictionary<string, string> GovernedTags(CanopyConfig cfg, WorkloadView w)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal) { [cfg.TagKeys.Owner] = w.Team ?? string.Empty };
        if (w.Classification is not null && cfg.Classification.ContainsKey(w.Classification)) result[cfg.TagKeys.Classification] = w.Classification;
        if (w.Criticality is not null && cfg.Criticality.ContainsKey(w.Criticality)) result[cfg.TagKeys.Criticality] = w.Criticality;
        return result;
    }

    public static string ComputeSignature(IEnumerable<ResourceRecord> rows, CanopyConfig cfg)
    {
        var sorted = rows as List<ResourceRecord> ?? rows.ToList();
        if (sorted.Count > 1) sorted = sorted.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var (kOwner, kCls, kCrit) = (cfg.TagKeys.Owner, cfg.TagKeys.Classification, cfg.TagKeys.Criticality);

        var buf = new ArrayBufferWriter<byte>(Math.Max(256, sorted.Count * 160));
        using (var w = new Utf8JsonWriter(buf, WriterOpts))
        {
            w.WriteStartArray();
            foreach (var r in sorted)
            {
                var d = r.PostureDetails ?? PostureDetails.ParseStored(r.Posture);
                w.WriteStartArray();
                w.WriteStringValue(r.Id);
                w.WriteStartArray();
                WriteNullableString(w, TagHelpers.GetTag(r.Tags, kOwner));
                WriteNullableString(w, TagHelpers.GetTag(r.Tags, kCls));
                WriteNullableString(w, TagHelpers.GetTag(r.Tags, kCrit));
                w.WriteEndArray();
                w.WriteStringValue(d.PublicNetworkAccess);
                WriteNullableInt(w, d.PrivateEndpointCount);
                w.WriteStringValue(d.NetworkAclDefaultAction);
                WriteNullableInt(w, d.DefenderRecommendations);

                if (r.Compute is { } c)
                {
                    w.WriteStartArray();
                    w.WriteStartArray();
                    var rts = c.Runtimes.Select(x => $"{x.Stack}@{x.Version}:{(x.Lifecycle?.Status == LifecycleStatus.EndOfLife ? "eol" : "ok")}").ToArray();
                    if (rts.Length > 1) Array.Sort(rts, StringComparer.Ordinal);
                    foreach (var rt in rts) w.WriteStringValue(rt);
                    w.WriteEndArray();
                    w.WriteStartArray();
                    var imgs = c.Images.Count <= 1 ? c.Images : c.Images.OrderBy(x => x, StringComparer.Ordinal).ToList();
                    foreach (var img in imgs) w.WriteStringValue(img);
                    w.WriteEndArray();
                    w.WriteStringValue(c.Network.Exposure);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buf.WrittenSpan));
    }

    private static void WriteNullableString(Utf8JsonWriter w, string? v) { if (v is null) w.WriteNullValue(); else w.WriteStringValue(v); }
    private static void WriteNullableInt(Utf8JsonWriter w, int? v) { if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue(); }
    private static bool IsCloudReadWriteException(Exception e) =>
        e is RequestFailedException or UpstreamAzureException or InvalidOperationException or IOException or ArgumentException or KeyNotFoundException;

    internal WorkloadView LoadWorkload(string wid) =>
        BuildWorkloadView(_repository.GetWorkloadRow(wid) ?? throw new NotFoundException($"Workload not found: {wid}"), _repository.GetWorkloadMembers(wid));

    internal WorkloadView LoadWorkload(ILedgerTransaction tx, string wid) =>
        BuildWorkloadView(tx.GetWorkloadRow(wid) ?? throw new NotFoundException($"Workload not found: {wid}"), tx.GetWorkloadMembers(wid));

    private WorkloadView BuildWorkloadView(WorkloadRow row, List<ResourceRecord> members)
    {
        foreach (var m in members)
            if (m.PostureDetails is null) { m.PostureDetails = PostureDetails.ParseStored(m.Posture); m.Posture = m.PostureDetails.PublicNetworkAccess; }

        var exclusions = row.ExclusionsJson == "[]" ? [] : (JsonSerializer.Deserialize<List<string>>(row.ExclusionsJson) ?? []);
        var w = new WorkloadView
        {
            Id = row.Id, Name = row.Name, Sub = row.Sub, Revision = row.Revision, Signature = row.Signature,
            Team = row.Team, Classification = row.Classification, Criticality = row.Criticality,
            Confirmed = row.Confirmed, Reviewer = row.Reviewer, Exclusions = exclusions, Members = members
        };

        var exclusionSet = exclusions.Count > 0 ? exclusions.ToHashSet(StringComparer.Ordinal) : null;
        var hasCompute = false;

        foreach (var (field, key) in _cfg.TagKeys.AsDictionary())
        {
            var votes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in members)
            {
                if (r.Compute is not null) hasCompute = true;
                if (exclusionSet is not null && exclusionSet.Contains(r.Id)) continue;
                if (TagHelpers.GetTag(r.Tags, key) is { } val) votes[val] = votes.TryGetValue(val, out var c) ? c + 1 : 1;
            }

            var sorted = votes.Count <= 1 ? votes : votes.OrderBy(kvp => kvp.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal);
            w.Evidence[field] = sorted;
            var allowed = field == "owner" ? (ICollection<string>)_cfg.Teams.Keys : _cfg.GetTaxonomy(field).Keys;
            if (sorted.Count > 1 || sorted.Keys.Any(v => !allowed.Contains(v))) w.Conflicts.Add(field);

            string? suggestion = sorted.Count == 1 && allowed.Contains(sorted.Keys.First()) ? sorted.Keys.First() : null;
            if (field == "owner") w.SuggestedOwner = suggestion;
            else if (field == "classification") w.SuggestedClassification = suggestion;
            else if (field == "criticality") w.SuggestedCriticality = suggestion;
        }

        if (hasCompute)
            w.Risk = WorkloadRisk.Combine(members.Where(m => exclusionSet is null || !exclusionSet.Contains(m.Id)).Select(m => m.Compute));

        var teamValid = w.Team is not null && _cfg.Teams.ContainsKey(w.Team);
        w.Assigned = teamValid ? w.Team : w.SuggestedOwner;
        var confirmedValid = w.Confirmed is not null && teamValid;
        var stale = confirmedValid && DateTimeOffset.Parse(w.Confirmed!).AddDays(_cfg.ReviewDays) <= _utcNow();
        w.Status = stale ? "Review overdue" : confirmedValid ? "Confirmed" : w.Conflicts.Count > 0 ? "Conflicting answers" : "No confirmed owner";
        return w;
    }
}
