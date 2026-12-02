using System.Text;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;

namespace Canopy.Core.Domain;

public delegate Task CardDeliveryDelegate(CanopyConfig cfg, string team, object payload, CancellationToken ct);

public sealed class NotificationService
{
    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;
    private readonly LedgerService _ledger;
    private readonly HttpClient _http;

    public NotificationService(LedgerDatabase database, CanopyConfig cfg, LedgerService ledger, HttpClient? httpClient = null)
        : this(new SqliteLedgerRepository(database), cfg, ledger, httpClient)
    {
    }

    public NotificationService(ILedgerRepository repository, CanopyConfig cfg, LedgerService ledger, HttpClient? httpClient = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _http = httpClient ?? CreateDefaultHttpClient();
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

    public async Task SendCardAsync(CanopyConfig cfg, string team, object payload, CancellationToken ct = default)
    {
        var envVar = cfg.Teams[team].WorkflowEnv;
        var url = Environment.GetEnvironmentVariable(envVar) ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new ValidationException("Configure an HTTPS Teams Workflow URL for this team");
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
            var outcome = await _repository.RunInTransactionAsync<NotificationResult?>(async tx =>
            {
                var w = _ledger.LoadWorkload(tx, wid);
                var team = w.Assigned;
                if (string.Equals(w.Status, "Confirmed", StringComparison.Ordinal) || string.IsNullOrEmpty(team))
                {
                    return null;
                }

                var cycle = $"{w.Revision}:{team}:{w.Status}";
                if (tx.HasDelivery(w.Id, cycle))
                {
                    return null;
                }

                var payload = BuildAdaptiveCardPayload(w, team, effectiveBase);

                try
                {
                    if (_cfg.Mode == "azure" || customDeliver is not null)
                    {
                        await deliver(_cfg, team, payload, ct);
                    }
                }
                catch (Exception exc) when (exc is ValidationException or ArgumentException or IOException or HttpRequestException or InvalidOperationException or TaskCanceledException)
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
                    return new NotificationResult { WorkloadId = w.Id, State = "failed" };
                }

                var stamp = LedgerDatabase.NowIso();
                tx.InsertDelivery(w.Id, cycle, stamp);

                var state = _cfg.Mode == "demo" ? "demo-card" : "workflow-accepted";
                tx.WriteAudit(
                    "scheduler",
                    state,
                    w.Id,
                    new Dictionary<string, object> { ["team"] = team });

                return new NotificationResult { WorkloadId = w.Id, State = state };
            }, ct);

            if (outcome is not null)
            {
                results.Add(outcome);
            }
        }

        return results;
    }

    private object BuildAdaptiveCardPayload(WorkloadView w, string team, string baseUrl)
    {
        var clsKey = w.Classification ?? w.SuggestedClassification;
        var critKey = w.Criticality ?? w.SuggestedCriticality;

        var clsLabel = clsKey is not null && _cfg.Classification.TryGetValue(clsKey, out var cVal) ? cVal : "Unknown";
        var critLabel = critKey is not null && _cfg.Criticality.TryGetValue(critKey, out var crVal) ? crVal : "Unknown";
        var ownerEvidence = w.Evidence.TryGetValue("owner", out var votes) && votes.Count > 0
            ? string.Join(", ", votes.Select(kvp => $"{kvp.Key} ({kvp.Value})"))
            : "Unknown";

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
                        new { title = "Outage impact", value = critLabel }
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

        return new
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
}
