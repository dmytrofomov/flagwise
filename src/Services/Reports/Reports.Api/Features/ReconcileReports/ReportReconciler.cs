using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Re-announce stale pending reports and unanswered thresholds.</summary>
public sealed class ReportReconciler(IDbContextOutbox<ReportsDbContext> outbox, IOptions<ReportingOptions> options)
{
    private readonly ReportsDbContext db = outbox.DbContext;
    private static readonly System.Diagnostics.Metrics.Histogram<double> PendingAge =
        ForumTelemetry.Meter.CreateHistogram<double>("reports.pending.age", "s");
    private const int BatchSize = 50;
    private readonly ReportingOptions _options = options.Value;

    public async Task<int> RunAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc.AddSeconds(-_options.RedriveAfterSeconds);

        if (PendingAge.Enabled)
        {
            var oldest = await db.Reports.Where(r => r.Status == ReportStatus.Pending)
                .MinAsync(r => (DateTime?)r.CreatedAtUtc, ct);
            PendingAge.Record(oldest.HasValue ? (nowUtc - oldest.Value).TotalSeconds : 0);
        }

        var stalePending = await db.Reports
            .Where(r => r.Status == ReportStatus.Pending && (r.LastSubmittedAtUtc ?? r.CreatedAtUtc) < cutoff)
            .OrderBy(r => r.CreatedAtUtc)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var report in stalePending)
        {
            await outbox.PublishAsync(new ReportSubmitted(
                report.Id, report.ReporterId, report.ReportedUserId, report.PostId, report.Reason, RequireModeration: true));
            report.LastSubmittedAtUtc = nowUtc;
        }

        var unanswered = await db.ReportedUserCounters
            .Where(c => c.DistinctReporters >= _options.BlockThreshold
                && (c.ThresholdAnnouncedAtUtc == null || c.ThresholdAnnouncedAtUtc < cutoff)
                && !db.BlockedUsers.Any(b => b.UserId == c.UserId))
            .OrderBy(c => c.ThresholdAnnouncedAtUtc ?? DateTime.MinValue).ThenBy(c => c.UserId)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var counter in unanswered)
        {
            await outbox.PublishAsync(new UserReportThresholdReached(counter.UserId, counter.DistinctReporters));
            counter.ThresholdAnnouncedAtUtc = nowUtc;
        }

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return stalePending.Count + unanswered.Count;
    }
}

public sealed class ReportReconcilerService(
    IServiceScopeFactory scopes,
    IOptions<ReportingOptions> options,
    ILogger<ReportReconcilerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.RedriveIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
                await using var scope = scopes.CreateAsyncScope();
                var repaired = await scope.ServiceProvider.GetRequiredService<ReportReconciler>()
                    .RunAsync(DateTime.UtcNow, stoppingToken);
                if (repaired > 0)
                {
                    logger.LogWarning("Re-announced {Count} stale reports or thresholds", repaired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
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
