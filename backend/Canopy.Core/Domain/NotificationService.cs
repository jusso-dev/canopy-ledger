using System.Text;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Inventory;

namespace Canopy.Core.Domain;

public delegate Task CardDeliveryDelegate(CanopyConfig cfg, string team, object payload, CancellationToken ct);

public sealed class NotificationService
{
    public const int MaxReminders = 2;
    public const string EscalationTargetKey = "escalation";
    private static readonly HashSet<string> EmptyTeams = new(StringComparer.Ordinal);
    private sealed record DeliveryCache(string Stamp, HashSet<(string, string)> Deliveries, Dictionary<string, string> Stamps);

    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;
    private readonly LedgerService _ledger;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _utcNow;
    private volatile DeliveryCache? _deliveryCache;

    public NotificationService(LedgerDatabase database, CanopyConfig cfg, LedgerService ledger, HttpClient? httpClient = null, Func<DateTimeOffset>? utcNow = null)
        : this(new SqliteLedgerRepository(database), cfg, ledger, httpClient, utcNow) { }

    public NotificationService(ILedgerRepository repository, CanopyConfig cfg, LedgerService ledger, HttpClient? httpClient = null, Func<DateTimeOffset>? utcNow = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _http = httpClient ?? CreateDefaultHttpClient();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public static HttpClient CreateDefaultHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

    public Task SendCardAsync(CanopyConfig cfg, string team, object payload, CancellationToken ct = default) =>
        PostToWorkflowEnvAsync(cfg.Teams[team].WorkflowEnv, "Configure an HTTPS Teams Workflow URL for this team", payload, ct);

    public Task SendEscalationCardAsync(CanopyConfig cfg, object payload, CancellationToken ct = default) =>
        PostToWorkflowEnvAsync(cfg.EscalationWorkflowEnv, "Configure an HTTPS Teams Workflow URL for escalations", payload, ct);

    private async Task PostToWorkflowEnvAsync(string? envVar, string missingMsg, object payload, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(envVar) ? string.Empty : (Environment.GetEnvironmentVariable(envVar) ?? string.Empty);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(uri.Host))
            throw new ValidationException(missingMsg);

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var res = await _http.PostAsync(uri, content, ct);
        if ((int)res.StatusCode is < 200 or >= 300) throw new InvalidOperationException($"Teams returned HTTP {(int)res.StatusCode}");
    }

    public async Task<List<NotificationResult>> NotifyAsync(CardDeliveryDelegate? customDeliver = null, CancellationToken ct = default)
    {
        var baseUrl = (_cfg.PublicUrl ?? string.Empty).TrimEnd('/');
        if (_cfg.Mode == "azure" && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(parsed.Host)))
            throw new ValidationException("Set public_url to the authenticated HTTPS site");

        var deliver = customDeliver ?? SendCardAsync;
        var effectiveBase = string.IsNullOrEmpty(baseUrl) ? "http://localhost:8080" : baseUrl;
        var now = _utcNow().ToUniversalTime();

        var preSeq = _repository.GetMaxAuditSeq();
        var workloads = _ledger.ListWorkloads(true, EmptyTeams).Items;
        var stamp = _repository.GetDeliveryCacheStamp();
        HashSet<(string, string)> deliveries;
        Dictionary<string, string> stamps;
        if (stamp is not null && _deliveryCache is { } dc && dc.Stamp == stamp)
            (deliveries, stamps) = (dc.Deliveries, dc.Stamps);
        else
        {
            deliveries = _repository.GetAllDeliveries();
            stamps = _repository.GetMetaByPrefix("delivery_at:");
            if (stamp is not null) _deliveryCache = new DeliveryCache(stamp, deliveries, stamps);
        }

        var candidates = workloads.Where(w => !string.Equals(w.Status, "Confirmed", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(w.Assigned) && HasPendingWork(w, w.Assigned, now, deliveries, stamps)).ToList();
        if (candidates.Count == 0) return [];

        var results = await _repository.RunInTransactionAsync(async tx =>
        {
            var txResults = new List<NotificationResult>();
            var concurrent = tx.GetMaxAuditSeq() != preSeq;
            var txDeliveries = concurrent ? tx.GetAllDeliveries() : new HashSet<(string, string)>(deliveries);
            var txStamps = concurrent ? tx.GetMetaByPrefix("delivery_at:") : new Dictionary<string, string>(stamps, StringComparer.Ordinal);
            var nowIso = now.ToString("yyyy-MM-ddTHH:mm:ss+00:00");

            async Task<bool> DispatchAsync(
                string wid, string cycle, string okState, string failAudit, string failState,
                Dictionary<string, object> auditDetail, Func<Task> send)
            {
                try
                {
                    await send();
                    tx.InsertDelivery(wid, cycle, nowIso);
                    var key = $"delivery_at:{wid}:{cycle}";
                    tx.SetMeta(key, nowIso);
                    txDeliveries.Add((wid, cycle));
                    txStamps[key] = nowIso;
                    tx.WriteAudit("scheduler", okState, wid, auditDetail);
                    txResults.Add(new NotificationResult { WorkloadId = wid, State = okState });
                    return true;
                }
                catch (Exception exc) when (IsDeliveryException(exc))
                {
                    var failDetail = new Dictionary<string, object>(auditDetail) { ["reason"] = exc.GetType().Name };
                    tx.WriteAudit("scheduler", failAudit, wid, failDetail);
                    txResults.Add(new NotificationResult { WorkloadId = wid, State = failState });
                    return false;
                }
            }

            foreach (var candidate in candidates)
            {
                var w = concurrent ? _ledger.LoadWorkload(tx, candidate.Id) : candidate;
                var team = w.Assigned;
                if (string.Equals(w.Status, "Confirmed", StringComparison.Ordinal) || string.IsNullOrEmpty(team)) continue;

                var initialCycle = $"{w.Revision}:{team}:{w.Status}";
                var initialDelivered = txDeliveries.Contains((w.Id, initialCycle));
                var initialAt = initialDelivered ? ParseStamp(txStamps, w.Id, initialCycle) : null;

                if (!initialDelivered)
                {
                    var payload = BuildCard($"Does your team look after {w.Name}?", w, team, effectiveBase, [], "Team");
                    if (await DispatchAsync(w.Id, initialCycle, _cfg.Mode == "demo" ? "demo-card" : "workflow-accepted",
                        "notification-failed", "failed", new() { ["team"] = team },
                        () => _cfg.Mode == "azure" || customDeliver is not null ? deliver(_cfg, team, payload, ct) : Task.CompletedTask))
                    { initialDelivered = true; initialAt = now; }
                }

                if (_cfg.ReminderDays is { } remDays && initialDelivered && initialAt.HasValue)
                {
                    var lastAt = initialAt.Value;
                    for (var n = 1; n <= MaxReminders; n++)
                    {
                        var cycle = $"reminder:{w.Revision}:{team}:{w.Status}:{n}";
                        if (txDeliveries.Contains((w.Id, cycle)))
                        {
                            if (ParseStamp(txStamps, w.Id, cycle) is not { } prev) break;
                            lastAt = prev; continue;
                        }
                        if (now >= lastAt.AddDays(remDays))
                        {
                            var payload = BuildCard($"Reminder {n}: Please review {w.Name}", w, team, effectiveBase,
                                [("Status", w.Status), ("Reminder", $"{n} of {MaxReminders}")], "Team");
                            await DispatchAsync(w.Id, cycle, _cfg.Mode == "demo" ? "demo-reminder" : "reminder-accepted",
                                "reminder-failed", "reminder-failed", new() { ["team"] = team, ["reminder"] = n },
                                () => _cfg.Mode == "azure" || customDeliver is not null ? deliver(_cfg, team, payload, ct) : Task.CompletedTask);
                        }
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(_cfg.EscalationWorkflowEnv))
                {
                    var escCycle = $"escalation:{w.Revision}:{team}:{w.Status}";
                    if (!txDeliveries.Contains((w.Id, escCycle)) && ShouldEscalate(w, initialAt, now))
                    {
                        var payload = BuildCard($"Overdue review escalation: {w.Name}", w, team, effectiveBase,
                            [("Status", w.Status), ("Last confirmation", w.Confirmed ?? "Never confirmed")], "Assigned team");
                        await DispatchAsync(w.Id, escCycle, _cfg.Mode == "demo" ? "demo-escalation" : "escalation-accepted",
                            "escalation-failed", "escalation-failed", new() { ["team"] = team, ["status"] = w.Status },
                            () => customDeliver is not null ? customDeliver(_cfg, EscalationTargetKey, payload, ct)
                                : _cfg.Mode == "azure" ? SendEscalationCardAsync(_cfg, payload, ct) : Task.CompletedTask);
                    }
                }
            }

            if (_repository.GetDeliveryCacheStamp() is { } afterStamp)
                _deliveryCache = new DeliveryCache(afterStamp, txDeliveries, txStamps);
            return txResults;
        }, ct);

        if (_repository.GetDeliveryCacheStamp() is { } finalStamp && _deliveryCache is { } updated)
            _deliveryCache = updated with { Stamp = finalStamp };
        return results;
    }

    private bool HasPendingWork(WorkloadView w, string team, DateTimeOffset now, HashSet<(string, string)> deliveries, Dictionary<string, string> stamps)
    {
        var initialCycle = $"{w.Revision}:{team}:{w.Status}";
        if (!deliveries.Contains((w.Id, initialCycle))) return true;
        var initialAt = ParseStamp(stamps, w.Id, initialCycle);
        if (_cfg.ReminderDays is { } remDays && initialAt.HasValue)
        {
            var lastAt = initialAt.Value;
            for (var n = 1; n <= MaxReminders; n++)
            {
                var c = $"reminder:{w.Revision}:{team}:{w.Status}:{n}";
                if (deliveries.Contains((w.Id, c))) { if (ParseStamp(stamps, w.Id, c) is not { } p) break; lastAt = p; continue; }
                if (now >= lastAt.AddDays(remDays)) return true;
                break;
            }
        }
        return !string.IsNullOrWhiteSpace(_cfg.EscalationWorkflowEnv)
            && !deliveries.Contains((w.Id, $"escalation:{w.Revision}:{team}:{w.Status}"))
            && ShouldEscalate(w, initialAt, now);
    }

    private bool ShouldEscalate(WorkloadView w, DateTimeOffset? initialAt, DateTimeOffset now)
    {
        var days = _cfg.ReviewDays + (_cfg.EscalationDays ?? 0);
        return (string.Equals(w.Status, "Review overdue", StringComparison.Ordinal)
                && w.Confirmed is not null && DateTimeOffset.TryParse(w.Confirmed, out var conf) && now >= conf.AddDays(days))
            || (w.Confirmed is null && initialAt.HasValue && now >= initialAt.Value.AddDays(days));
    }

    private static DateTimeOffset? ParseStamp(Dictionary<string, string> stamps, string wid, string cycle) =>
        stamps.TryGetValue($"delivery_at:{wid}:{cycle}", out var raw) && DateTimeOffset.TryParse(raw, out var ts) ? ts.ToUniversalTime() : null;

    private static bool IsDeliveryException(Exception e) =>
        e is ValidationException or ArgumentException or IOException or HttpRequestException or InvalidOperationException or TaskCanceledException;

    internal static string DescribeRisk(WorkloadView w)
    {
        if (w.Risk is null) return "No compute resources";
        if (w.Risk.Reasons.Count == 0) return w.Risk.Level == WorkloadRisk.None ? "No issues found" : w.Risk.Level;
        return $"{w.Risk.Level} · {w.Risk.Reasons[0]}{(w.Risk.Reasons.Count > 1 ? $" (+{w.Risk.Reasons.Count - 1} more)" : string.Empty)}";
    }

    private object BuildCard(string heading, WorkloadView w, string team, string baseUrl, (string Title, string Value)[] extraFacts, string teamTitle)
    {
        var clsKey = w.Classification ?? w.SuggestedClassification;
        var critKey = w.Criticality ?? w.SuggestedCriticality;
        var clsLabel = clsKey is not null && _cfg.Classification.TryGetValue(clsKey, out var cv) ? cv : "Unknown";
        var critLabel = critKey is not null && _cfg.Criticality.TryGetValue(critKey, out var crv) ? crv : "Unknown";
        var ownerEv = w.Evidence.TryGetValue("owner", out var votes) && votes.Count > 0
            ? string.Join(", ", votes.Select(kvp => $"{kvp.Key} ({kvp.Value})")) : "Unknown";

        var facts = new List<object> { new { title = teamTitle, value = _cfg.Teams[team].Name } };
        foreach (var (t, v) in extraFacts) facts.Add(new { title = t, value = v });
        facts.AddRange([
            new { title = "Resources", value = w.Members.Count.ToString() },
            new { title = "Owner evidence", value = ownerEv },
            new { title = "Data", value = clsLabel },
            new { title = "Outage impact", value = critLabel },
            new { title = "Threat risk", value = DescribeRisk(w) }
        ]);

        return new
        {
            type = "message",
            attachments = new object[]
            {
                new
                {
                    contentType = "application/vnd.microsoft.card.adaptive",
                    contentUrl = (string?)null,
                    content = new
                    {
                        type = "AdaptiveCard", version = "1.4",
                        body = new object[]
                        {
                            new { type = "TextBlock", text = heading, weight = "Bolder", wrap = true },
                            new { type = "FactSet", facts = facts.ToArray() }
                        },
                        actions = new object[] { new { type = "Action.OpenUrl", title = "Review workload", url = $"{baseUrl}/w/{w.Id}" } }
                    }
                }
            }
        };
    }
}
