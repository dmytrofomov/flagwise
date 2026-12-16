using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;
using Wolverine;

namespace ForumReports.Tests;

public class ModerationTests
{
    public const string Flood = "https://example.org https://example.org https://example.org";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflicts_are_isolated_regardless_of_delivery_order(bool reverse)
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = Guid.NewGuid();
        var other = Guid.NewGuid();
        await forum.DeliverAsync(new PostCreated(post, author, Flood));
        await forum.DeliverAsync(new PostCreated(other, author, Flood));
        var request = new AssessmentRequest(Guid.NewGuid(), author, post);
        AssessmentsRequested[] requests = [new([request]), new([request with { PostId = other }])];
        if (reverse) Array.Reverse(requests);
        var error = await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToModerationAsync(requests));
        Assert.Equal(2, error.PoisonItems.Count());
        Assert.False(await forum.WithModerationDbAsync(db => db.Reports.AnyAsync()));

        var clean = Guid.NewGuid();
        await forum.WithReportsDbAsync(async db =>
        {
            foreach (var id in new[] { request.ReportId, clean })
                db.Reports.Add(new Reports.Core.Report
                {
                    Id = id,
                    ReporterId = Guid.NewGuid(),
                    ReportedUserId = author,
                    PostId = post,
                    Reason = "reason",
                    Status = "pending",
                    CreatedAtUtc = DateTime.UtcNow
                });
            return await db.SaveChangesAsync();
        });
        var verdict = new ReportAssessed(request.ReportId, author, "valid", "R1", "test", "fake", "1");
        ReportsAssessed[] messages = [new([verdict]), new([verdict with { Verdict = "rejected" }]),
            new([verdict with { ReportId = clean }])];
        if (reverse) Array.Reverse(messages);
        var rejected = await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToReportsAsync(messages));
        Assert.Equal(2, rejected.PoisonItems.Count());
        Assert.Equal(1, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.True(await forum.WithReportsDbAsync(db => db.Reports.AnyAsync(r => r.Id == request.ReportId && r.Status == "pending")));
        foreach (var conflict in new[] { verdict with { ReportedUserId = Guid.NewGuid() }, verdict with { ReportId = clean, Verdict = "rejected" } })
            await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToReportsAsync(new[] { new ReportsAssessed([conflict]) }));
    }

    [Fact]
    public async Task Rejected_reports_use_up_pair_but_only_five_valid_reporters_block()
    {
        var assessor = new CountingAssessor();
        await using var forum = new ForumSystem(true, assessor);
        var rules = await forum.Moderation.GetFromJsonAsync<JsonElement>("/rules");
        Assert.Equal(ForumRules.Version, rules.GetProperty("version").GetString());
        Assert.Equal(3, rules.GetProperty("rules").GetArrayLength());
        var author = await forum.CreateUserAsync();
        var bad = await forum.CreatePostAsync(author, Flood);
        var good = await forum.CreatePostAsync(author, "Thanks for the useful discussion.");
        var rejectedReporters = await forum.CreateUsersAsync(3);
        foreach (var reporter in rejectedReporters)
            Assert.Equal(HttpStatusCode.Created, (await forum.ReportAsync(reporter, good)).StatusCode);
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).Reports.Count(r => r.Status == "rejected") == 3);
        foreach (var reporter in rejectedReporters)
            Assert.Equal(HttpStatusCode.Conflict, (await forum.ReportAsync(reporter, bad)).StatusCode);
        Assert.Equal(0, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        var reporters = await forum.CreateUsersAsync(6);
        var requests = reporters.Take(4).SelectMany(r => new[] {
            Task.Run(() => forum.ReportAsync(r, bad)), Task.Run(() => forum.ReportAsync(r, bad)) });
        var responses = await Task.WhenAll(requests);
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).DistinctReporters == 4);
        Assert.False((await forum.GetUserAsync(author)).IsBlocked);
        Assert.Empty(forum.Published<UserReportThresholdReached>());
        await forum.ReportAsync(reporters[4], bad);
        await forum.WaitUntilBlockedEverywhereAsync(author);
        Assert.Equal(HttpStatusCode.Forbidden, (await forum.TryCreatePostAsync(author)).StatusCode);
        var otherPost = await forum.CreatePostAsync(reporters[5]);
        Assert.Equal(HttpStatusCode.Forbidden, (await forum.ReportAsync(author, otherPost)).StatusCode);
        await forum.ReportAsync(reporters[5], bad);
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).DistinctReporters == 6);
        var summary = await forum.GetReportSummaryAsync(author);
        var requested = forum.Published<AssessmentsRequested>().SelectMany(batch => batch.Requests).ToArray();
        Assert.Equal(summary.Reports.Select(r => r.Id).Order(), requested.Select(r => r.ReportId).Order());
        Assert.All(summary.Reports.Where(r => r.Status == "valid"), r =>
        {
            Assert.Equal("R1", r.RuleId);
            Assert.False(string.IsNullOrEmpty(r.Explanation));
            Assert.Equal(ForumRules.Version, r.RulesVersion);
            Assert.Equal("offline-structural-v1", r.Assessor);
        });
        Assert.Single(forum.Published<UserReportThresholdReached>());
        Assert.Single(forum.Published<UserBlocked>());
        Assert.Equal(2, assessor.Calls); // two posts, nine reports
    }

    [Theory]
    [InlineData("valid", "R1", 1)]
    [InlineData("rejected", null, 0)]
    public async Task Overlapping_verdict_redelivery_transitions_only_once(string verdict, string? rule, int count)
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var reportId = Guid.NewGuid();
        await forum.WithReportsDbAsync(async db =>
        {
            db.Reports.Add(new Reports.Core.Report
            {
                Id = reportId,
                ReporterId = Guid.NewGuid(),
                ReportedUserId = author,
                PostId = Guid.NewGuid(),
                Reason = "reason",
                Status = "pending",
                CreatedAtUtc = DateTime.UtcNow
            });
            return await db.SaveChangesAsync();
        });
        var assessment = new ReportsAssessed([new(reportId, author, verdict, rule, "test", "fake", "1")]);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => forum.DeliverAsync(assessment))));
        Assert.Equal(count, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Equal(verdict, (await forum.GetReportSummaryAsync(author)).Reports.Single().Status);
    }

    [Fact]
    public async Task Reports_of_one_message_are_stored_together_with_their_own_post_and_trace()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        Guid[] posts = [await forum.CreatePostAsync(author, Flood), await forum.CreatePostAsync(author, "A calm answer.")];
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(async db => await db.Posts.CountAsync() == 2));
        var reports = Enumerable.Range(0, 6).Select(i =>
            new AssessmentRequest(Guid.NewGuid(), author, posts[i % 2])
            {
                TraceParent = $"00-{Guid.NewGuid():N}-00000000000000{i + 10}-01",
            }).ToArray();

        await forum.DeliverAsync(new AssessmentsRequested(reports));
        await forum.DeliverAsync(new AssessmentsRequested(reports));

        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(async db => await db.Reports.CountAsync() == 6));
        var stored = await forum.WithModerationDbAsync(db => db.Reports.AsNoTracking().ToDictionaryAsync(r => r.ReportId));
        Assert.All(reports, r => Assert.Equal((r.PostId, r.TraceParent), (stored[r.ReportId].PostId, stored[r.ReportId].TraceParent)));
    }

    [Fact]
    public async Task Overlapping_reports_and_redeliveries_reuse_one_computation_and_repeat_the_same_verdict()
    {
        var assessor = new CountingAssessor();
        await using var forum = new ForumSystem(true, assessor);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var events = Enumerable.Range(0, 5).Select(_ => new AssessmentRequest(Guid.NewGuid(), author, post)).ToArray();
        await Task.WhenAll(events.Concat(events).Select(e => Task.Run(() => forum.DeliverAsync(new AssessmentsRequested([e])))));
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Assessments.AnyAsync()));
        Assert.Equal(1, assessor.Calls);
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Assessments.CountAsync()));
        // In-flight duplicates share work. After completion every replay must repair a lost answer.
        await forum.WaitUntilQuietAsync();
        var initial = forum.Published<ReportAssessed>().Count();
        Assert.InRange(initial, 5, 10);
        foreach (var e in events)
            await forum.DeliverAsync(new AssessmentsRequested([e]));
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<ReportAssessed>().Count() >= initial + 5));
        var answers = forum.Published<ReportAssessed>().ToList();
        Assert.Equal(initial + 5, answers.Count);
        Assert.Equal(1, assessor.Calls);
        Assert.Equal(5, answers.Distinct().Count());
        Assert.Equal(5, await forum.WithModerationDbAsync(db => db.Reports.CountAsync()));
    }

    [Fact]
    public async Task Assessor_failure_leaves_report_pending_uncounted_and_without_verdict()
    {
        await using var forum = new ForumSystem(true, new BrokenAssessor());
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, Flood);
        var reporter = await forum.CreateUserAsync();
        await forum.ReportAsync(reporter, post);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var report = await forum.WithReportsDbAsync(db => db.Reports.SingleAsync());
        var e = new AssessmentRequest(report.Id, author, post);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db =>
            db.Jobs.AnyAsync(j => j.Attempts > 0 && j.LeaseToken == null)));
        for (var i = 0; i < 3; i++)
            await forum.DeliverAsync(new AssessmentsRequested([e]));
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Jobs.CountAsync()));
        Assert.Equal("pending", (await forum.GetReportSummaryAsync(author)).Reports.Single().Status);
        Assert.Equal(0, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Empty(forum.Published<ReportAssessed>());
        Assert.Equal(0, await forum.WithModerationDbAsync(db => db.Assessments.CountAsync()));
    }

    [Fact]
    public async Task Missing_projection_waits_while_mismatch_and_unknown_verdict_are_rejected()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var early = new AssessmentRequest(Guid.NewGuid(), author, Guid.NewGuid());
        var missing = await Assert.ThrowsAsync<ProjectionNotReadyException>(() =>
            forum.DeliverToModerationAsync(new AssessReportLater(early)));
        Assert.Equal("moderation.posts", missing.Projection);
        var mismatch = new AssessmentRequest(Guid.NewGuid(), Guid.NewGuid(), post);
        await Assert.ThrowsAsync<MessageRejectedException>(() => forum.DeliverToModerationAsync(new AssessReportLater(mismatch)));
        var message = new AssessmentsRequested([mismatch]);
        Assert.Same(message, Assert.Single((await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverAsync(message))).PoisonItems));
        var verdict = new ReportsAssessed([new(Guid.NewGuid(), author, "unknown", null, "why", "fake", "1")]);
        Assert.Same(verdict, Assert.Single((await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverAsync(verdict))).PoisonItems));
        Assert.Empty(forum.Published<ReportAssessed>());
    }

    // Posts and Reports publish independently, so Moderation can see a report before its post.
    [Fact]
    public async Task Report_that_arrives_before_its_post_is_assessed_once_the_post_arrives()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = Guid.NewGuid();
        var report = new AssessmentRequest(Guid.NewGuid(), author, post);

        await forum.DeliverAsync(new AssessmentsRequested([report]));
        Assert.Equal(0, await forum.WithModerationDbAsync(db => db.Reports.CountAsync()));

        // No redelivery: the report waits in the durable inbox and retries by itself.
        await forum.DeliverAsync(new PostCreated(post, author, Flood));

        await ForumSystem.EventuallyAsync(() => Task.FromResult(
            forum.Published<ReportAssessed>().Any(a => a.ReportId == report.ReportId && a.Verdict == "valid")));
    }

    [Fact]
    public async Task One_batch_commits_good_reports_and_separates_early_and_rejected_ones()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var latePost = Guid.NewGuid();
        AssessmentRequest For(Guid postId, Guid reported) => new(Guid.NewGuid(), reported, postId);
        var good = For(post, author);
        var early = For(latePost, author);
        var mismatch = For(post, Guid.NewGuid());

        var poisoned = new AssessmentsRequested([mismatch]);
        AssessmentsRequested[] messages = [new([good, early]), poisoned, new([good])];
        var partial = await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToModerationAsync(messages));

        Assert.Same(poisoned, Assert.Single(partial.PoisonItems));
        Assert.Equal(NonPoisonItems.AckAll, partial.Disposition);
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<ReportAssessed>().Any(a => a.ReportId == good.ReportId)));
        await forum.DeliverAsync(new PostCreated(latePost, author, Flood));
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<ReportAssessed>().Any(a => a.ReportId == early.ReportId)));
        Assert.DoesNotContain(forum.Published<ReportAssessed>(), a => a.ReportId == mismatch.ReportId);
    }

    [Fact]
    public async Task Many_waiting_reports_are_answered_in_shared_messages_and_an_unknown_verdict_spares_the_others()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = Guid.NewGuid();
        await forum.DeliverAsync(new PostCreated(post, author, Flood));
        var reports = Enumerable.Range(0, 250)
            .Select(_ => new AssessmentRequest(Guid.NewGuid(), author, post)).ToArray();
        await forum.DeliverToModerationAsync(reports.Chunk(AssessmentsRequested.MaxRequests).Select(batch => new AssessmentsRequested(batch)).ToArray());
        await ForumSystem.EventuallyAsync(() => Task.FromResult(forum.Published<ReportAssessed>().Count() == 250));
        Assert.Equal([50, 100, 100], forum.Published<ReportsAssessed>().Select(m => m.Verdicts.Length).Order());
        Assert.Equal(reports.Select(r => r.ReportId).Order(), forum.Published<ReportAssessed>().Select(v => v.ReportId).Order());

        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await forum.WithReportsDbAsync(async db =>
        {
            foreach (var id in ids)
                db.Reports.Add(new Reports.Core.Report
                {
                    Id = id,
                    ReporterId = Guid.NewGuid(),
                    ReportedUserId = author,
                    PostId = post,
                    Reason = "reason",
                    Status = "pending",
                    CreatedAtUtc = DateTime.UtcNow
                });
            return await db.SaveChangesAsync();
        });
        ReportAssessed Verdict(Guid id, string verdict) => new(id, author, verdict, "R1", "test", "fake", "1");
        var mixed = new ReportsAssessed([Verdict(ids[0], "valid"), Verdict(Guid.NewGuid(), "unknown")]);
        var clean = new ReportsAssessed([Verdict(ids[1], "valid"), Verdict(ids[0], "valid")]);
        var partial = await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToReportsAsync(new[] { mixed, clean }));
        Assert.Same(mixed, Assert.Single(partial.PoisonItems));
        Assert.Equal(2, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
    }

    [Fact]
    public async Task Submissions_sharing_a_message_are_assessed_even_if_one_of_them_is_rejected()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = Guid.NewGuid();
        await forum.DeliverAsync(new PostCreated(post, author, Flood));
        AssessmentRequest Submission(Guid reported) => new(Guid.NewGuid(), reported, post);
        var good = new[] { Submission(author), Submission(author), Submission(author) };
        var mixed = new AssessmentsRequested([good[0], Submission(Guid.NewGuid()), good[1]]);
        var clean = new AssessmentsRequested([good[2], good[0]]);

        var partial = await Assert.ThrowsAsync<ApplyItemException>(() => forum.DeliverToModerationAsync(new[] { mixed, clean }));

        Assert.Same(mixed, Assert.Single(partial.PoisonItems));
        // A direct call repeats the handler after the rejection, so verdicts repeat too. A queued batch does not:
        // see One_rejected_message_leaves_its_batch_for_dead_letter_storage_without_repeating_the_others.
        Guid[] Answered() => [.. forum.Published<ReportAssessed>().Select(v => v.ReportId).Distinct().Order()];
        await ForumSystem.EventuallyAsync(() => Task.FromResult(Answered().Length == 3));
        Assert.Equal(good.Select(r => r.ReportId).Order(), Answered());
    }

    [Fact]
    public async Task Overlapping_verdict_batches_count_each_report_once_and_announce_each_threshold_once()
    {
        await using var forum = new ForumSystem(true);
        var authors = await forum.CreateUsersAsync(3);
        var verdicts = new List<ReportAssessed>();
        await forum.WithReportsDbAsync(async db =>
        {
            foreach (var author in authors)
                for (var i = 0; i < 12; i++)
                {
                    var id = Guid.NewGuid();
                    db.Reports.Add(new Reports.Core.Report
                    {
                        Id = id,
                        ReporterId = Guid.NewGuid(),
                        ReportedUserId = author,
                        PostId = Guid.NewGuid(),
                        Reason = "reason",
                        Status = "pending",
                        CreatedAtUtc = DateTime.UtcNow
                    });
                    verdicts.Add(new(id, author, "valid", "R1", "test", "fake", "1"));
                }
            return await db.SaveChangesAsync();
        });

        // Every verdict arrives in several batches, in a different order each time.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(async () =>
        {
            foreach (var batch in verdicts.OrderBy(v => HashCode.Combine(v.ReportId, seed)).Chunk(7))
                await forum.DeliverToReportsAsync(new[] { new ReportsAssessed(batch) });
        })));

        await forum.WaitUntilQuietAsync();
        foreach (var author in authors)
            Assert.Equal(12, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Equal(3, forum.Published<UserReportThresholdReached>().Count());
        Assert.Equal(3, forum.Published<UserReportThresholdReached>().DistinctBy(t => t.UserId).Count());
    }

    [Fact]
    public async Task Moderation_off_does_not_assess_and_hides_moderation_fields()
    {
        var assessor = new CountingAssessor();
        await using var forum = new ForumSystem(false, assessor);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author);
        await forum.ReportAsync(await forum.CreateUserAsync(), post);
        await forum.WaitUntilQuietAsync();
        Assert.Equal(1, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Equal(0, assessor.Calls);
        Assert.Empty(forum.Published<AssessmentsRequested>());
        var id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var report = new Reports.Core.Report
        {
            Id = id,
            ReporterId = id,
            ReportedUserId = id,
            PostId = id,
            RuleId = "R1",
            Explanation = "Stored moderation details",
            Assessor = "fake",
            RulesVersion = "1",
            Reason = "reason",
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        Assert.Equal("{\"id\":\"00000000-0000-0000-0000-000000000001\",\"reporterId\":\"00000000-0000-0000-0000-000000000001\",\"reportedUserId\":\"00000000-0000-0000-0000-000000000001\",\"postId\":\"00000000-0000-0000-0000-000000000001\",\"reason\":\"reason\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}",
            JsonSerializer.Serialize(Reports.Api.ReportResponse.From(report), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await forum.WithReportsDbAsync(async db => { db.Reports.Add(report); return await db.SaveChangesAsync(); });
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/users/{id}/reports");
        request.Headers.Add("X-Role", "Support");
        using var response = await forum.Reports.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"userId\":\"00000000-0000-0000-0000-000000000001\",\"distinctReporters\":0,\"blockThreshold\":5,\"thresholdReached\":false,\"reports\":[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"reporterId\":\"00000000-0000-0000-0000-000000000001\",\"reportedUserId\":\"00000000-0000-0000-0000-000000000001\",\"postId\":\"00000000-0000-0000-0000-000000000001\",\"reason\":\"reason\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}]}",
            await response.Content.ReadAsStringAsync());
    }

    private sealed class CountingAssessor : IPostAssessor
    {
        public int Calls;
        public Task<Assessment> AssessAsync(string content, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return new OfflineAssessor().AssessAsync(content, ct);
        }
    }
    private sealed class BrokenAssessor : IPostAssessor
    {
        public Task<Assessment> AssessAsync(string content, CancellationToken ct) => throw new InvalidOperationException("Injected failure");
    }
}
