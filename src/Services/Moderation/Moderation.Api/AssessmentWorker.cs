using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Moderation.Api;

public sealed class WorkerOptions
{
    /// <summary>Posts one instance assesses at the same time; it bounds concurrent provider calls.</summary>
    [Range(1, 64)]
    public int Concurrency { get; set; } = 2;
}

/// <summary>One loop claims as many due jobs as there are free slots; each job then runs on its own.</summary>
internal sealed class AssessmentWorker(
    IServiceScopeFactory scopes, AssessmentConfiguration configuration, IOptions<ModelOptions> options,
    IOptions<WorkerOptions> worker, IHostApplicationLifetime lifetime, ILogger<AssessmentWorker> logger) : BackgroundService
{
    private static readonly Counter<long> Failures = ForumTelemetry.Meter.CreateCounter<long>("moderation.failures");
    private static readonly Counter<long> Retries = ForumTelemetry.Meter.CreateCounter<long>("moderation.retries");
    private static readonly Histogram<double> Duration = ForumTelemetry.Meter.CreateHistogram<double>("moderation.duration", "s");
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(125);
    private readonly TimeSpan _lease = TimeSpan.FromSeconds(Math.Max(60, options.Value.TimeoutSeconds + 30));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var intake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        using var drain = new CancellationTokenSource();
        using var shutdown = intake.Token.Register(() => drain.CancelAfter(TimeSpan.FromSeconds(10)));
        var concurrency = worker.Value.Concurrency;
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        try
        {
            while (true)
            {
                await slots.WaitAsync(intake.Token);
                var free = 1;
                while (slots.Wait(0)) free++;

                // Every claimed job starts at once, so no lease runs out in a local queue.
                List<AssessmentJob> jobs = [];
                try
                {
                    jobs = await ClaimAsync(free, intake.Token);
                }
                finally
                {
                    if (jobs.Count < free) slots.Release(free - jobs.Count);
                }
                foreach (var job in jobs)
                    _ = RunAsync(job, slots, drain.Token);
                if (jobs.Count == 0) await Task.Delay(IdlePoll, intake.Token);
            }
        }
        catch (OperationCanceledException) when (intake.IsCancellationRequested)
        {
        }

        // Jobs in progress keep their slots until they finish or the drain deadline cancels them.
        while (slots.CurrentCount < concurrency) await Task.Delay(20, CancellationToken.None);
    }

    private async Task<List<AssessmentJob>> ClaimAsync(int limit, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ModerationDbContext>()
                .ClaimAsync(configuration.Id, _lease, limit, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Assessment claim failed ({Kind})", ex.GetType().Name);
            return [];
        }
    }

    private async Task RunAsync(AssessmentJob job, SemaphoreSlim slots, CancellationToken drain)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessAsync(scope.ServiceProvider.GetRequiredService<IDbContextOutbox<ModerationDbContext>>(), job,
                scope.ServiceProvider.GetRequiredService<IPostAssessor>(), drain);
        }
        catch (Exception ex)
        {
            // Storage failures leave the lease reclaimable. Never log provider text.
            logger.LogWarning("Assessment worker failed ({Kind})", ex.GetType().Name);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task ProcessAsync(IDbContextOutbox<ModerationDbContext> outbox, AssessmentJob job, IPostAssessor assessor, CancellationToken ct)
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
