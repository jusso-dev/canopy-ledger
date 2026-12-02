using System.Net;
using System.Text;
using System.Text.Json;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class AzureAdapterTests
{
    private const string Sub = "11111111-1111-4111-8111-111111111111";

    private static CanopyConfig CreateConfig() => new()
    {
        Mode = "demo",
        Subscriptions = [Sub],
        Operators = ["demo-ops"],
        Teams = new Dictionary<string, TeamConfig>
        {
            ["finance"] = new() { Name = "Finance", Contact = "f@example.org", Members = ["demo-reviewer"], WorkflowEnv = "W" }
        },
        TagKeys = new TagKeysConfig { Owner = "ownerTeam", Classification = "dataClassification", Criticality = "businessCriticality" },
        Classification = new Dictionary<string, string> { ["public"] = "Public" },
        Criticality = new Dictionary<string, string> { ["low"] = "Low" }
    };

    [Fact]
    public async Task Arg_Pagination_And_Arm_Merge_Contract()
    {
        var rid = $"/subscriptions/{Sub}/resourceGroups/apps/providers/Microsoft.Web/sites/payroll";
        var tags = new Dictionary<string, string> { ["costCentre"] = "finance" };
        var calls = new List<(HttpMethod Method, string Path, string Body)>();

        var handler = new FakeArmHandler((req, body) =>
        {
            calls.Add((req.Method, req.RequestUri!.PathAndQuery, body));
            if (req.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(body);
                var hasToken = doc.RootElement.GetProperty("options").TryGetProperty("$skipToken", out var t)
                    && t.GetString() == "page2";
                if (hasToken)
                {
                    return JsonResponse(new { data = Array.Empty<object>(), resultTruncated = "false" });
                }
                return JsonResponse(new
                {
                    data = new[]
                    {
                        new
                        {
                            id = rid,
                            name = "payroll",
                            type = "Microsoft.Web/sites",
                            resourceGroup = "apps",
                            subscriptionId = Sub,
                            tags
                        }
                    },
                    resultTruncated = "false"
                }, skipToken: "page2");
            }

            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(new { properties = new { tags } });
            }

            if (req.Method == HttpMethod.Patch)
            {
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("Merge", doc.RootElement.GetProperty("operation").GetString());
                foreach (var prop in doc.RootElement.GetProperty("properties").GetProperty("tags").EnumerateObject())
                {
                    tags[prop.Name] = prop.Value.GetString()!;
                }
                return JsonResponse(new { properties = new { tags } });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var adapter = new AzureCloudAdapter(
            CreateConfig(),
            new HttpClient(handler),
            new FakeTokenProvider(),
            "https://management.azure.com");

        var items = new List<CloudResource>();
        await foreach (var item in adapter.InventoryAsync())
        {
            items.Add(item);
        }

        Assert.Single(items);
        Assert.Equal(rid, items[0].Id);

        await adapter.PatchTagsAsync(rid, new Dictionary<string, string> { ["ownerTeam"] = "finance" });
        var fetched = await adapter.GetTagsAsync(rid);
        Assert.Equal("finance", fetched["ownerTeam"]);
        Assert.Equal("finance", fetched["costCentre"]);

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Post, HttpMethod.Patch, HttpMethod.Get }, calls.Select(c => c.Method));
        Assert.Contains("/providers/Microsoft.Resources/tags/default", calls[2].Path);
    }

    [Fact]
    public async Task Truncated_Snapshot_And_Repeated_SkipToken_Throw()
    {
        var truncatedHandler = new FakeArmHandler((_, _) =>
            JsonResponse(new { data = Array.Empty<object>(), resultTruncated = "true" }));

        var adapter = new AzureCloudAdapter(CreateConfig(), new HttpClient(truncatedHandler), new FakeTokenProvider());
        await Assert.ThrowsAsync<UpstreamAzureException>(async () =>
        {
            await foreach (var _ in adapter.InventoryAsync()) { }
        });

        var loopHandler = new FakeArmHandler((_, _) =>
            JsonResponse(new { data = Array.Empty<object>() }, skipToken: "same-token"));
        var loopAdapter = new AzureCloudAdapter(CreateConfig(), new HttpClient(loopHandler), new FakeTokenProvider());
        await Assert.ThrowsAsync<UpstreamAzureException>(async () =>
        {
            await foreach (var _ in loopAdapter.InventoryAsync()) { }
        });
    }

    [Fact]
    public void CheckedId_Rejects_OutOfScope_And_Traversal_Paths()
    {
        var valid = $"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Web/sites/app";
        Assert.Equal(valid.ToLowerInvariant(), ResourceIdValidator.CheckedId(valid, [Sub]));

        var otherSub = valid.Replace(Sub, "22222222-2222-4222-8222-222222222222");
        Assert.Throws<ArgumentException>(() => ResourceIdValidator.CheckedId(otherSub, [Sub]));

        var traversal = $"/subscriptions/{Sub}/resourceGroups/../providers/Microsoft.Web/sites/app";
        Assert.Throws<ArgumentException>(() => ResourceIdValidator.CheckedId(traversal, [Sub]));
    }

    private static HttpResponseMessage JsonResponse(object body, string? skipToken = null)
    {
        var json = JsonSerializer.Serialize(body);
        if (skipToken is not null)
        {
            json = json.TrimEnd('}') + $",\"$skipToken\":\"{skipToken}\"}}";
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeTokenProvider : IArmTokenProvider
    {
        public Task<string> GetTokenAsync(CancellationToken ct = default) => Task.FromResult("fixture-token");
    }

    private sealed class FakeArmHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            return responder(request, body);
        }
    }
}
