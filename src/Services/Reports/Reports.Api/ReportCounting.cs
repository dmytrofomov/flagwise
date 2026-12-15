using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

internal static class ReportCounting
{
    /// <summary>Run inside the caller's transaction so the count and threshold event commit together.</summary>
    /// <param name="reportedUserIds">One entry per report that became valid.</param>
    internal static async Task CountValidReportsAsync(this IDbContextOutbox<ReportsDbContext> outbox,
        IReadOnlyCollection<Guid> reportedUserIds, int blockThreshold, CancellationToken ct)
    {
        if (reportedUserIds.Count == 0) return;
        var db = outbox.DbContext;

        // The counter row serializes increments, so exactly one step crosses the threshold, whatever its size.
        // The reconciler handles missing replies.
        var crossed = (await db.IncrementCountersAsync(reportedUserIds, ct))
            .Where(c => c.Total >= blockThreshold && c.Total - c.Added < blockThreshold).ToArray();
        if (crossed.Length == 0) return;

        foreach (var counter in crossed)
            await outbox.PublishAsync(new UserReportThresholdReached(counter.UserId, counter.Total)
            {
                TraceParent = System.Diagnostics.Activity.Current?.Id,
            });
        var users = crossed.Select(c => c.UserId).Order().ToArray();
        await db.ReportedUserCounters.Where(c => users.Contains(c.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, _ => ReportsDbContext.ClockUtc()), ct);
    }
}
