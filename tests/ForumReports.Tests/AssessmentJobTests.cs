using System.Collections.Concurrent;
using System.Diagnostics;
using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moderation.Api;

namespace ForumReports.Tests;

public class AssessmentJobTests
{
    [Fact]
    public async Task Slow_inference_releases_the_post_lock_and_does_not_delay_other_posts()
    {
        var gate = new SlowFirstCall();
        await using var forum = new ForumSystem(true, gate);
        var users = await forum.CreateUsersAsync(4);
        var post = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
        await forum.ReportAsync(users[1], post);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await forum.ReportAsync(users[2], post);
        var other = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
        await forum.ReportAsync(users[3], other);

        // A second registration for this exact post takes the same row lock as completion.
        await ForumSystem.EventuallyAsync(() => forum.WithModerationDbAsync(async db =>
            await db.Reports.CountAsync(r => r.PostId == post) == 2));
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == 1);
        Assert.Equal(2, gate.Calls);
        gate.Release.TrySetResult();
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == 3);
        Assert.Equal(2, gate.Calls);
        Assert.Equal(0, await forum.WithModerationDbAsync(db => db.Jobs.CountAsync()));
    }

    [Fact]
    public async Task Expired_worker_cannot_overwrite_a_reclaimed_job_or_send_a_second_answer()
    {
        var discarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Flagwise" or "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("moderation.lease_lost") is true) discarded.TrySetResult();
            },
        };
        ActivitySource.AddActivityListener(listener);
        var gate = new SlowFirstCall();
        await using var forum = new ForumSystem(true, gate);
        var author = await forum.CreateUserAsync();
        var post = await forum.CreatePostAsync(author, ModerationTests.Flood);
        await forum.ReportAsync(await forum.CreateUserAsync(), post);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var expired = DateTime.UtcNow.AddMinutes(-1);
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Jobs.Where(j => j.PostId == post)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.AvailableAtUtc, expired))));
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(author)).DistinctReporters == 1);
        gate.Release.TrySetResult();
        await discarded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, gate.Calls);
        Assert.Single(forum.Published<ReportAssessed>());
        Assert.Equal("valid", await forum.WithModerationDbAsync(db => db.Assessments.Select(a => a.Verdict).SingleAsync()));
    }

    [Fact]
    public async Task Shutdown_drains_an_assessment_already_in_progress()
    {
        var gate = new SlowFirstCall();
        await using var forum = new ForumSystem(true, gate);
        var users = await forum.CreateUsersAsync(2);
        var post = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
        await forum.ReportAsync(users[1], post);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = forum.ModerationStopping.Register(() => stopping.TrySetResult());
        var restart = forum.RestartModerationAsync(new OfflineAssessor());
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gate.Release.TrySetResult();
        await restart.WaitAsync(TimeSpan.FromSeconds(20));
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == 1);
        Assert.Single(forum.Published<ReportAssessed>());
        Assert.False(await forum.WithModerationDbAsync(db => db.Jobs.AnyAsync()));
    }

    [Fact]
    public async Task Restart_recovers_an_interrupted_job_without_a_second_report_delivery()
    {
        var gate = new SlowFirstCall();
        await using var forum = new ForumSystem(true, gate);
        var users = await forum.CreateUsersAsync(2);
        var post = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
        await forum.ReportAsync(users[1], post);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await forum.WaitUntilQuietAsync();
        await forum.RestartModerationAsync(new OfflineAssessor());

        // Simulate time passing while the worker was down.
        var expired = DateTime.UtcNow.AddMinutes(-1);
        Assert.Equal(1, await forum.WithModerationDbAsync(db => db.Jobs.Where(j => j.LeaseToken != null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.AvailableAtUtc, expired))));
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == 1);
        Assert.Single(forum.Published<ReportAssessed>());
        Assert.Single(forum.Published<ReportSubmitted>());
    }

    [Fact]
    public async Task Failed_provider_attempt_is_retried_without_republishing_or_double_counting()
    {
        var outcomes = new ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "moderation.duration") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is string value) outcomes.Enqueue(value);
        });
        listener.Start();
        var assessor = new FailOnce();
        await using var forum = new ForumSystem(true, assessor);
        var users = await forum.CreateUsersAsync(2);
        var post = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
        await forum.ReportAsync(users[1], post);
        await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == 1);
        Assert.Contains("failure", outcomes);
        Assert.Contains("success", outcomes);
        Assert.Equal(2, assessor.Calls);
        Assert.Single(forum.Published<ReportSubmitted>());
        Assert.Single(forum.Published<ReportAssessed>());
        Assert.Equal(0, await forum.WithModerationDbAsync(db => db.Jobs.CountAsync()));
    }

    private sealed class FailOnce : IPostAssessor
    {
        public int Calls;

        public Task<Assessment> AssessAsync(string content, CancellationToken ct) =>
            Interlocked.Increment(ref Calls) == 1
                ? throw new InvalidOperationException("Temporary model error")
                : new OfflineAssessor().AssessAsync(content, ct);
    }

    [Fact]
    public void Configuration_tracks_model_and_endpoint_but_excludes_credentials_and_timeout()
    {
        static string Id(string model, string url, string key, int timeout) =>
            new AssessmentConfiguration(Options.Create(new ModelOptions
                { Model = model, BaseUrl = url, ApiKey = key, TimeoutSeconds = timeout })).Id;
        var first = Id("v1", "https://example.org", "key", 10);
        Assert.Equal(first, Id("v1", "https://example.org/", "rotated", 30));
        Assert.NotEqual(first, Id("v2", "https://example.org", "key", 10));
        Assert.NotEqual(first, Id("v1", "https://example.net", "key", 10));
    }

    [Fact]
    public async Task Fifth_report_trace_reaches_the_block_without_content_in_tags()
    {
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Flagwise" or "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(listener);
        await using var forum = new ForumSystem(true);
        var users = await forum.CreateUsersAsync(6);
        ActivityTraceId fifth = default;
        for (int i = 1; i < 6; i++)
        {
            var post = await forum.CreatePostAsync(users[0], ModerationTests.Flood);
            using var request = new Activity("test.submit").Start();
            fifth = request.TraceId;
            await forum.ReportAsync(users[i], post, "private reason");
            await ForumSystem.EventuallyAsync(async () => (await forum.GetReportSummaryAsync(users[0])).DistinctReporters == i);
        }
        await forum.WaitUntilBlockedEverywhereAsync(users[0]);
        var trace = spans.Where(s => s.TraceId == fifth).ToArray();
        Assert.Contains(trace, s => s.OperationName == "account.block");
        Assert.Contains(trace, s => s.OperationName == "report.submit");
        Assert.Contains(trace, s => s.OperationName == "moderation.assess");
        Assert.Contains(trace, s => s.OperationName == "assessment.apply");
        Assert.DoesNotContain(trace.SelectMany(s => s.Tags), tag =>
            tag.Value?.Contains("private reason") == true || tag.Value?.Contains(ModerationTests.Flood) == true);
    }

    private sealed class SlowFirstCall : IPostAssessor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async Task<Assessment> AssessAsync(string content, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return await new OfflineAssessor().AssessAsync(content, ct);
        }
    }
}
