using System.Net;
using Microsoft.EntityFrameworkCore;
using Reports.Api;

namespace ForumReports.Tests;

public class AdmissionTests
{
    [Fact]
    public async Task Shutdown_drains_queued_work_and_refuses_new_work()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new GroupedWork<int, int>("read", 1, 1, 1, async items =>
        {
            started.TrySetResult();
            await release.Task;
            return items;
        });
        var active = queue.RunAsync(1, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = queue.RunAsync(2, default);
        var stopping = queue.StopAsync();
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await active);
        Assert.Equal(2, await pending);
        await Assert.ThrowsAsync<SubmissionUnavailableException>(() => queue.RunAsync(3, default));
    }

    [Fact]
    public async Task Saturated_reads_return_retry_after_and_recover_when_the_database_unblocks()
    {
        await using var forum = new ForumSystem(reporting: o =>
        {
            o.QueueCapacity = 1;
            o.ReadWorkers = 1;
            o.MaxReasonLength = 4;
        });
        var post = await forum.CreatePostAsync(await forum.CreateUserAsync());
        var reporter = await forum.CreateUserAsync();
        var invalid = await forum.ReportAsync(reporter, post, "12345");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("max 4 characters", await invalid.Content.ReadAsStringAsync());

        await forum.WithReportsDbAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "KnownUsers" IN ACCESS EXCLUSIVE MODE""");
            var active = forum.ReportAsync(reporter, post);
            await ForumSystem.EventuallyAsync(async () => await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "pg_locks" WHERE "relation" = '"KnownUsers"'::regclass
                    AND "database" = (SELECT "oid" FROM "pg_database" WHERE "datname" = current_database())
                    AND NOT "granted") AS "Value"
                """).SingleAsync());
            var contenders = new[] { forum.ReportAsync(reporter, post), forum.ReportAsync(reporter, post) };
            var refused = await await Task.WhenAny(contenders).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
            await tx.RollbackAsync();
            var results = await Task.WhenAll(contenders.Append(active));
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
            return true;
        });
        Assert.Equal(HttpStatusCode.Conflict, (await forum.ReportAsync(reporter, post)).StatusCode);
    }
}
