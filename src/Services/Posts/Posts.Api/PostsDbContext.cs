using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Posts.Api;

public class BlockedAuthor
{
    public Guid UserId { get; set; }
    public DateTime BlockedAtUtc { get; set; }
}

public class PostsDbContext(DbContextOptions<PostsDbContext> options) : DbContext(options)
{
    public DbSet<Post> Posts => Set<Post>();
    public DbSet<KnownUser> KnownUsers => Set<KnownUser>();
    public DbSet<BlockedAuthor> BlockedAuthors => Set<BlockedAuthor>();

    internal Task<int> RememberBlockedAuthorAsync(Guid userId, DateTime blockedAtUtc, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "BlockedAuthors" ("UserId", "BlockedAtUtc") VALUES ({userId}, {blockedAtUtc})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);

    internal Task<int> RememberUserAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownUsers" ("UserId") VALUES ({userId})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BlockedAuthor>().HasKey(b => b.UserId);
        modelBuilder.Entity<KnownUser>().HasKey(u => u.UserId);
    }
}
