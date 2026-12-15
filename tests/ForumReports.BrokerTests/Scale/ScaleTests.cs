using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Accounts.Api;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moderation.Api;
using Posts.Api;
using Reports.Api;
using Reports.Core;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace ForumReports.BrokerTests.Scale;

public class ScaleTests
{
    [Fact, Trait("Category", "Scale")]
    public async Task Scale_out_and_back_under_traffic_recovers_leases_and_enforces_one_block()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        await using var cluster = new ProcessCluster();
        await cluster.InitializeAsync(ct);
        var first = await cluster.StartAsync(ct);
        await using var accounts = new AccountsDbContext(Options<AccountsDbContext>("Accounts"));
        await using var posts = new PostsDbContext(Options<PostsDbContext>("Posts"));
        await using var reports = new ReportsDbContext(Options<ReportsDbContext>("Reports"));
        await using var moderation = new ModerationDbContext(Options<ModerationDbContext>("Moderation"));

        DbContextOptions<T> Options<T>(string name) where T : DbContext =>
            new DbContextOptionsBuilder<T>().UseNpgsql(cluster.Databases[name]).Options;

        var author = await CreateAsync(first.Accounts, "/users", new { userName = "author" }, ct);
        await UntilAsync("author projection", () => posts.KnownUsers.AnyAsync(u => u.UserId == author, ct), ct);
        var reporters = new List<Guid>();
        var postIds = new List<Guid>();

        async Task SubmitPairAsync(Replicas primary, Replicas other)
        {
            for (var i = 0; i < 2; i++)
            {
                var api = i == 0 ? primary : other;
                reporters.Add(await CreateAsync(api.Accounts, "/users", new { userName = $"reporter-{reporters.Count}" }, ct));
                postIds.Add(await CreateAsync(api.Posts, "/posts",
                    new { content = $"Post {postIds.Count} https://example.org https://example.org https://example.org" }, ct, author));
            }
            await UntilAsync("user and post projections", async () =>
                await reports.KnownUsers.CountAsync(ct) == reporters.Count + 1 &&
                await reports.KnownPosts.CountAsync(ct) == postIds.Count &&
                await moderation.Posts.CountAsync(ct) == postIds.Count, ct);

            foreach (var i in new[] { reporters.Count - 2, reporters.Count - 1 })
            {
                var payload = new { postId = postIds[i], reason = "spam" };
                var statuses = await Task.WhenAll(PostAsync(primary.Reports, "/reports", payload, reporters[i], ct),
                    PostAsync(other.Reports, "/reports", payload, reporters[i], ct));
                Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, statuses.Order());
            }
        }

        await SubmitPairAsync(first, first);
        await UntilAsync("two calls on the first worker", () => Task.FromResult(cluster.Calls == 2), ct);
        var second = await UnderTrafficAsync(first, reporters[0], postIds[1], () => cluster.StartAsync(ct), ct);
        await SubmitPairAsync(first, second);
        await UntilAsync("four simultaneous inferences", () => Task.FromResult(cluster.Calls == 4), ct);
        Assert.Equal(4, await moderation.Jobs.CountAsync(j => j.Attempts == 1 && j.LeaseToken != null, ct));

        await UnderTrafficAsync(second, reporters[0], postIds[1], async () =>
        {
            await first.Moderation.StopAsync(crash: true);
            cluster.ReleaseModel();
            await Task.WhenAll(first.Accounts.StopAsync(false), first.Posts.StopAsync(false), first.Reports.StopAsync(false));
            return second;
        }, ct);

        await UntilAsync("surviving worker completed its own jobs", async () =>
            await moderation.Assessments.CountAsync(ct) == 2 && await moderation.Jobs.CountAsync(ct) == 2, ct);
        await SubmitPairAsync(second, second);
        await UntilAsync("four valid votes before lease expiry", () =>
            reports.ReportedUserCounters.AnyAsync(c => c.UserId == author && c.DistinctReporters == 4, ct), ct);
        Assert.False(await accounts.Users.AnyAsync(u => u.IsBlocked, ct));

        // Wait for the real lease deadline. The test never rewrites jobs or advances the database clock.
        await UntilAsync("lease recovery and block propagation", async () =>
            await reports.ReportedUserCounters.AnyAsync(c => c.UserId == author && c.DistinctReporters == 6, ct) &&
            await posts.BlockedAuthors.AnyAsync(b => b.UserId == author, ct) &&
            await reports.BlockedUsers.AnyAsync(b => b.UserId == author, ct), ct);
        Assert.Equal(8, cluster.Calls);
        Assert.Equal(6, await HandledAsync<ReportsSubmitted>(moderation, ct));

        var rows = await reports.Reports.AsNoTracking().OrderByDescending(r => r.CreatedAtUtc).ToArrayAsync(ct);
        Assert.Equal(reporters.Order(), rows.Select(r => r.ReporterId).Order());
        Assert.All(rows, r => Assert.Equal(ReportStatus.Valid, r.Status));
        var blocked = await accounts.Users.SingleAsync(u => u.IsBlocked, ct);
        Assert.Equal(author, blocked.Id);
        var blockedAt = blocked.BlockedAtUtc;
        Assert.NotNull(blockedAt);

        // New envelope IDs, reverse submission order, after verdicts and block have propagated.
        await ReplayAsync<ReportsDbContext>(cluster, "Reports", rows.Select(r => (object)new ReportSubmitted(
            r.Id, r.ReporterId, author, r.PostId, r.Reason, true)), ct);
        await ReplayAsync<AccountsDbContext>(cluster, "Accounts", [new UserCreated(author)], ct);
        await UntilAsync("late submissions and identity replay handled", async () =>
            await HandledAsync<ReportSubmitted>(moderation, ct) == 6 &&
            // One message per assessed post, then at least one for the replayed reports.
            await HandledAsync<ReportsAssessed>(reports, ct) >= 7 &&
            await HandledAsync<UserCreated>(reports, ct) == 8 &&
            await HandledAsync<UserCreated>(posts, ct) == 8, ct);

        Assert.Equal(1, await HandledAsync<UserReportThresholdReached>(accounts, ct));
        Assert.Equal(1, await HandledAsync<UsersBlocked>(posts, ct));
        Assert.Equal(1, await HandledAsync<UsersBlocked>(reports, ct));
        Assert.Equal(blockedAt, (await posts.BlockedAuthors.SingleAsync(ct)).BlockedAtUtc);
        Assert.Equal(author, (await reports.BlockedUsers.SingleAsync(ct)).UserId);
        Assert.Equal(6, (await reports.ReportedUserCounters.SingleAsync(ct)).DistinctReporters);
        var users = reporters.Append(author).Order().ToArray();
        Assert.Equal(users, (await posts.KnownUsers.Select(u => u.UserId).ToArrayAsync(ct)).Order());
        Assert.Equal(users, (await reports.KnownUsers.Select(u => u.UserId).ToArrayAsync(ct)).Order());
        Assert.Equal(postIds.Order(), (await reports.KnownPosts.Where(p => p.AuthorId == author)
            .Select(p => p.PostId).ToArrayAsync(ct)).Order());
        Assert.Equal(postIds.Order(), (await moderation.Posts.Where(p => p.AuthorId == author)
            .Select(p => p.PostId).ToArrayAsync(ct)).Order());
        Assert.Equal(6, await moderation.Assessments.CountAsync(ct));
        Assert.Equal(6, await moderation.Reports.CountAsync(ct));
        Assert.False(await moderation.Jobs.AnyAsync(ct));
        Assert.Equal(8, cluster.Calls);
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(second.Posts, "/posts", new { content = "blocked" }, author, ct));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(second.Reports, "/reports",
            new { postId = postIds[0], reason = "blocked" }, author, ct));
    }

    private static Task<int> HandledAsync<T>(DbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM "wolverine"."wolverine_incoming_envelopes"
            WHERE "status" = 'Handled' AND "message_type" = {typeof(T).FullName}
            """).SingleAsync(ct);

    private static async Task ReplayAsync<T>(ProcessCluster cluster, string name, IEnumerable<object> messages,
        CancellationToken ct) where T : DbContext
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var config = builder.Configuration;
        config["RabbitMq:Host"] = cluster.Broker.Host;
        config["RabbitMq:Port"] = cluster.Broker.Port.ToString();
        config["RabbitMq:User"] = cluster.Broker.User;
        config["RabbitMq:Password"] = cluster.Broker.Password;
        config["RabbitMq:QueuePrefix"] = cluster.Broker.QueuePrefix;
        builder.Services.AddMessaging<T>(config, cluster.Databases[name], name.ToLowerInvariant());
        builder.Services.ConfigureWolverine(options => options.DisableAllExternalListeners = true);
        using var host = builder.Build();
        await host.StartAsync(ct);
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<T>>();
            foreach (var message in messages) await outbox.PublishAsync(message);
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static async Task<Replicas> UnderTrafficAsync(Replicas live, Guid reporter, Guid post,
        Func<Task<Replicas>> change, CancellationToken ct)
    {
        var transition = change();
        do
        {
            // Retry against a different post by the same author throughout the transition.
            Assert.Equal(HttpStatusCode.Conflict, await PostAsync(live.Reports, "/reports",
                new { postId = post, reason = "duplicate" }, reporter, ct));
            await live.Accounts.Http.GetStringAsync($"/users/{reporter}", ct);
            await live.Posts.Http.GetStringAsync("/posts", ct);
            await live.Moderation.Http.GetStringAsync("/rules", ct);
            await Task.Delay(150, ct);
        } while (!transition.IsCompleted);
        return await transition;
    }

    private static async Task<Guid> CreateAsync(ApiProcess api, string path, object payload, CancellationToken ct,
        Guid? user = null)
    {
        using var request = Request(path, payload, user);
        using var response = await api.Http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static async Task<HttpStatusCode> PostAsync(ApiProcess api, string path, object payload, Guid user, CancellationToken ct)
    {
        using var request = Request(path, payload, user);
        using var response = await api.Http.SendAsync(request, ct);
        return response.StatusCode;
    }

    private static HttpRequestMessage Request(string path, object payload, Guid? user)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        if (user.HasValue) request.Headers.Add("X-User-Id", user.Value.ToString());
        return request;
    }

    private static async Task UntilAsync(string stage, Func<Task<bool>> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(105);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {stage}.");
            await Task.Delay(250, ct);
        }
    }
}
