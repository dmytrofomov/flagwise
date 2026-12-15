using System.Diagnostics;
using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Reads and stores concurrent submissions in groups: one query, one transaction and one message per group.</summary>
internal sealed class ReportSubmissionStore : IReportSubmissionStore
{
    private sealed record Submission(Report Report, string? TraceParent);

    private readonly IServiceScopeFactory _scopes;
    private readonly int _blockThreshold;
    private readonly GroupedWork<(Guid ReporterId, Guid PostId), SubmissionFacts?> _reads;
    private readonly GroupedWork<Submission, SubmitReportResult> _writes;

    public ReportSubmissionStore(IServiceScopeFactory scopes, IOptions<ReportingOptions> options)
    {
        _scopes = scopes;
        _blockThreshold = options.Value.BlockThreshold;
        _reads = new(workers: 2, ReportsSubmitted.MaxReports, ReadAsync);
        _writes = new(workers: 4, ReportsSubmitted.MaxReports, WriteAsync);
    }

    public Task<SubmissionFacts?> LoadFactsAsync(Guid reporterId, Guid postId, CancellationToken ct) =>
        _reads.RunAsync((reporterId, postId), ct);

    public Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct) =>
        _writes.RunAsync(new(report, Activity.Current?.Id), ct);

    private async Task<SubmissionFacts?[]> ReadAsync((Guid ReporterId, Guid PostId)[] requests)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportsDbContext>();
        var facts = new SubmissionFacts?[requests.Length];
        foreach (var row in await db.LoadSubmissionFactsAsync(
            [.. requests.Select(r => r.ReporterId)], [.. requests.Select(r => r.PostId)], CancellationToken.None))
            if (row.Known) facts[row.Position - 1] = new(row.Blocked, row.AuthorId, row.ExistingReportId);
        return facts;
    }

    private async Task<SubmitReportResult[]> WriteAsync(Submission[] submissions)
    {
        // The callers own the cancellation tokens and leave one by one; a started group always finishes.
        var ct = CancellationToken.None;
        await using var scope = _scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<ReportsDbContext>>();
        var db = outbox.DbContext;

        HashSet<Guid> created;
        await using (await db.Database.BeginTransactionAsync(ct))
        {
            // The unique index guards concurrent submissions, inside the group and between groups.
            created = [.. await db.InsertReportsAsync([.. submissions.Select(s => s.Report)], ct)];
            var stored = submissions.Where(s => created.Contains(s.Report.Id)).ToArray();
            await outbox.CountValidReportsAsync(
                [.. stored.Where(s => s.Report.Status == ReportStatus.Valid).Select(s => s.Report.ReportedUserId)], _blockThreshold, ct);
            if (stored.Length > 0)
                await outbox.PublishAsync(new ReportsSubmitted([.. stored.Select(s => Announce(s.Report, s.TraceParent))]));
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
        }

        var results = new SubmitReportResult[submissions.Length];
        for (var i = 0; i < results.Length; i++)
        {
            var report = submissions[i].Report;
            results[i] = created.Contains(report.Id)
                ? new(SubmitReportStatus.Created, report)
                : new(SubmitReportStatus.Duplicate, ExistingReportId: await db.Reports
                    .Where(r => r.ReporterId == report.ReporterId && r.ReportedUserId == report.ReportedUserId)
                    .Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct));
        }
        return results;
    }

    private static ReportSubmitted Announce(Report report, string? traceParent) =>
        new(report.Id, report.ReporterId, report.ReportedUserId, report.PostId, report.Reason, report.Status == ReportStatus.Pending)
        {
            TraceParent = traceParent,
        };
}
