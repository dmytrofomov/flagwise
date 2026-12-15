using Microsoft.EntityFrameworkCore;

namespace Accounts.Api;

public class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    internal Task<int> InsertDemoUserAsync(Guid id, string name, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "Users" ("Id", "UserName", "IsBlocked") VALUES ({id}, {name}, FALSE)
            ON CONFLICT DO NOTHING
            """, ct);

    /// <summary>Locks the listed users that are not blocked yet. The fixed order keeps batches from deadlocking.</summary>
    internal async Task<HashSet<Guid>> LockUnblockedAsync(Guid[] ids, CancellationToken ct) =>
        [.. await Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "Users" WHERE "Id" = ANY({ids}) AND NOT "IsBlocked" ORDER BY "Id" FOR UPDATE
            """).ToListAsync(ct)];

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>().HasIndex(u => u.UserName).IsUnique();
    }
}
