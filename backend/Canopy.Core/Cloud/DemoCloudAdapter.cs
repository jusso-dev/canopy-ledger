using System.Runtime.CompilerServices;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;

namespace Canopy.Core.Cloud;

public sealed class DemoCloudAdapter : ICloudAdapter
{
    private readonly LedgerDatabase _database;
    private readonly CanopyConfig _cfg;

    public DemoCloudAdapter(LedgerDatabase database, CanopyConfig cfg)
    {
        _database = database;
        _cfg = cfg;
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
        using var conn = _database.Connect();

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

            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT OR IGNORE INTO demo_tags VALUES($id, $tags)",
                ("$id", ridLower),
                ("$tags", CanonicalJson.Dump(tags)));

            var currentTags = ReadTagsFromConnection(conn, ridLower);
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
        var ambient = _database.AmbientConnection;
        if (ambient is not null)
        {
            return Task.FromResult(ReadTagsFromConnection(ambient, resourceId.ToLowerInvariant()));
        }

        using var conn = _database.Connect();
        return Task.FromResult(ReadTagsFromConnection(conn, resourceId.ToLowerInvariant()));
    }

    public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        var ridLower = resourceId.ToLowerInvariant();
        var ambient = _database.AmbientConnection;
        if (ambient is not null)
        {
            var currentAmbient = ReadTagsFromConnection(ambient, ridLower);
            var mergedAmbient = TagHelpers.MergeTags(currentAmbient, changes);
            LedgerDatabase.ExecuteNonQuery(
                ambient,
                "UPDATE demo_tags SET tags=$tags WHERE id=$id",
                ("$tags", CanonicalJson.Dump(mergedAmbient)),
                ("$id", ridLower));
            return Task.CompletedTask;
        }

        using var conn = _database.Connect();
        var current = ReadTagsFromConnection(conn, ridLower);
        var merged = TagHelpers.MergeTags(current, changes);
        LedgerDatabase.ExecuteNonQuery(
            conn,
            "UPDATE demo_tags SET tags=$tags WHERE id=$id",
            ("$tags", CanonicalJson.Dump(merged)),
            ("$id", ridLower));
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> ReadTagsFromConnection(Microsoft.Data.Sqlite.SqliteConnection conn, string ridLower)
    {
        var json = LedgerDatabase.ExecuteScalar<string>(
            conn,
            "SELECT tags FROM demo_tags WHERE id=$id",
            ("$id", ridLower));

        if (json is null)
        {
            throw new KeyNotFoundException($"Demo resource tags not found: {ridLower}");
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
    }
}
