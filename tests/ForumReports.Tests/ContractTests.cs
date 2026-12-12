using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;

namespace ForumReports.Tests;

public class ContractTests
{
    [Fact]
    public async Task Topology_manifest_matches_every_actual_service_subscription()
    {
        await using var forum = new ForumSystem();
        foreach (var (service, types) in ForumTopology.Subscriptions)
            Assert.Equal(types.Select(t => t.Name).Order(), forum.Subscriptions(service).Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Public_json_shapes_are_stable()
    {
        await using var forum = new ForumSystem();
        Assert.Equal("{\"service\":\"accounts\"}", await forum.Accounts.GetStringAsync("/health"));
        Assert.Equal("{\"service\":\"posts\"}", await forum.Posts.GetStringAsync("/health"));
        Assert.Equal("{\"service\":\"reports\"}", await forum.Reports.GetStringAsync("/health"));
        using var rules = System.Text.Json.JsonDocument.Parse(await forum.Moderation.GetStringAsync("/rules"));
        Assert.Equal("offline-structural-v1 (checks R1 and R2 only)", rules.RootElement.GetProperty("offlineAssessor").GetString());
        Assert.Equal("{\"id\":\"00000000-0000-0000-0000-000000000001\",\"userName\":\"alice\",\"isBlocked\":false,\"blockedAtUtc\":null}",
            await forum.Accounts.GetStringAsync("/users/00000000-0000-0000-0000-000000000001"));
        using var response = await forum.Accounts.PostAsync("/users", new StringContent("{\"userName\":\" \"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal("{\"error\":\"userName is required\"}", await response.Content.ReadAsStringAsync());
        Assert.Equal("{\"PostId\":\"00000000-0000-0000-0000-000000000001\",\"AuthorId\":\"00000000-0000-0000-0000-000000000002\"}",
            System.Text.Json.JsonSerializer.Serialize(new PostCreated(Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002"))));
    }
}
