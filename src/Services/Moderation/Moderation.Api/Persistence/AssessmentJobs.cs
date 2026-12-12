using Microsoft.EntityFrameworkCore;

namespace Moderation.Api;

public sealed partial class ModerationDbContext
{
    internal Task<int> EnsureJobAsync(Guid postId, string configurationId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "Jobs" ("PostId", "ConfigurationId", "AvailableAtUtc", "Attempts")
            VALUES ({postId}, {configurationId}, now(), 0)
            ON CONFLICT ("PostId", "ConfigurationId") DO NOTHING
            """, ct);

    internal async Task<AssessmentJob?> ClaimAsync(string configurationId, TimeSpan lease, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        // One statement claims a due row. PostgreSQL releases the lock before the provider call.
        var rows = await Jobs.FromSql($"""
            UPDATE "Jobs" SET "LeaseToken" = {token}, "AvailableAtUtc" = now() + {lease},
                              "Attempts" = "Attempts" + 1
            WHERE ("PostId", "ConfigurationId") IN (
                SELECT "PostId", "ConfigurationId" FROM "Jobs"
                WHERE "ConfigurationId" = {configurationId} AND "AvailableAtUtc" <= now()
                ORDER BY "AvailableAtUtc", "PostId" LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    private IQueryable<AssessmentJob> OwnedJob(AssessmentJob job) =>
        Jobs.Where(j => j.PostId == job.PostId && j.ConfigurationId == job.ConfigurationId
            && j.LeaseToken != null && j.LeaseToken == job.LeaseToken);

    internal Task<int> ScheduleRetryAsync(AssessmentJob job, TimeSpan delay, CancellationToken ct) =>
        OwnedJob(job).Where(j => j.AvailableAtUtc > DateTime.UtcNow)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.LeaseToken, (Guid?)null)
                .SetProperty(j => j.AvailableAtUtc, j => DateTime.UtcNow + delay), ct);

    // The transaction may have waited on the post lock past the lease deadline.
    [DbFunction("clock_timestamp", IsBuiltIn = true)]
    private static DateTime WallClockUtc() => throw new NotSupportedException();

    internal Task<int> DeleteOwnedJobAsync(AssessmentJob job, CancellationToken ct) =>
        OwnedJob(job).Where(j => j.AvailableAtUtc > WallClockUtc()).ExecuteDeleteAsync(ct);
}
