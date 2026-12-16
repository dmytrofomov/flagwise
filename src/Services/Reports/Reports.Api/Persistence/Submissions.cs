using Microsoft.EntityFrameworkCore;

namespace Reports.Api;

public partial class ReportsDbContext
{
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
}
