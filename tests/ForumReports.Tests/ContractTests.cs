using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

namespace ForumReports.Tests;

public class ContractTests
{
    [Fact]
    public void Assessment_requests_carry_only_the_binding_and_optional_trace()
    {
        var request = new AssessmentRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var batch = new AssessmentsRequested([request, request with { TraceParent = "trace" }]);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(batch);
        var items = json.GetProperty("Requests");
        Assert.Equal(["PostId", "ReportId", "ReportedUserId"], items[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("trace", items[1].GetProperty("TraceParent").GetString());
    }

    [Fact]
    public async Task Topology_manifest_matches_every_actual_service_subscription()
    {
        await using var forum = new ForumSystem();
        foreach (var (service, types) in ForumTopology.Subscriptions)
            Assert.Equal(types.Select(t => t.Name).Order(), forum.Subscriptions(service).Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Demo_users_are_opt_in_and_concurrent_seeds_publish_once_per_insert()
    {
        await using var forum = new ForumSystem();
        Assert.Equal("[]", await forum.Accounts.GetStringAsync("/users"));
        await forum.CreateUserAsync();
        await Task.WhenAll(forum.SeedAccountsAsync(), forum.SeedAccountsAsync());
        await forum.SeedAccountsAsync();
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<UserCreated>().Count() >= 8));
        Assert.Equal(8, forum.Published<UserCreated>().Count());
        Assert.Equal(8, forum.Published<UserCreated>().Select(e => e.UserId).Distinct().Count());
        Assert.Equal(8, await forum.WithAccountsDbAsync(db => db.Users.CountAsync()));
    }

    [Fact]
    public async Task Public_json_shapes_are_stable()
    {
        await using var forum = new ForumSystem();
        await forum.SeedAccountsAsync();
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
