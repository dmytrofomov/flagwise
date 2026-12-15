using BuildingBlocks.Contracts;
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

    /// <summary>Returns the users that were not known as blocked before.</summary>
    internal Task<List<Guid>> RememberBlockedUsersAsync(Guid[] userIds, CancellationToken ct) =>
        Database.SqlQuery<Guid>($"""
            INSERT INTO "BlockedUsers" ("UserId") SELECT id FROM unnest({userIds}) AS u(id) ORDER BY id
            ON CONFLICT ("UserId") DO NOTHING
            RETURNING "UserId" AS "Value"
            """).ToListAsync(ct);

    internal Task<int> RememberUserAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownUsers" ("UserId") VALUES ({userId})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);

    internal sealed record SubmissionFactsRow(int Position, bool Known, bool Blocked, Guid? AuthorId, Guid? ExistingReportId);

    /// <summary>One row per request, in any order; <c>Position</c> starts at 1.</summary>
    internal Task<List<SubmissionFactsRow>> LoadSubmissionFactsAsync(Guid[] reporters, Guid[] posts, CancellationToken ct) =>
        Database.SqlQuery<SubmissionFactsRow>($"""
            SELECT i.n::int AS "Position",
                   EXISTS (SELECT 1 FROM "KnownUsers" AS u WHERE u."UserId" = i.reporter) AS "Known",
                   EXISTS (SELECT 1 FROM "BlockedUsers" AS b WHERE b."UserId" = i.reporter) AS "Blocked",
                   p."AuthorId",
                   (SELECT r."Id" FROM "Reports" AS r
                    WHERE r."ReporterId" = i.reporter AND r."ReportedUserId" = p."AuthorId") AS "ExistingReportId"
            FROM unnest({reporters}, {posts}) WITH ORDINALITY AS i(reporter, post, n)
            LEFT JOIN "KnownPosts" AS p ON p."PostId" = i.post
            """).ToListAsync(ct);

    /// <summary>
    /// Stores new reports and returns their ids. A pair that is already reported is skipped. The fixed order keeps
    /// concurrent groups from deadlocking on the unique index.
    /// </summary>
    internal Task<List<Guid>> InsertReportsAsync(Report[] reports, CancellationToken ct)
    {
        var ids = reports.Select(r => r.Id).ToArray();
        var reporters = reports.Select(r => r.ReporterId).ToArray();
        var reported = reports.Select(r => r.ReportedUserId).ToArray();
        var posts = reports.Select(r => r.PostId).ToArray();
        var reasons = reports.Select(r => r.Reason).ToArray();
        var created = reports.Select(r => r.CreatedAtUtc).ToArray();
        var statuses = reports.Select(r => r.Status).ToArray();
        return Database.SqlQuery<Guid>($"""
            INSERT INTO "Reports" ("Id", "ReporterId", "ReportedUserId", "PostId", "Reason", "CreatedAtUtc", "Status")
            SELECT id, reporter, reported, post, reason, created, status
            FROM unnest({ids}, {reporters}, {reported}, {posts}, {reasons}, {created}, {statuses})
                AS n(id, reporter, reported, post, reason, created, status)
            ORDER BY reporter, reported
            ON CONFLICT ("ReporterId", "ReportedUserId") DO NOTHING
            RETURNING "Id" AS "Value"
            """).ToListAsync(ct);
    }

    /// <summary>Moves pending reports to their verdicts. Returns the reported user of each report that became valid.</summary>
    internal Task<List<Guid>> ApplyVerdictsAsync(ReportAssessed[] verdicts, CancellationToken ct)
    {
        var ids = verdicts.Select(v => v.ReportId).ToArray();
        var users = verdicts.Select(v => v.ReportedUserId).ToArray();
        var statuses = verdicts.Select(v => v.Verdict).ToArray();
        var rules = verdicts.Select(v => v.RuleId).ToArray();
        var explanations = verdicts.Select(v => v.Explanation).ToArray();
        var assessors = verdicts.Select(v => v.Assessor).ToArray();
        var versions = verdicts.Select(v => v.RulesVersion).ToArray();
        return Database.SqlQuery<Guid>($"""
            WITH changed AS (
                UPDATE "Reports" AS r
                SET "Status" = v.status, "RuleId" = v.rule, "Explanation" = v.explanation,
                    "Assessor" = v.assessor, "RulesVersion" = v.version
                FROM unnest({ids}, {users}, {statuses}, {rules}, {explanations}, {assessors}, {versions})
                    AS v(id, reported, status, rule, explanation, assessor, version)
                WHERE r."Id" = v.id AND r."ReportedUserId" = v.reported AND r."Status" = {ReportStatus.Pending}
                RETURNING r."ReportedUserId", r."Status"
            )
            SELECT "ReportedUserId" AS "Value" FROM changed WHERE "Status" = {ReportStatus.Valid}
            """).ToListAsync(ct);
    }

    internal sealed record CounterChange(Guid UserId, int Added, int Total);

    /// <summary>Adds one per listed user, duplicates included. The fixed order keeps batches from deadlocking.</summary>
    internal Task<List<CounterChange>> IncrementCountersAsync(IReadOnlyCollection<Guid> reportedUserIds, CancellationToken ct)
    {
        var groups = reportedUserIds.GroupBy(id => id).ToArray();
        var users = groups.Select(g => g.Key).ToArray();
        var added = groups.Select(g => g.Count()).ToArray();
        return Database.SqlQuery<CounterChange>($"""
            WITH added AS MATERIALIZED (SELECT * FROM unnest({users}, {added}) AS a(id, n)),
            counted AS (
                INSERT INTO "ReportedUserCounters" AS c ("UserId", "DistinctReporters")
                SELECT id, n FROM added ORDER BY id
                ON CONFLICT ("UserId") DO UPDATE SET "DistinctReporters" = c."DistinctReporters" + EXCLUDED."DistinctReporters"
                RETURNING c."UserId", c."DistinctReporters"
            )
            SELECT counted."UserId", added.n AS "Added", counted."DistinctReporters" AS "Total"
            FROM counted JOIN added ON added.id = counted."UserId"
            """).ToListAsync(ct);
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
