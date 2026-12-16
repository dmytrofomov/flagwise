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
        var conflicts = new HashSet<Guid>();
        var accepted = new List<ReportAssessed>();
        foreach (var group in messages.SelectMany(m => m.Verdicts).Where(IsKnown).GroupBy(v => v.ReportId))
        {
            var first = group.First();
            if (group.Any(v => v != first)) conflicts.Add(first.ReportId);
            else accepted.Add(first);
        }
        if (accepted.Count > 0) await ApplyAsync([.. accepted.OrderBy(v => v.ReportId)], conflicts, ct);

        // Other items in a poisoned envelope have already committed and are safe to replay.
        var rejected = messages.Where(m => m.Verdicts.Any(v => !IsKnown(v) || conflicts.Contains(v.ReportId))).ToArray<object>();
        if (rejected.Length > 0) throw ApplyItemException.DeadLetterAndAckOthers(rejected);
    }

    private static bool IsKnown(ReportAssessed verdict) => verdict.Verdict is ReportStatus.Valid or ReportStatus.Rejected;

    private async Task ApplyAsync(ReportAssessed[] verdicts, HashSet<Guid> conflicts, CancellationToken ct)
    {
        using var activity = ForumTelemetry.Source.StartActivity("assessment.apply");
        activity?.SetTag("batch.size", verdicts.Length);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = (await db.ApplyVerdictsAsync(verdicts, ct)).ToHashSet();
        if (changed.Count != verdicts.Length)
        {
            var skipped = verdicts.Where(v => !changed.Contains(v.ReportId)).ToArray();
            conflicts.UnionWith(await FindConflictsAsync(skipped, ct));
        }

        var counted = verdicts.Where(v => v.Verdict == ReportStatus.Valid && changed.Contains(v.ReportId))
            .Select(v => v.ReportedUserId).ToArray();
        await outbox.CountValidReportsAsync(counted, options.Value.BlockThreshold, ct);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }

    // A fresh READ COMMITTED snapshot sees concurrent winners. Only exact replays are harmless.
    private async Task<IEnumerable<Guid>> FindConflictsAsync(ReportAssessed[] skipped, CancellationToken ct)
    {
        var ids = skipped.Select(v => v.ReportId).ToArray();
        var stored = await db.Reports.Where(r => ids.Contains(r.Id))
            .Select(r => new ReportAssessed(r.Id, r.ReportedUserId, r.Status, r.RuleId,
                r.Explanation!, r.Assessor!, r.RulesVersion!)).ToListAsync(ct);
        return skipped.Except(stored).Select(v => v.ReportId);
    }
}
