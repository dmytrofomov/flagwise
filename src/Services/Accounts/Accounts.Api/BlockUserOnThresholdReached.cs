using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Accounts.Api;

public class BlockUserOnThresholdReached(IDbContextOutbox<AccountsDbContext> outbox, ILogger<BlockUserOnThresholdReached> logger)
{
    private readonly AccountsDbContext db = outbox.DbContext;

    public async Task HandleAsync(UserReportThresholdReached @event, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        using var activity = ForumTelemetry.Source.StartActivity("account.block");
        var blockedAt = DateTime.UtcNow;
        // Concurrent deliveries recheck IsBlocked after acquiring the row lock.
        var changed = await db.Users.Where(u => u.Id == @event.UserId && !u.IsBlocked)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.IsBlocked, true)
                .SetProperty(u => u.BlockedAtUtc, blockedAt), ct);
        if (changed == 0)
        {
            if (!await db.Users.AnyAsync(u => u.Id == @event.UserId, ct))
                throw new InvalidOperationException($"Threshold reached for unknown user {@event.UserId}");
            return;
        }
        await outbox.PublishAsync(new UserBlocked(@event.UserId, blockedAt));

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        logger.LogInformation("Blocked {UserId} after {Count} distinct reporters", @event.UserId, @event.DistinctReporters);
    }
}
