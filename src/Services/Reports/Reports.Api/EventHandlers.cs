using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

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

    public Task HandleAsync(UsersBlocked[] messages, CancellationToken ct) =>
        HandleAsync([.. messages.SelectMany(m => m.Users)], ct);

    public async Task HandleAsync(UserBlocked[] users, CancellationToken ct)
    {
        var added = await db.RememberBlockedUsersAsync([.. users.Select(u => u.UserId)], ct);
        if (added.Count == 0 || !TimeToBlock.Enabled) return;

        var announced = await db.ReportedUserCounters
            .Where(c => added.Contains(c.UserId) && c.ThresholdAnnouncedAtUtc != null)
            .ToDictionaryAsync(c => c.UserId, c => c.ThresholdAnnouncedAtUtc!.Value, ct);
        foreach (var user in users.DistinctBy(u => u.UserId))
            if (announced.TryGetValue(user.UserId, out var since) && since <= user.BlockedAtUtc)
                TimeToBlock.Record((user.BlockedAtUtc - since).TotalSeconds);
    }
}

public class RememberUser(ReportsDbContext db)
{
    public Task HandleAsync(UserCreated @event, CancellationToken ct) =>
        db.RememberUserAsync(@event.UserId, ct);
}
