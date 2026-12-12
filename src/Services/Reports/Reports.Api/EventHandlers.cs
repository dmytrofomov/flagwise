using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;

namespace Reports.Api;

public class RememberPost(ReportsDbContext db)
{
    public Task HandleAsync(PostCreated @event, CancellationToken ct) =>
        db.RememberPostAsync(@event.PostId, @event.AuthorId, ct);
}

public class RememberBlockedUser(ReportsDbContext db)
{
    private static readonly System.Diagnostics.Metrics.Histogram<double> TimeToBlock =
        ForumTelemetry.Meter.CreateHistogram<double>("reports.threshold_to_block", "s");

    public async Task HandleAsync(UserBlocked @event, CancellationToken ct)
    {
        var changed = await db.RememberBlockedUserAsync(@event.UserId, ct);
        if (changed == 1 && TimeToBlock.Enabled)
        {
            var counter = await db.ReportedUserCounters.FindAsync([@event.UserId], ct);
            if (counter?.ThresholdAnnouncedAtUtc is DateTime announced && announced <= @event.BlockedAtUtc)
                TimeToBlock.Record((@event.BlockedAtUtc - announced).TotalSeconds);
        }
    }
}

public class RememberUser(ReportsDbContext db)
{
    public Task HandleAsync(UserCreated @event, CancellationToken ct) =>
        db.RememberUserAsync(@event.UserId, ct);
}
