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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>().HasIndex(u => u.UserName).IsUnique();
    }
}
