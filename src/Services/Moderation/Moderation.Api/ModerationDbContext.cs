using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Moderation.Api;

public sealed class ModerationPost
{
    public Guid PostId { get; set; }
    public Guid AuthorId { get; set; }
    public string? Content { get; set; }
}

/// <summary>One verdict per post and versioned assessment configuration.</summary>
public sealed class CachedAssessment
{
    public Guid PostId { get; set; }
    public required string ConfigurationId { get; set; }
    public required string RulesVersion { get; set; }
    public required string Verdict { get; set; }
    public string? RuleId { get; set; }
    public required string Explanation { get; set; }
    public required string Assessor { get; set; }

    public ReportAssessed ForReport(Guid reportId, Guid authorId) =>
        new(reportId, authorId, Verdict, RuleId, Explanation, Assessor, RulesVersion);
}

/// <summary>Each report keeps its original post and assessment configuration.</summary>
public sealed class AssessedReport
{
    public Guid ReportId { get; set; }
    public required Guid PostId { get; init; }
    public required string ConfigurationId { get; init; }
    public string? TraceParent { get; set; }
}

public sealed class AssessmentJob
{
    public Guid PostId { get; set; }
    public required string ConfigurationId { get; set; }
    public DateTime AvailableAtUtc { get; set; }
    public Guid? LeaseToken { get; set; }
    public int Attempts { get; set; }
}

public sealed partial class ModerationDbContext(DbContextOptions<ModerationDbContext> options) : DbContext(options)
{
    public DbSet<AssessmentJob> Jobs => Set<AssessmentJob>();
    public DbSet<ModerationPost> Posts => Set<ModerationPost>();
    public DbSet<CachedAssessment> Assessments => Set<CachedAssessment>();
    public DbSet<AssessedReport> Reports => Set<AssessedReport>();

    internal Task<int> RememberPostAsync(Guid postId, Guid authorId, string? content, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "Posts" ("PostId", "AuthorId", "Content") VALUES ({postId}, {authorId}, {content})
            ON CONFLICT ("PostId") DO NOTHING
            """, ct);

    // Registration and completion acquire these same locks before reading any waiting reports. One fixed order
    // keeps concurrent batches from deadlocking. Posts whose content has not arrived are left out.
    internal async Task<Dictionary<Guid, ModerationPost>> LockPostsAsync(Guid[] ids, CancellationToken ct)
    {
        // Named columns: a prepared SELECT * fails once a migration adds a column (ADR 0008).
        var posts = await Posts.FromSql($"""
            SELECT "PostId", "AuthorId", "Content" FROM "Posts" WHERE "PostId" = ANY({ids}) ORDER BY "PostId" FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        return posts.Where(p => p.Content is not null).ToDictionary(p => p.PostId);
    }

    // One statement per batch instead of one per report. A report bound to two posts at once must fail and retry,
    // so a duplicate key is an error here, not a row to skip.
    internal Task<int> AddReportsAsync(IReadOnlyCollection<AssessedReport> reports, CancellationToken ct)
    {
        Guid[] ids = [.. reports.Select(r => r.ReportId)], posts = [.. reports.Select(r => r.PostId)];
        string[] configurations = [.. reports.Select(r => r.ConfigurationId)];
        string?[] traces = [.. reports.Select(r => r.TraceParent)];
        return Database.ExecuteSqlAsync($"""
            INSERT INTO "Reports" ("ReportId", "ConfigurationId", "PostId", "TraceParent")
            SELECT id, configuration, post, trace
            FROM unnest({ids}, {configurations}, {posts}, {traces}) AS r(id, configuration, post, trace) ORDER BY id
            """, ct);
    }

    internal async Task<ModerationPost> LockPostAsync(Guid id, CancellationToken ct) =>
        (await LockPostsAsync([id], ct)).GetValueOrDefault(id) ?? throw new ProjectionNotReadyException("moderation.posts");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ModerationPost>().HasKey(p => p.PostId);
        modelBuilder.Entity<CachedAssessment>().HasKey(a => new { a.PostId, a.RulesVersion, a.ConfigurationId });
        modelBuilder.Entity<AssessmentJob>().HasKey(j => new { j.PostId, j.ConfigurationId });
        modelBuilder.Entity<AssessmentJob>().HasIndex(j => new { j.ConfigurationId, j.AvailableAtUtc });
        modelBuilder.Entity<AssessedReport>().HasIndex(r => new { r.PostId, r.ConfigurationId });
        modelBuilder.Entity<AssessedReport>().HasKey(r => r.ReportId);
    }
}
