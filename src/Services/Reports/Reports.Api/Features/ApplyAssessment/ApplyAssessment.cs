using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Only the delivery that moves a pending report to valid may increment the counter.</summary>
public sealed class ApplyAssessments(IDbContextOutbox<ReportsDbContext> outbox, IOptions<ReportingOptions> options)
{
    private readonly ReportsDbContext db = outbox.DbContext;

    public async Task HandleAsync(ReportsAssessed[] messages, CancellationToken ct)
    {
        await ApplyAsync([.. messages.SelectMany(m => m.Verdicts)], ct);
        Reject(messages.Where(m => m.Verdicts.Any(v => !IsKnown(v))));
    }

    public async Task HandleAsync(ReportAssessed[] verdicts, CancellationToken ct)
    {
        await ApplyAsync(verdicts, ct);
        Reject(verdicts.Where(v => !IsKnown(v)));
    }

    private static bool IsKnown(ReportAssessed verdict) => verdict.Verdict is ReportStatus.Valid or ReportStatus.Rejected;

    // The known verdicts are committed, so only messages with an unknown one leave for dead-letter storage.
    private static void Reject(IEnumerable<object> messages)
    {
        var rejected = messages.ToArray();
        if (rejected.Length > 0) throw ApplyItemException.DeadLetterAndAckOthers(rejected);
    }

    private async Task ApplyAsync(ReportAssessed[] verdicts, CancellationToken ct)
    {
        using var activity = ForumTelemetry.Source.StartActivity("assessment.apply");
        activity?.SetTag("batch.size", verdicts.Length);
        var accepted = verdicts.Where(IsKnown).DistinctBy(v => v.ReportId).OrderBy(v => v.ReportId).ToArray();

        if (accepted.Length == 0) return;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var counted = await db.ApplyVerdictsAsync(accepted, ct);
        await outbox.CountValidReportsAsync(counted, options.Value.BlockThreshold, ct);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
