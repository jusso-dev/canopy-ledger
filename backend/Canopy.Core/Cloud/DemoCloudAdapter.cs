using System.Runtime.CompilerServices;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;

namespace Canopy.Core.Cloud;

public sealed class DemoCloudAdapter : ICloudAdapter
{
    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;

    public DemoCloudAdapter(LedgerDatabase database, CanopyConfig cfg)
        : this(new SqliteLedgerRepository(database), cfg)
    {
    }

    public DemoCloudAdapter(ILedgerRepository repository, CanopyConfig cfg)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var sub = _cfg.Subscriptions[0];
        var rows = new (string Group, string Kind, string Name, string Team, string Network)[]
        {
            ("Payroll", "Microsoft.Web/sites", "payroll-web", "finance", "Enabled"),
            ("Payroll", "Microsoft.Storage/storageAccounts", "payrolldocs", "finance", "Disabled"),
            ("Payroll", "Microsoft.Sql/servers", "shared-sql", "", ""),
            ("Reporting", "Microsoft.Web/sites", "report-api", "finance", ""),
            ("Reporting", "Microsoft.Storage/storageAccounts", "reportarchive", "platform", ""),
            ("Archive", "Microsoft.Storage/storageAccounts", "oldarchive", "", "")
        };

        var keys = _cfg.TagKeys;

        foreach (var (group, kind, name, team, network) in rows)
        {
            ct.ThrowIfCancellationRequested();
            var rid = $"/subscriptions/{sub}/resourceGroups/{group}/providers/{kind}/{name}";
            var ridLower = rid.ToLowerInvariant();

            var tags = new Dictionary<string, string>
            {
                ["workload"] = group,
                ["costCentre"] = "operations"
            };

            if (!string.IsNullOrEmpty(team))
            {
                tags[keys.Owner] = team;
                tags[keys.Classification] = "confidential";
                tags[keys.Criticality] = "high";
            }

            _repository.UpsertDemoTagsIfMissing(ridLower, CanonicalJson.Dump(tags));

            var currentTags = ReadTags(ridLower);
            yield return new CloudResource
            {
                Id = rid,
                Name = name,
                Type = kind,
                ResourceGroup = group,
                SubscriptionId = sub,
                Tags = currentTags,
                PublicNetworkAccess = network
            };
        }

        await Task.CompletedTask;
    }

    public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ReadTags(resourceId.ToLowerInvariant()));
    }

    public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var ridLower = resourceId.ToLowerInvariant();
        var current = ReadTags(ridLower);
        var merged = TagHelpers.MergeTags(current, changes);
        _repository.UpdateDemoTags(ridLower, CanonicalJson.Dump(merged));
        return Task.CompletedTask;
    }

    private Dictionary<string, string> ReadTags(string ridLower)
    {
        var json = _repository.GetDemoTags(ridLower);
        if (json is null)
        {
            throw new KeyNotFoundException($"Demo resource tags not found: {ridLower}");
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
    }
}
