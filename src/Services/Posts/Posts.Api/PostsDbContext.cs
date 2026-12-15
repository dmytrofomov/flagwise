using BuildingBlocks.Contracts;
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

    internal Task<int> RememberBlockedAuthorsAsync(UserBlocked[] users, CancellationToken ct)
    {
        var ids = users.Select(u => u.UserId).ToArray();
        var times = users.Select(u => u.BlockedAtUtc).ToArray();
        return Database.ExecuteSqlAsync($"""
            INSERT INTO "BlockedAuthors" ("UserId", "BlockedAtUtc")
            SELECT id, blocked FROM unnest({ids}, {times}) AS u(id, blocked) ORDER BY id
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);
    }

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
