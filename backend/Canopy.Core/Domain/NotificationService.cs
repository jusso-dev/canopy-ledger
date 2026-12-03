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

    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;
    private readonly LedgerService _ledger;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _utcNow;

    public NotificationService(
        LedgerDatabase database,
        CanopyConfig cfg,
        LedgerService ledger,
        HttpClient? httpClient = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(new SqliteLedgerRepository(database), cfg, ledger, httpClient, utcNow)
    {
    }

    public NotificationService(
        ILedgerRepository repository,
        CanopyConfig cfg,
        LedgerService ledger,
        HttpClient? httpClient = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _http = httpClient ?? CreateDefaultHttpClient();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public Task SendCardAsync(CanopyConfig cfg, string team, object payload, CancellationToken ct = default)
    {
        var envVar = cfg.Teams[team].WorkflowEnv;
        return PostToWorkflowEnvAsync(
            envVar,
            "Configure an HTTPS Teams Workflow URL for this team",
            payload,
            ct);
    }

    public Task SendEscalationCardAsync(CanopyConfig cfg, object payload, CancellationToken ct = default)
    {
        return PostToWorkflowEnvAsync(
            cfg.EscalationWorkflowEnv,
            "Configure an HTTPS Teams Workflow URL for escalations",
            payload,
            ct);
    }

    private async Task PostToWorkflowEnvAsync(
        string? envVar,
        string missingUrlMessage,
        object payload,
        CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(envVar)
            ? string.Empty
            : (Environment.GetEnvironmentVariable(envVar) ?? string.Empty);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new ValidationException(missingUrlMessage);
        }

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var res = await _http.PostAsync(uri, content, ct);
        var status = (int)res.StatusCode;
        if (status < 200 || status >= 300)
        {
            throw new InvalidOperationException($"Teams returned HTTP {status}");
        }
    }

    public async Task<List<NotificationResult>> NotifyAsync(
        CardDeliveryDelegate? customDeliver = null,
        CancellationToken ct = default)
    {
        var baseUrl = (_cfg.PublicUrl ?? string.Empty).TrimEnd('/');
        if (_cfg.Mode == "azure")
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedBase)
                || !string.Equals(parsedBase.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(parsedBase.Host))
            {
                throw new ValidationException("Set public_url to the authenticated HTTPS site");
            }
        }

        var results = new List<NotificationResult>();
        var workloadIds = _repository.GetAllWorkloadIdsOrderedByName();

        var deliver = customDeliver ?? SendCardAsync;
        var effectiveBase = string.IsNullOrEmpty(baseUrl) ? "http://localhost:8080" : baseUrl;

        foreach (var wid in workloadIds)
        {
            var outcomes = await _repository.RunInTransactionAsync(async tx =>
            {
                var workloadResults = new List<NotificationResult>();
                var w = _ledger.LoadWorkload(tx, wid);
                var team = w.Assigned;
                if (string.Equals(w.Status, "Confirmed", StringComparison.Ordinal) || string.IsNullOrEmpty(team))
                {
                    return workloadResults;
                }

                var now = _utcNow().ToUniversalTime();
                var nowIso = FormatIso(now);

                var initialCycle = $"{w.Revision}:{team}:{w.Status}";
                var initialDelivered = tx.HasDelivery(w.Id, initialCycle);
                var initialDeliveredAt = initialDelivered
                    ? GetDeliveryTimestamp(tx, w.Id, initialCycle)
                    : null;

                // 1. Initial review card
                if (!initialDelivered)
                {
                    var payload = BuildAdaptiveCardPayload(w, team, effectiveBase);

                    try
                    {
                        if (_cfg.Mode == "azure" || customDeliver is not null)
                        {
                            await deliver(_cfg, team, payload, ct);
                        }

                        tx.InsertDelivery(w.Id, initialCycle, nowIso);
                        SetDeliveryTimestamp(tx, w.Id, initialCycle, nowIso);
                        initialDelivered = true;
                        initialDeliveredAt = now;

                        var state = _cfg.Mode == "demo" ? "demo-card" : "workflow-accepted";
                        tx.WriteAudit(
                            "scheduler",
                            state,
                            w.Id,
                            new Dictionary<string, object> { ["team"] = team });

                        workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = state });
                    }
                    catch (Exception exc) when (IsDeliveryException(exc))
                    {
                        tx.WriteAudit(
                            "scheduler",
                            "notification-failed",
                            w.Id,
                            new Dictionary<string, object>
                            {
                                ["team"] = team,
                                ["reason"] = exc.GetType().Name
                            });
                        workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = "failed" });
                    }
                }

                // 2. Bounded review reminders
                if (_cfg.ReminderDays.HasValue && initialDelivered && initialDeliveredAt.HasValue)
                {
                    var reminderDays = _cfg.ReminderDays.Value;
                    var lastDeliveredAt = initialDeliveredAt.Value;

                    for (var reminderNumber = 1; reminderNumber <= MaxReminders; reminderNumber++)
                    {
                        var reminderCycle = $"reminder:{w.Revision}:{team}:{w.Status}:{reminderNumber}";
                        if (tx.HasDelivery(w.Id, reminderCycle))
                        {
                            var previousAt = GetDeliveryTimestamp(tx, w.Id, reminderCycle);
                            if (!previousAt.HasValue)
                            {
                                break;
                            }

                            lastDeliveredAt = previousAt.Value;
                            continue;
                        }

                        if (now >= lastDeliveredAt.AddDays(reminderDays))
                        {
                            var reminderPayload = BuildReminderCardPayload(w, team, effectiveBase, reminderNumber);
                            try
                            {
                                if (_cfg.Mode == "azure" || customDeliver is not null)
                                {
                                    await deliver(_cfg, team, reminderPayload, ct);
                                }

                                tx.InsertDelivery(w.Id, reminderCycle, nowIso);
                                SetDeliveryTimestamp(tx, w.Id, reminderCycle, nowIso);

                                var reminderState = _cfg.Mode == "demo" ? "demo-reminder" : "reminder-accepted";
                                tx.WriteAudit(
                                    "scheduler",
                                    reminderState,
                                    w.Id,
                                    new Dictionary<string, object>
                                    {
                                        ["team"] = team,
                                        ["reminder"] = reminderNumber
                                    });

                                workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = reminderState });
                            }
                            catch (Exception exc) when (IsDeliveryException(exc))
                            {
                                tx.WriteAudit(
                                    "scheduler",
                                    "reminder-failed",
                                    w.Id,
                                    new Dictionary<string, object>
                                    {
                                        ["team"] = team,
                                        ["reminder"] = reminderNumber,
                                        ["reason"] = exc.GetType().Name
                                    });
                                workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = "reminder-failed" });
                            }
                        }

                        // Send at most one reminder per pass so subsequent reminders remain spaced by reminder_days.
                        break;
                    }
                }

                // 3. Overdue operations escalation
                if (!string.IsNullOrWhiteSpace(_cfg.EscalationWorkflowEnv))
                {
                    var escalationCycle = $"escalation:{w.Revision}:{team}:{w.Status}";
                    if (!tx.HasDelivery(w.Id, escalationCycle))
                    {
                        var escalationDays = _cfg.EscalationDays ?? 0;
                        var overduePastExpiry = string.Equals(w.Status, "Review overdue", StringComparison.Ordinal)
                            && w.Confirmed is not null
                            && DateTimeOffset.TryParse(w.Confirmed, out var confirmedAt)
                            && now >= confirmedAt.AddDays(_cfg.ReviewDays + escalationDays);
                        var unconfirmedPastWindow = w.Confirmed is null
                            && initialDeliveredAt.HasValue
                            && now >= initialDeliveredAt.Value.AddDays(_cfg.ReviewDays + escalationDays);

                        if (overduePastExpiry || unconfirmedPastWindow)
                        {
                            var escalationPayload = BuildEscalationCardPayload(w, team, effectiveBase);
                            try
                            {
                                if (customDeliver is not null)
                                {
                                    await customDeliver(_cfg, EscalationTargetKey, escalationPayload, ct);
                                }
                                else if (_cfg.Mode == "azure")
                                {
                                    await SendEscalationCardAsync(_cfg, escalationPayload, ct);
                                }

                                tx.InsertDelivery(w.Id, escalationCycle, nowIso);
                                SetDeliveryTimestamp(tx, w.Id, escalationCycle, nowIso);

                                var escalationState = _cfg.Mode == "demo" ? "demo-escalation" : "escalation-accepted";
                                tx.WriteAudit(
                                    "scheduler",
                                    escalationState,
                                    w.Id,
                                    new Dictionary<string, object>
                                    {
                                        ["team"] = team,
                                        ["status"] = w.Status
                                    });

                                workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = escalationState });
                            }
                            catch (Exception exc) when (IsDeliveryException(exc))
                            {
                                tx.WriteAudit(
                                    "scheduler",
                                    "escalation-failed",
                                    w.Id,
                                    new Dictionary<string, object>
                                    {
                                        ["team"] = team,
                                        ["status"] = w.Status,
                                        ["reason"] = exc.GetType().Name
                                    });
                                workloadResults.Add(new NotificationResult { WorkloadId = w.Id, State = "escalation-failed" });
                            }
                        }
                    }
                }

                return workloadResults;
            }, ct);

            if (outcomes.Count > 0)
            {
                results.AddRange(outcomes);
            }
        }

        return results;
    }

    private static bool IsDeliveryException(Exception exc) =>
        exc is ValidationException or ArgumentException or IOException or HttpRequestException or InvalidOperationException or TaskCanceledException;

    private static string FormatIso(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    private static string DeliveryTimestampMetaKey(string workloadId, string cycle) =>
        $"delivery_at:{workloadId}:{cycle}";

    private static DateTimeOffset? GetDeliveryTimestamp(ILedgerTransaction tx, string workloadId, string cycle)
    {
        var raw = tx.GetMeta(DeliveryTimestampMetaKey(workloadId, cycle));
        return raw is not null && DateTimeOffset.TryParse(raw, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static void SetDeliveryTimestamp(ILedgerTransaction tx, string workloadId, string cycle, string stampIso) =>
        tx.SetMeta(DeliveryTimestampMetaKey(workloadId, cycle), stampIso);

    private (string ClassificationLabel, string CriticalityLabel, string OwnerEvidence) DescribeWorkloadFacts(WorkloadView w)
    {
        var clsKey = w.Classification ?? w.SuggestedClassification;
        var critKey = w.Criticality ?? w.SuggestedCriticality;

        var clsLabel = clsKey is not null && _cfg.Classification.TryGetValue(clsKey, out var cVal) ? cVal : "Unknown";
        var critLabel = critKey is not null && _cfg.Criticality.TryGetValue(critKey, out var crVal) ? crVal : "Unknown";
        var ownerEvidence = w.Evidence.TryGetValue("owner", out var votes) && votes.Count > 0
            ? string.Join(", ", votes.Select(kvp => $"{kvp.Key} ({kvp.Value})"))
            : "Unknown";

        return (clsLabel, critLabel, ownerEvidence);
    }

    /// <summary>Short, card-safe risk line, e.g. "High · .NET 6.0 is end of life since 2024-11-12 (+2 more)".</summary>
    internal static string DescribeRisk(WorkloadView w)
    {
        if (w.Risk is null)
        {
            return "No compute resources";
        }

        if (w.Risk.Reasons.Count == 0)
        {
            return w.Risk.Level == WorkloadRisk.None ? "No issues found" : w.Risk.Level;
        }

        var more = w.Risk.Reasons.Count > 1 ? $" (+{w.Risk.Reasons.Count - 1} more)" : string.Empty;
        return $"{w.Risk.Level} · {w.Risk.Reasons[0]}{more}";
    }

    private object BuildAdaptiveCardPayload(WorkloadView w, string team, string baseUrl)
    {
        var (clsLabel, critLabel, ownerEvidence) = DescribeWorkloadFacts(w);

        var card = new
        {
            type = "AdaptiveCard",
            version = "1.4",
            body = new object[]
            {
                new
                {
                    type = "TextBlock",
                    text = $"Does your team look after {w.Name}?",
                    weight = "Bolder",
                    wrap = true
                },
                new
                {
                    type = "FactSet",
                    facts = new object[]
                    {
                        new { title = "Team", value = _cfg.Teams[team].Name },
                        new { title = "Resources", value = w.Members.Count.ToString() },
                        new { title = "Owner evidence", value = ownerEvidence },
                        new { title = "Data", value = clsLabel },
                        new { title = "Outage impact", value = critLabel },
                        new { title = "Threat risk", value = DescribeRisk(w) }
                    }
                }
            },
            actions = new object[]
            {
                new
                {
                    type = "Action.OpenUrl",
                    title = "Review workload",
                    url = $"{baseUrl}/w/{w.Id}"
                }
            }
        };

        return WrapAdaptiveCard(card);
    }

    private object BuildReminderCardPayload(WorkloadView w, string team, string baseUrl, int reminderNumber)
    {
        var (clsLabel, critLabel, ownerEvidence) = DescribeWorkloadFacts(w);

        var card = new
        {
            type = "AdaptiveCard",
            version = "1.4",
            body = new object[]
            {
                new
                {
                    type = "TextBlock",
                    text = $"Reminder {reminderNumber}: Please review {w.Name}",
                    weight = "Bolder",
                    wrap = true
                },
                new
                {
                    type = "FactSet",
                    facts = new object[]
                    {
                        new { title = "Team", value = _cfg.Teams[team].Name },
                        new { title = "Status", value = w.Status },
                        new { title = "Reminder", value = $"{reminderNumber} of {MaxReminders}" },
                        new { title = "Resources", value = w.Members.Count.ToString() },
                        new { title = "Owner evidence", value = ownerEvidence },
                        new { title = "Data", value = clsLabel },
                        new { title = "Outage impact", value = critLabel },
                        new { title = "Threat risk", value = DescribeRisk(w) }
                    }
                }
            },
            actions = new object[]
            {
                new
                {
                    type = "Action.OpenUrl",
                    title = "Review workload",
                    url = $"{baseUrl}/w/{w.Id}"
                }
            }
        };

        return WrapAdaptiveCard(card);
    }

    private object BuildEscalationCardPayload(WorkloadView w, string team, string baseUrl)
    {
        var (clsLabel, critLabel, ownerEvidence) = DescribeWorkloadFacts(w);

        var card = new
        {
            type = "AdaptiveCard",
            version = "1.4",
            body = new object[]
            {
                new
                {
                    type = "TextBlock",
                    text = $"Overdue review escalation: {w.Name}",
                    weight = "Bolder",
                    wrap = true
                },
                new
                {
                    type = "FactSet",
                    facts = new object[]
                    {
                        new { title = "Assigned team", value = _cfg.Teams[team].Name },
                        new { title = "Status", value = w.Status },
                        new { title = "Last confirmation", value = w.Confirmed ?? "Never confirmed" },
                        new { title = "Resources", value = w.Members.Count.ToString() },
                        new { title = "Owner evidence", value = ownerEvidence },
                        new { title = "Data", value = clsLabel },
                        new { title = "Outage impact", value = critLabel },
                        new { title = "Threat risk", value = DescribeRisk(w) }
                    }
                }
            },
            actions = new object[]
            {
                new
                {
                    type = "Action.OpenUrl",
                    title = "Review workload",
                    url = $"{baseUrl}/w/{w.Id}"
                }
            }
        };

        return WrapAdaptiveCard(card);
    }

    private static object WrapAdaptiveCard(object card) => new
    {
        type = "message",
        attachments = new object[]
        {
            new
            {
                contentType = "application/vnd.microsoft.card.adaptive",
                contentUrl = (string?)null,
                content = card
            }
        }
    };
}
