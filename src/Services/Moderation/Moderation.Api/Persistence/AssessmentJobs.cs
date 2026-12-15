using Microsoft.EntityFrameworkCore;

namespace Moderation.Api;

public sealed partial class ModerationDbContext
{
    internal Task<int> EnsureJobsAsync(Guid[] postIds, string configurationId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "Jobs" ("PostId", "ConfigurationId", "AvailableAtUtc", "Attempts")
            SELECT id, {configurationId}, now(), 0 FROM unnest({postIds}) AS id ORDER BY id
            ON CONFLICT ("PostId", "ConfigurationId") DO NOTHING
            """, ct);

    internal Task<List<AssessmentJob>> ClaimAsync(string configurationId, TimeSpan lease, int limit, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        // One statement claims due rows. PostgreSQL releases the locks before the provider calls.
        // The CTE runs once. An IN (... LIMIT n SKIP LOCKED) subquery can be rescanned per outer row
        // under a nested-loop plan and pick more rows than asked when concurrent claimers change the locks.
        return Jobs.FromSql($"""
            WITH next AS MATERIALIZED (
                SELECT "PostId", "ConfigurationId" FROM "Jobs"
                WHERE "ConfigurationId" = {configurationId} AND "AvailableAtUtc" <= now()
                ORDER BY "AvailableAtUtc", "PostId" LIMIT {limit} FOR UPDATE SKIP LOCKED
            )
            UPDATE "Jobs" AS j SET "LeaseToken" = {token}, "AvailableAtUtc" = now() + {lease},
                                   "Attempts" = j."Attempts" + 1
            FROM next
            WHERE j."PostId" = next."PostId" AND j."ConfigurationId" = next."ConfigurationId"
            RETURNING j."PostId", j."ConfigurationId", j."AvailableAtUtc", j."LeaseToken", j."Attempts"
            """).AsNoTracking().ToListAsync(ct);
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
