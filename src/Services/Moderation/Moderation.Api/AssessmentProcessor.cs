using System.Diagnostics;
using System.Diagnostics.Metrics;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Moderation.Api;

/// <summary>Processes one claimed job in its own scope. Only completion holds database locks.</summary>
internal sealed class AssessmentProcessor(
    IDbContextOutbox<ModerationDbContext> outbox, IPostAssessor assessor, ILogger<AssessmentProcessor> logger)
{
    private static readonly Counter<long> Failures = ForumTelemetry.Meter.CreateCounter<long>("moderation.failures");
    private static readonly Counter<long> Retries = ForumTelemetry.Meter.CreateCounter<long>("moderation.retries");
    private static readonly Histogram<double> Duration = ForumTelemetry.Meter.CreateHistogram<double>("moderation.duration", "s");

    public async Task ProcessAsync(AssessmentJob job, CancellationToken ct)
    {
        var db = outbox.DbContext;
        if (job.Attempts > 1) Retries.Add(1);
        var content = await db.Posts.Where(p => p.PostId == job.PostId).Select(p => p.Content).SingleAsync(ct);
        var parent = await db.Reports.Where(r => r.PostId == job.PostId && r.ConfigurationId == job.ConfigurationId)
            .OrderBy(r => r.ReportId).Select(r => r.TraceParent).FirstAsync(ct);
        using var activity = ForumTelemetry.Source.StartActivity("moderation.assess", ActivityKind.Internal,
            ForumTelemetry.Parent(parent));

        // No open database transaction or row lock during provider I/O.
        var mode = assessor is OfflineAssessor ? "offline" : "provider";
        var outcome = "cancelled";
        activity?.SetTag("assessment.mode", mode);
        activity?.SetTag("assessment.attempt", job.Attempts);
        var elapsed = Stopwatch.StartNew();
        Assessment answer;
        try
        {
            answer = await assessor.AssessAsync(content!, ct);
            outcome = "success";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            elapsed.Stop();
            outcome = "failure";
            Failures.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", ex.GetType().Name);
            var delay = TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(job.Attempts, 6)));
            var scheduled = await db.ScheduleRetryAsync(job, delay, ct) != 0;
            if (!scheduled) activity?.SetTag("moderation.lease_lost", true);
            logger.LogWarning("Assessment attempt {Attempt} failed ({Kind}), retry scheduled {Scheduled}, backoff {DelaySeconds}s",
                job.Attempts, ex.GetType().Name, scheduled, delay.TotalSeconds);
            return;
        }
        finally
        {
            var seconds = elapsed.Elapsed.TotalSeconds;
            activity?.SetTag("assessment.outcome", outcome);
            Duration.Record(seconds, new("mode", mode), new("outcome", outcome));
            logger.LogInformation("Assessment {Mode} attempt {Attempt} finished with {Outcome} in {DurationSeconds}s",
                mode, job.Attempts, outcome, seconds);
        }

        await CompleteAsync(job, answer, activity, ct);
    }

    private async Task CompleteAsync(AssessmentJob job, Assessment answer, Activity? activity, CancellationToken ct)
    {
        var db = outbox.DbContext;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var post = await db.LockPostAsync(job.PostId, ct);
        var owned = await db.DeleteOwnedJobAsync(job, ct);
        if (owned == 0)
        {
            activity?.SetTag("moderation.lease_lost", true);
            logger.LogWarning("Discarded assessment attempt {Attempt} after lease loss", job.Attempts);
            return;
        }

        var verdict = new CachedAssessment
        {
            PostId = job.PostId,
            ConfigurationId = job.ConfigurationId,
            RulesVersion = ForumRules.Version,
            Verdict = answer.Verdict,
            RuleId = answer.RuleId,
            Explanation = answer.Explanation,
            Assessor = answer.Assessor,
        };
        db.Assessments.Add(verdict);
        var waiting = await db.Reports.AsNoTracking()
            .Where(r => r.PostId == job.PostId && r.ConfigurationId == job.ConfigurationId)
            .ToListAsync(ct);
        // Each report keeps a span in its own trace, although the verdicts leave in shared messages.
        foreach (var report in waiting)
            ForumTelemetry.Source.StartActivity("moderation.reply", ActivityKind.Producer,
                ForumTelemetry.Parent(report.TraceParent))?.Dispose();
        foreach (var reply in ReportsAssessed.From(waiting.Select(r => verdict.ForReport(r.ReportId, post.AuthorId))))
            await outbox.PublishAsync(reply);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
