using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Re-announce stale pending reports and unanswered thresholds.</summary>
public sealed class ReportReconciler(IDbContextOutbox<ReportsDbContext> outbox, IOptions<ReportingOptions> options,
    ILogger<ReportReconciler> logger)
{
    private readonly ReportsDbContext db = outbox.DbContext;
    private static readonly System.Diagnostics.Metrics.Histogram<double> PendingAge =
        ForumTelemetry.Meter.CreateHistogram<double>("reports.pending.age", "s");
    private static readonly System.Diagnostics.Metrics.Counter<long> Redrives =
        ForumTelemetry.Meter.CreateCounter<long>("reports.redrives");
    private const int BatchSize = 50;
    private readonly ReportingOptions _options = options.Value;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (PendingAge.Enabled)
        {
            var age = await db.Reports.Where(r => r.Status == ReportStatus.Pending)
                .MaxAsync(r => (TimeSpan?)(DateTime.UtcNow - r.CreatedAtUtc), ct);
            PendingAge.Record(age?.TotalSeconds ?? 0);
            if (age?.TotalSeconds >= _options.RedriveAfterSeconds)
                logger.LogWarning("Oldest pending report is {AgeSeconds} seconds old", age.Value.TotalSeconds);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var requests = new List<AssessmentRequest>();
        var pending = db.Reports.Where(r => r.Status == ReportStatus.Pending &&
            (r.LastSubmittedAtUtc ?? r.CreatedAtUtc) < DateTime.UtcNow.AddSeconds(-_options.RedriveAfterSeconds));
        var reports = await pending.OrderBy(r => r.LastSubmittedAtUtc ?? r.CreatedAtUtc).ThenBy(r => r.Id)
            .Take(BatchSize)
            .Select(r => new { r.Id, r.LastSubmittedAtUtc, r.ReportedUserId, r.PostId })
            .ToListAsync(ct);

        // Recheck eligibility and the observed timestamp after any concurrent row lock.
        foreach (var report in reports)
        {
            var claimed = await pending
                .Where(r => r.Id == report.Id && r.LastSubmittedAtUtc == report.LastSubmittedAtUtc)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.LastSubmittedAtUtc, _ => ReportsDbContext.ClockUtc()), ct);
            if (claimed != 0) requests.Add(new(report.Id, report.ReportedUserId, report.PostId));
        }
        foreach (var batch in requests.Chunk(AssessmentsRequested.MaxRequests))
            await outbox.PublishAsync(new AssessmentsRequested(batch));

        var thresholds = 0;
        var unanswered = db.ReportedUserCounters.Where(c => c.DistinctReporters >= _options.BlockThreshold
            && (c.ThresholdAnnouncedAtUtc == null ||
                c.ThresholdAnnouncedAtUtc < DateTime.UtcNow.AddSeconds(-_options.RedriveAfterSeconds))
            && !db.BlockedUsers.Any(b => b.UserId == c.UserId));
        var counters = await unanswered.AsNoTracking()
            .OrderBy(c => c.ThresholdAnnouncedAtUtc ?? DateTime.MinValue).ThenBy(c => c.UserId)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var counter in counters)
        {
            var claimed = await unanswered
                .Where(c => c.UserId == counter.UserId && c.ThresholdAnnouncedAtUtc == counter.ThresholdAnnouncedAtUtc)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, _ => ReportsDbContext.ClockUtc()), ct);
            if (claimed == 0) continue;

            await outbox.PublishAsync(new UserReportThresholdReached(counter.UserId, counter.DistinctReporters));
            thresholds++;
        }

        var retries = requests.Count + thresholds;
        if (retries > 0)
        {
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
            Redrives.Add(requests.Count, new KeyValuePair<string, object?>("kind", "submission"));
            Redrives.Add(thresholds, new KeyValuePair<string, object?>("kind", "threshold"));
            logger.LogWarning("Re-announced {Submissions} submissions and {Thresholds} thresholds", requests.Count, thresholds);
        }
        return retries;
    }
}

public sealed class ReportReconcilerService(
    IServiceScopeFactory scopes,
    IOptions<ReportingOptions> options,
    IHostApplicationLifetime lifetime, ILogger<ReportReconcilerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var intake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var interval = TimeSpan.FromSeconds(options.Value.RedriveIntervalSeconds);
        while (!intake.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, intake.Token);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ReportReconciler>()
                    .RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (intake.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Reconciliation failed, will retry");
            }
        }
    }
}
