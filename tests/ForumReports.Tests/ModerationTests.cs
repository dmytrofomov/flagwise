using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;

namespace ForumReports.Tests;

public class ModerationTests
{
    public const string Flood = "https://example.org https://example.org https://example.org";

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
            db.Reports.Add(new Reports.Core.Report { Id = reportId, ReporterId = Guid.NewGuid(), ReportedUserId = author,
                PostId = Guid.NewGuid(), Reason = "reason", Status = "pending", CreatedAtUtc = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        var assessment = new ReportAssessed(reportId, author, verdict, rule, "test", "fake", "1");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => forum.DeliverAsync(assessment))));
        Assert.Equal(count, (await forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Equal(verdict, (await forum.GetReportSummaryAsync(author)).Reports.Single().Status);
    }

    [Fact]
    public async Task Overlapping_reports_and_redeliveries_reuse_one_computation_and_repeat_the_same_verdict()
    {
        var assessor = new CountingAssessor();
        await using var forum = new ForumSystem(true, assessor);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, Flood);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Posts.AnyAsync(p => p.PostId == post)));
        var events = Enumerable.Range(0, 5).Select(_ => new ReportSubmitted(Guid.NewGuid(), Guid.NewGuid(), author, post, "reason", true)).ToArray();
        await Task.WhenAll(events.Concat(events).Select(e => Task.Run(() => forum.DeliverAsync(e))));
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db => db.Assessments.AnyAsync()));
        Assert.Equal(1, assessor.Calls);
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Assessments.CountAsync()));
        // In-flight duplicates share work. After completion every replay must repair a lost answer.
        await forum.WaitUntilQuietAsync();
        var initial = forum.Published<ReportAssessed>().Count();
        Assert.InRange(initial, 5, 10);
        foreach (var e in events)
            await forum.DeliverAsync(e);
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
        var e = new ReportSubmitted(report.Id, reporter, author, post, "reason", true);
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(db =>
            db.Jobs.AnyAsync(j => j.Attempts > 0 && j.LeaseToken == null)));
        for (var i = 0; i < 3; i++)
            await forum.DeliverAsync(e);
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
        var missing = await Assert.ThrowsAsync<ProjectionNotReadyException>(() =>
            forum.DeliverAsync(new ReportSubmitted(Guid.NewGuid(), Guid.NewGuid(), author, Guid.NewGuid(), "reason", true)));
        Assert.Equal("moderation.posts", missing.Projection);
        await Assert.ThrowsAsync<MessageRejectedException>(() =>
            forum.DeliverAsync(new ReportSubmitted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), post, "reason", true)));
        var verdict = new ReportAssessed(Guid.NewGuid(), author, "unknown", null, "why", "fake", "1");
        await Assert.ThrowsAsync<MessageRejectedException>(() => forum.DeliverAsync(verdict));
        Assert.Empty(forum.Published<ReportAssessed>());
    }

    // Posts and Reports publish independently, so Moderation can see a report before its post.
    [Fact]
    public async Task Report_that_arrives_before_its_post_is_assessed_on_redelivery()
    {
        await using var forum = new ForumSystem(true);
        var author = await forum.CreateUserAsync();
        var post = Guid.NewGuid();
        var report = new ReportSubmitted(Guid.NewGuid(), Guid.NewGuid(), author, post, "reason", true);

        await Assert.ThrowsAsync<ProjectionNotReadyException>(() => forum.DeliverAsync(report));
        Assert.Equal(0, await forum.WithModerationDbAsync(db => db.Reports.CountAsync()));

        await forum.DeliverAsync(new PostCreated(post, author, Flood));
        await forum.DeliverAsync(report);

        await ForumSystem.EventuallyAsync(() => Task.FromResult(
            forum.Published<ReportAssessed>().Any(a => a.ReportId == report.ReportId && a.Verdict == "valid")));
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
        var id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var report = new Reports.Core.Report { Id = id, ReporterId = id, ReportedUserId = id, PostId = id,
            RuleId = "R1", Explanation = "Stored moderation details", Assessor = "fake", RulesVersion = "1",
            Reason = "reason", CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Assert.Equal("{\"id\":\"00000000-0000-0000-0000-000000000001\",\"reporterId\":\"00000000-0000-0000-0000-000000000001\",\"reportedUserId\":\"00000000-0000-0000-0000-000000000001\",\"postId\":\"00000000-0000-0000-0000-000000000001\",\"reason\":\"reason\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}",
            JsonSerializer.Serialize(Reports.Api.ReportResponse.From(report), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal($"{{\"ReportId\":\"{id}\",\"ReporterId\":\"{id}\",\"ReportedUserId\":\"{id}\",\"PostId\":\"{id}\",\"Reason\":\"reason\"}}",
            System.Text.Json.JsonSerializer.Serialize(new ReportSubmitted(id, id, id, id, "reason")));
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
