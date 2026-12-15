using System.Diagnostics;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace Accounts.Api;

public class BlockUserOnThresholdReached(IDbContextOutbox<AccountsDbContext> outbox, ILogger<BlockUserOnThresholdReached> logger)
{
    private readonly AccountsDbContext db = outbox.DbContext;

    public async Task HandleAsync(UserReportThresholdReached[] events, CancellationToken ct)
    {
        var requests = events.DistinctBy(e => e.UserId).ToDictionary(e => e.UserId);
        var ids = requests.Keys.ToArray();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // PostgreSQL keeps microseconds. Truncating here makes a republished event equal to the first one.
        var now = DateTime.UtcNow;
        var blockedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        // Concurrent batches wait for these locks in one order, then see which users are already blocked.
        var waiting = await db.LockUnblockedAsync(ids, ct);
        await db.Users.Where(u => waiting.Contains(u.Id) && !u.IsBlocked)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.IsBlocked, true)
                .SetProperty(u => u.BlockedAtUtc, blockedAt), ct);

        // Reports repeats the request only while it has not seen the block, so a lost UsersBlocked
        // must be published again. The original time keeps every projection identical.
        var blocked = await db.Users.Where(u => ids.Contains(u.Id) && u.IsBlocked && u.BlockedAtUtc != null)
            .Select(u => new UserBlocked(u.Id, u.BlockedAtUtc!.Value)).ToListAsync(ct);
        foreach (var message in UsersBlocked.From(blocked))
            await outbox.PublishAsync(message);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);

        foreach (var user in blocked)
        {
            var request = requests[user.UserId];
            ForumTelemetry.Source.StartActivity("account.block", ActivityKind.Internal, ForumTelemetry.Parent(request.TraceParent))?.Dispose();
            if (waiting.Contains(user.UserId))
                logger.LogInformation("Blocked {UserId} after {Count} distinct reporters", user.UserId, request.DistinctReporters);
            else
                logger.LogInformation("Republished block of {UserId}", user.UserId);
        }

        // The known users are committed. An unknown user, or a block without a time, contradicts owned state.
        var known = blocked.Select(u => u.UserId).ToHashSet();
        var rejected = events.Where(e => !known.Contains(e.UserId)).ToArray<object>();
        if (rejected.Length > 0) throw ApplyItemException.DeadLetterAndAckOthers(rejected);
    }
}
