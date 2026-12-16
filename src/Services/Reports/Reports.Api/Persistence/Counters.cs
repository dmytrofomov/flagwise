using Microsoft.EntityFrameworkCore;

namespace Reports.Api;

public partial class ReportsDbContext
{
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
}
