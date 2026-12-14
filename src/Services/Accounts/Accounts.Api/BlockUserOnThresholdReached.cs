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
        // PostgreSQL keeps microseconds. Truncating here makes a republished event equal to the first one.
        var now = DateTime.UtcNow;
        var blockedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        // Concurrent deliveries recheck IsBlocked after acquiring the row lock.
        var changed = await db.Users.Where(u => u.Id == @event.UserId && !u.IsBlocked)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.IsBlocked, true)
                .SetProperty(u => u.BlockedAtUtc, blockedAt), ct);
        if (changed == 0)
        {
            // Reports repeats the request only while it has not seen the block, so a lost UserBlocked
            // must be published again. The original time keeps every projection identical.
            var existing = await db.Users.Where(u => u.Id == @event.UserId)
                .Select(u => new { u.BlockedAtUtc }).SingleOrDefaultAsync(ct)
                ?? throw new MessageRejectedException($"Threshold reached for unknown user {@event.UserId}");
            if (existing.BlockedAtUtc is not DateTime originalBlockedAt)
                throw new MessageRejectedException($"Blocked user {@event.UserId} has no block time");
            await outbox.PublishAsync(new UserBlocked(@event.UserId, originalBlockedAt));
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
            logger.LogInformation("Republished block of {UserId}", @event.UserId);
            return;
        }
        await outbox.PublishAsync(new UserBlocked(@event.UserId, blockedAt));

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        logger.LogInformation("Blocked {UserId} after {Count} distinct reporters", @event.UserId, @event.DistinctReporters);
    }
}
