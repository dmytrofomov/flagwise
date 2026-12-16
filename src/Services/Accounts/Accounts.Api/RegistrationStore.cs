using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Wolverine.EntityFrameworkCore;

namespace Accounts.Api;

internal sealed class RegistrationStore(IDbContextOutbox<AccountsDbContext> outbox) : IRegistrationStore
{
    public async Task<bool> TryRegisterAsync(User user, CancellationToken ct)
    {
        outbox.DbContext.Users.Add(user);
        await outbox.PublishAsync(new UserCreated(user.Id));
        try
        {
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }
}
