using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Accounts.Api;

public class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>().HasIndex(u => u.UserName).IsUnique();
    }
}

public sealed class AccountsSeed(IServiceScopeFactory services) : IHostedService
{
    public static Guid UserId(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    private static readonly string[] Names = ["alice", "bob", "carol", "dave", "erin", "frank", "grace"];

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var db = outbox.DbContext;

        if (!await db.Users.AnyAsync(ct))
        {
            foreach (var (name, i) in Names.Select((name, i) => (name, i)))
            {
                var user = new User { Id = UserId(i + 1), UserName = name };
                db.Users.Add(user);
                await outbox.PublishAsync(new UserCreated(user.Id));
            }
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
        }
    }
}
