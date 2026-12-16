using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Reports.Api;

namespace ForumReports.Tests;

/// <summary>Simulate missing outcomes after delivery retries are exhausted.</summary>
public class ReconcilerTests
{
    private static readonly DateTime LongAgo = DateTime.UtcNow.AddMinutes(-10);

    [Fact]
    public async Task Never_retried_report_precedes_a_full_batch_of_older_recently_retried_reports()
    {
        await using var forum = new ForumSystem(true);
        var id = Guid.NewGuid();
        await forum.WithReportsDbAsync(async db =>
        {
            for (var i = 0; i <= 50; i++)
                db.Reports.Add(new Report
                {
                    Id = i == 50 ? id : Guid.NewGuid(),
                    ReporterId = Guid.NewGuid(),
                    ReportedUserId = Guid.NewGuid(),
                    PostId = Guid.NewGuid(),
                    Reason = "spam",
                    Status = ReportStatus.Pending,
                    CreatedAtUtc = LongAgo.AddSeconds(i),
                    LastSubmittedAtUtc = i == 50 ? null : LongAgo.AddMinutes(5)
                });
            return await db.SaveChangesAsync();
        });

        Assert.Equal(50, await forum.ReconcileAsync());
        Assert.True(await forum.WithReportsDbAsync(db => db.Reports.AnyAsync(r => r.Id == id && r.LastSubmittedAtUtc != null)));
        Assert.Equal(1, await forum.ReconcileAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Competing_reconcilers_publish_once_for_the_same_stale_row(bool pending)
    {
        await using var forum = new ForumSystem(requireModeration: true);
        var author = await forum.CreateUserAsync();
        if (pending)
        {
            var post = await forum.CreatePostAsync(author, ModerationTests.Flood);
            await AddPendingReportAsync(forum, Guid.NewGuid(), author, post, LongAgo);
        }
        else
        {
            await forum.WithReportsDbAsync(db =>
            {
                db.ReportedUserCounters.Add(new ReportedUserCounter { UserId = author, DistinctReporters = 5 });
                return db.SaveChangesAsync();
            });
        }

        var counts = await forum.WithReportsDbAsync(async db =>
        {
            // Hold the row until both sessions have read the same eligible version.
            await using var tx = await db.Database.BeginTransactionAsync();
            if (pending)
                await db.Reports.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, r => r.Status));
            else
                await db.ReportedUserCounters.ExecuteUpdateAsync(s => s.SetProperty(c => c.DistinctReporters, 5));

            var passes = Task.WhenAll(forum.ReconcileAsync(), forum.ReconcileAsync());
            await ForumSystem.EventuallyAsync(() => forum.WithReportsDbAsync(async observer =>
                await observer.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value" FROM "pg_stat_activity"
                    WHERE "datname" = current_database() AND "wait_event_type" = 'Lock'
                    """).SingleAsync() >= 2));
            await tx.RollbackAsync();
            return await passes;
        });

        Assert.Equal(new[] { 0, 1 }, counts.Order());
        await ForumSystem.EventuallyAsync(() => Task.FromResult(pending
            ? forum.Published<AssessmentRequest>().Any()
            : forum.Published<UserReportThresholdReached>().Any()));
        await forum.WaitUntilQuietAsync();
        if (pending) Assert.Single(forum.Published<AssessmentRequest>());
        else Assert.Single(forum.Published<UserReportThresholdReached>());
    }

    [Fact]
    public async Task Report_left_pending_by_a_lost_request_is_assessed_after_reconciliation()
    {
        await using var forum = new ForumSystem(requireModeration: true);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, ModerationTests.Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        // The report exists, but its AssessmentRequest never reached Moderation.
        await AddPendingReportAsync(forum, Guid.NewGuid(), author, post, LongAgo);

        Assert.Equal(1, await forum.ReconcileAsync());

        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).DistinctReporters == 1);
        Assert.Equal(ReportStatus.Valid, (await forum.GetReportSummaryAsync(author)).Reports.Single().Status);
        Assert.Equal(0, await forum.ReconcileAsync());
    }

    [Fact]
    public async Task Report_whose_verdict_was_lost_gets_the_same_verdict_again()
    {
        await using var forum = new ForumSystem(requireModeration: true);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, ModerationTests.Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var reportId = Guid.NewGuid();
        var reporter = Guid.NewGuid();
        // Moderation assesses the report, but Reports does not have it yet, so the verdict is lost.
        var submitted = new AssessmentsRequested([new(reportId, author, post)]);
        await forum.DeliverAsync(submitted);
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<ReportAssessed>().Any()));
        await forum.WaitUntilQuietAsync();
        await AddPendingReportAsync(forum, reportId, author, post, LongAgo, reporter);

        Assert.Equal(1, await forum.ReconcileAsync());

        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).DistinctReporters == 1);
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Assessments.CountAsync()));
    }

    [Fact]
    public async Task Fresh_pending_report_is_left_alone()
    {
        await using var forum = new ForumSystem(requireModeration: true);
        var author = await forum.CreateUserAsync();
        await AddPendingReportAsync(forum, Guid.NewGuid(), author, Guid.NewGuid(), DateTime.UtcNow);

        Assert.Equal(0, await forum.ReconcileAsync());
        Assert.Empty(forum.Published<AssessmentRequest>());
    }

    [Fact]
    public async Task Lost_threshold_event_is_announced_again_until_the_account_is_blocked()
    {
        await using var forum = new ForumSystem();
        var user = await forum.CreateUserAsync();
        // Five valid reports were counted, but the single threshold event never reached Accounts.
        await forum.WithReportsDbAsync(async db =>
        {
            db.ReportedUserCounters.Add(new ReportedUserCounter { UserId = user, DistinctReporters = 5, ThresholdAnnouncedAtUtc = LongAgo });
            return await db.SaveChangesAsync();
        });

        Assert.Equal(1, await forum.ReconcileAsync());

        await forum.WaitUntilBlockedEverywhereAsync(user);
        await forum.WithReportsDbAsync(db => db.ReportedUserCounters
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, LongAgo)));
        Assert.Equal(0, await forum.ReconcileAsync());
        Assert.Single(forum.Published<UserBlocked>());
    }

    // Posts and Reports dead-lettered UserBlocked. Reports still sees an unanswered threshold and asks again.
    [Fact]
    public async Task Lost_block_event_is_republished_with_the_original_time()
    {
        await using var forum = new ForumSystem();
        var user = await forum.CreateUserAsync();
        await forum.DeliverAsync(new UserReportThresholdReached(user, 5));
        await forum.WaitUntilBlockedEverywhereAsync(user);
        await forum.WaitUntilQuietAsync();
        var blockedAt = (await forum.GetUserAsync(user)).BlockedAtUtc;
        await forum.WithReportsDbAsync(async db =>
        {
            db.ReportedUserCounters.Add(new ReportedUserCounter { UserId = user, DistinctReporters = 5, ThresholdAnnouncedAtUtc = LongAgo });
            await db.SaveChangesAsync();
            return await db.BlockedUsers.Where(b => b.UserId == user).ExecuteDeleteAsync();
        });
        await forum.WithPostsDbAsync(db => db.BlockedAuthors.Where(b => b.UserId == user).ExecuteDeleteAsync());

        Assert.Equal(1, await forum.ReconcileAsync());

        await forum.WaitUntilBlockedEverywhereAsync(user);
        Assert.Equal(blockedAt, await forum.WithPostsDbAsync(db => db.BlockedAuthors.Where(b => b.UserId == user)
            .Select(b => (DateTime?)b.BlockedAtUtc).SingleAsync()));
        Assert.Equal(blockedAt, (await forum.GetUserAsync(user)).BlockedAtUtc);
        // Once Reports knows the block, the threshold is no longer unanswered.
        await forum.WithReportsDbAsync(db => db.ReportedUserCounters
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, LongAgo)));
        Assert.Equal(0, await forum.ReconcileAsync());
    }

    private static Task<int> AddPendingReportAsync(
        ForumSystem forum, Guid reportId, Guid reportedUser, Guid post, DateTime createdAtUtc, Guid? reporter = null) =>
        forum.WithReportsDbAsync(async db =>
        {
            db.Reports.Add(new Report
            {
                Id = reportId,
                ReporterId = reporter ?? Guid.NewGuid(),
                ReportedUserId = reportedUser,
                PostId = post,
                Reason = "spam",
                Status = ReportStatus.Pending,
                CreatedAtUtc = createdAtUtc,
            });
            return await db.SaveChangesAsync();
        });
}
