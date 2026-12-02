using System.Text;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;

namespace Canopy.Core.Domain;

public delegate Task CardDeliveryDelegate(CanopyConfig cfg, string team, object payload, CancellationToken ct);

public sealed class NotificationService
{
    private readonly LedgerDatabase _database;
    private readonly CanopyConfig _cfg;
    private readonly LedgerService _ledger;
    private readonly HttpClient _http;

    public NotificationService(LedgerDatabase database, CanopyConfig cfg, LedgerService ledger, HttpClient? httpClient = null)
    {
        _database = database;
        _cfg = cfg;
        _ledger = ledger;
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
        using var conn = _database.Connect();

        var workloadIds = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM workloads ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                workloadIds.Add(reader.GetString(0));
            }
        }

        var deliver = customDeliver ?? SendCardAsync;
        var effectiveBase = string.IsNullOrEmpty(baseUrl) ? "http://localhost:8080" : baseUrl;

        foreach (var wid in workloadIds)
        {
            var outcome = await LedgerDatabase.WithImmediateTransactionAsync<NotificationResult?>(conn, async () =>
            {
                var w = _ledger.LoadWorkload(conn, wid);
                var team = w.Assigned;
                if (string.Equals(w.Status, "Confirmed", StringComparison.Ordinal) || string.IsNullOrEmpty(team))
                {
                    return null;
                }

                var cycle = $"{w.Revision}:{team}:{w.Status}";
                var alreadySent = LedgerDatabase.ExecuteScalar<long>(
                    conn,
                    "SELECT count(*) FROM deliveries WHERE workload=$wid AND cycle=$cycle",
                    ("$wid", w.Id),
                    ("$cycle", cycle));

                if (alreadySent > 0)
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
                    LedgerDatabase.WriteAudit(
                        conn,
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
                LedgerDatabase.ExecuteNonQuery(
                    conn,
                    "INSERT INTO deliveries(workload, cycle, at) VALUES($wid, $cycle, $at)",
                    ("$wid", w.Id),
                    ("$cycle", cycle),
                    ("$at", stamp));

                var state = _cfg.Mode == "demo" ? "demo-card" : "workflow-accepted";
                LedgerDatabase.WriteAudit(
                    conn,
                    "scheduler",
                    state,
                    w.Id,
                    new Dictionary<string, object> { ["team"] = team });

                return new NotificationResult { WorkloadId = w.Id, State = state };
            });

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
