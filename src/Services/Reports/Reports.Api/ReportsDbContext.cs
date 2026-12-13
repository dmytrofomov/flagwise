using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Count only valid reports, in the transaction that makes them valid.</summary>
public class ReportedUserCounter
{
    public Guid UserId { get; set; }
    public int DistinctReporters { get; set; }

    public DateTime? ThresholdAnnouncedAtUtc { get; set; }
}

public class KnownPost
{
    public Guid PostId { get; set; }
    public Guid AuthorId { get; set; }
}

public class BlockedUser
{
    public Guid UserId { get; set; }
}

public class ReportsDbContext(DbContextOptions<ReportsDbContext> options) : DbContext(options)
{
    [DbFunction("clock_timestamp", IsBuiltIn = true)]
    internal static DateTime ClockUtc() => throw new NotSupportedException();

    public DbSet<Report> Reports => Set<Report>();
    public DbSet<KnownUser> KnownUsers => Set<KnownUser>();
    public DbSet<ReportedUserCounter> ReportedUserCounters => Set<ReportedUserCounter>();
    public DbSet<KnownPost> KnownPosts => Set<KnownPost>();
    public DbSet<BlockedUser> BlockedUsers => Set<BlockedUser>();

    internal Task<int> RememberPostAsync(Guid postId, Guid authorId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownPosts" ("PostId", "AuthorId") VALUES ({postId}, {authorId})
            ON CONFLICT ("PostId") DO NOTHING
            """, ct);

    internal Task<int> RememberBlockedUserAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "BlockedUsers" ("UserId") VALUES ({userId})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);

    internal Task<int> RememberUserAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownUsers" ("UserId") VALUES ({userId})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);

    /// <summary>PostgreSQL serializes increments per author and returns the count under the row lock.</summary>
    internal async Task<int> IncrementCounterAsync(Guid reportedUserId, CancellationToken ct)
    {
        var rows = await Database
            .SqlQuery<int>($"""
                INSERT INTO "ReportedUserCounters" ("UserId", "DistinctReporters")
                VALUES ({reportedUserId}, 1)
                ON CONFLICT ("UserId") DO UPDATE SET "DistinctReporters" = "ReportedUserCounters"."DistinctReporters" + 1
                RETURNING "DistinctReporters" AS "Value"
                """)
            .ToListAsync(ct);
        return rows.Single();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Report>()
            .HasIndex(r => new { r.ReporterId, r.ReportedUserId })
            .IsUnique();

        // The support view and the reconciler read by reported user and by status.
        modelBuilder.Entity<Report>().HasIndex(r => r.ReportedUserId);
        modelBuilder.Entity<Report>().HasIndex(r => r.Status);

        modelBuilder.Entity<ReportedUserCounter>().ToTable("ReportedUserCounters").HasKey(c => c.UserId);
        modelBuilder.Entity<KnownPost>().HasKey(p => p.PostId);
        modelBuilder.Entity<BlockedUser>().HasKey(b => b.UserId);
        modelBuilder.Entity<KnownUser>().HasKey(u => u.UserId);
    }
}
