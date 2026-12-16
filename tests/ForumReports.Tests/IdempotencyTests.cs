using System.Net;
using System.Net.Http.Json;
using Accounts.Api;
using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ForumReports.Tests;

public class IdempotencyTests
{
    [Fact]
    public async Task Overlapping_user_creation_has_one_user_and_one_creation_event()
    {
        await using var forum = new ForumSystem();
        const string name = "same-name";
        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(() => forum.Accounts.PostAsJsonAsync("/users", new CreateUserRequest(name)))));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(11, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var id = (await responses.Single(r => r.StatusCode == HttpStatusCode.Created).Content.ReadFromJsonAsync<UserResponse>())!.Id;
        Assert.Equal(1, await forum.WithAccountsDbAsync(db => db.Users.CountAsync(u => u.UserName == name)));
        await forum.WaitUntilQuietAsync();
        Assert.Equal(1, forum.Published<UserCreated>().Count(m => m.UserId == id));
    }

    [Fact]
    public async Task Overlapping_and_repeated_threshold_deliveries_block_once_and_repeat_the_original_event()
    {
        await using var forum = new ForumSystem();
        var id = await forum.CreateUserAsync();
        var envelope = new UserReportThresholdReached(id, 5);
        await OverlapAsync(() => forum.DeliverAsync(envelope));
        await forum.DeliverAsync(envelope);
        await forum.WaitUntilBlockedEverywhereAsync(id);
        await forum.WaitUntilQuietAsync();
        var blockedAt = (await forum.GetUserAsync(id)).BlockedAtUtc;
        Assert.NotNull(blockedAt);
        // Each delivery after the first repeats the same event, so projections stay identical.
        Assert.All(forum.Published<UserBlocked>(), e => Assert.Equal(new UserBlocked(id, blockedAt.Value), e));
        Assert.Equal(blockedAt, await forum.WithPostsDbAsync(db => db.BlockedAuthors.Where(b => b.UserId == id)
            .Select(b => (DateTime?)b.BlockedAtUtc).SingleAsync()));
    }

    [Fact]
    public async Task Overlapping_threshold_batches_block_each_user_once_with_one_time()
    {
        await using var forum = new ForumSystem();
        var users = await forum.CreateUsersAsync(20);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(async () =>
        {
            foreach (var batch in users.OrderBy(u => HashCode.Combine(u, seed)).Chunk(7))
                await forum.DeliverToAccountsAsync(batch.Select(u => new UserReportThresholdReached(u, 5)).ToArray());
        })));
        await forum.WaitUntilQuietAsync();
        Assert.Equal(20, forum.Published<UserBlocked>().Distinct().Count());
        foreach (var user in users) await forum.WaitUntilBlockedEverywhereAsync(user);
    }

    [Fact]
    public async Task Unknown_threshold_is_a_failure_and_can_be_retried_after_user_creation()
    {
        await using var forum = new ForumSystem();
        var id = Guid.NewGuid();
        var envelope = new UserReportThresholdReached(id, 5);
        var known = await forum.CreateUserAsync();
        var partial = await Assert.ThrowsAsync<Wolverine.ApplyItemException>(() =>
            forum.DeliverToAccountsAsync(new[] { envelope, new UserReportThresholdReached(known, 5) }));
        Assert.Equal(envelope, Assert.Single(partial.PoisonItems));
        await forum.WaitUntilBlockedEverywhereAsync(known);
        Assert.Equal(known, Assert.Single(forum.Published<UserBlocked>().Distinct()).UserId);
        await forum.WithAccountsDbAsync(async db =>
        {
            db.Users.Add(new User { Id = id, UserName = "late-user" });
            return await db.SaveChangesAsync();
        });
        await forum.DeliverAsync(envelope);
        Assert.True((await forum.GetUserAsync(id)).IsBlocked);
    }

    [Fact]
    public async Task Every_projection_accepts_overlapping_and_repeated_events()
    {
        await using var forum = new ForumSystem();
        var id = Guid.NewGuid();
        var post = Guid.NewGuid();
        var created = new UserCreated(id);
        var posted = new PostCreated(post, id);
        var blocked = new UsersBlocked([new(id, DateTime.UtcNow)]);
        foreach (var envelope in new object[] { created, posted, blocked })
        {
            await OverlapAsync(() => forum.DeliverAsync(envelope));
            await forum.DeliverAsync(envelope);
        }
        Assert.Equal(1, await forum.WithPostsDbAsync(db => db.KnownUsers.CountAsync(u => u.UserId == id)));
        Assert.Equal(1, await forum.WithReportsDbAsync(db => db.KnownUsers.CountAsync(u => u.UserId == id)));
        Assert.Equal(1, await forum.WithReportsDbAsync(db => db.KnownPosts.CountAsync(p => p.PostId == post && p.AuthorId == id)));
        Assert.Equal(1, await forum.WithPostsDbAsync(db => db.BlockedAuthors.CountAsync(u => u.UserId == id)));
        Assert.Equal(1, await forum.WithReportsDbAsync(db => db.BlockedUsers.CountAsync(u => u.UserId == id)));
    }

    private static async Task OverlapAsync(Func<Task> action)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            await action();
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(deliveries);
    }
}
