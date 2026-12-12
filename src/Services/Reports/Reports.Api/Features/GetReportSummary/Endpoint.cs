using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Reports.Api;

public record ReportSummaryResponse(
    Guid UserId,
    int DistinctReporters,
    int BlockThreshold,
    bool ThresholdReached,
    IReadOnlyList<ReportResponse> Reports);

internal static class GetReportSummary
{
    private const int MaxReportsInSummary = 200;

    public static async Task<IResult> HandleAsync(
        Guid userId, HttpContext http, ReportsDbContext db, IOptions<ReportingOptions> options, CancellationToken ct)
    {
        // Like X-User-Id, this role header must be supplied by a trusted gateway in production.
        if (http.Request.Headers["X-Role"] != "Support")
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var reports = await db.Reports
            .Where(r => r.ReportedUserId == userId)
            .OrderBy(r => r.CreatedAtUtc)
            .Take(MaxReportsInSummary)
            .Select(r => ReportResponse.From(r, options.Value.RequireModeration))
            .ToListAsync(ct);
        var counter = await db.ReportedUserCounters.FindAsync([userId], ct);
        var distinctReporters = counter?.DistinctReporters ?? 0;

        return Results.Ok(new ReportSummaryResponse(
            userId,
            distinctReporters,
            options.Value.BlockThreshold,
            distinctReporters >= options.Value.BlockThreshold,
            reports));
    }
}
