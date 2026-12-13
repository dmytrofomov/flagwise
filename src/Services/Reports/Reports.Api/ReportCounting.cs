using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

internal static class ReportCounting
{
    /// <summary>Run inside the caller's transaction so the count and threshold event commit together.</summary>
    internal static async Task CountValidReportAsync(
        this IDbContextOutbox<ReportsDbContext> outbox, Guid reportedUserId, int blockThreshold, CancellationToken ct)
    {
        var db = outbox.DbContext;
        var distinctReporters = await db.IncrementCounterAsync(reportedUserId, ct);

        // Only one increment reaches the threshold. The reconciler handles missing replies.
        if (distinctReporters == blockThreshold)
        {
            await outbox.PublishAsync(new UserReportThresholdReached(reportedUserId, distinctReporters));
            await db.ReportedUserCounters.Where(c => c.UserId == reportedUserId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, _ => ReportsDbContext.ClockUtc()), ct);
        }
    }
}
