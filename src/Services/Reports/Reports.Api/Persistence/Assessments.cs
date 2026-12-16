using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Reports.Api;

public partial class ReportsDbContext
{
    /// <summary>Returns the IDs of all reports that left pending in this transaction.</summary>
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
                RETURNING r."Id"
            )
            SELECT "Id" AS "Value" FROM changed
            """).ToListAsync(ct);
    }
}
