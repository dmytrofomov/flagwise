using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Only the delivery that moves a pending report to valid may increment the counter.</summary>
public sealed class ApplyAssessment(IDbContextOutbox<ReportsDbContext> outbox, IOptions<ReportingOptions> options)
{
    private readonly ReportsDbContext db = outbox.DbContext;

    public async Task HandleAsync(ReportAssessed verdict, CancellationToken ct)
    {
        using var activity = ForumTelemetry.Source.StartActivity("assessment.apply");
        if (verdict.Verdict is not (ReportStatus.Valid or ReportStatus.Rejected))
        {
            throw new InvalidOperationException("Unknown verdict");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var changed = await db.Reports
            .Where(r => r.Id == verdict.ReportId
                && r.ReportedUserId == verdict.ReportedUserId
                && r.Status == ReportStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, verdict.Verdict)
                .SetProperty(r => r.RuleId, verdict.RuleId)
                .SetProperty(r => r.Explanation, verdict.Explanation)
                .SetProperty(r => r.Assessor, verdict.Assessor)
                .SetProperty(r => r.RulesVersion, verdict.RulesVersion), ct);

        if (changed == 1 && verdict.Verdict == ReportStatus.Valid)
        {
            await outbox.CountValidReportAsync(verdict.ReportedUserId, options.Value.BlockThreshold, ct);
        }

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
