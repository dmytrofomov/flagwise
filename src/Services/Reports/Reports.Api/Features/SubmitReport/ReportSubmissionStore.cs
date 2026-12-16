using System.Diagnostics;
using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

/// <summary>Reads and stores concurrent submissions in groups: one query, one transaction and one message per group.</summary>
internal sealed class ReportSubmissionStore : IReportSubmissionStore, IHostedService
{
    private sealed record Submission(Report Report, string? TraceParent);

    private readonly IServiceScopeFactory _scopes;
    private readonly int _blockThreshold;
    private readonly GroupedWork<(Guid ReporterId, Guid PostId), SubmissionFacts?> _reads;
    private readonly GroupedWork<Submission, SubmitReportResult> _writes;

    public ReportSubmissionStore(IServiceScopeFactory scopes, IOptions<ReportingOptions> options)
    {
        _scopes = scopes;
        var settings = options.Value;
        _blockThreshold = settings.BlockThreshold;
        _reads = new("read", settings.QueueCapacity, settings.ReadWorkers, AssessmentsRequested.MaxRequests, ReadAsync);
        _writes = new("write", settings.QueueCapacity, settings.WriteWorkers, AssessmentsRequested.MaxRequests, WriteAsync);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_reads.StopAsync(), _writes.StopAsync()).WaitAsync(cancellationToken);

    public Task<SubmissionFacts?> LoadFactsAsync(Guid reporterId, Guid postId, CancellationToken ct) =>
        _reads.RunAsync((reporterId, postId), ct);

    public Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct) =>
        _writes.RunAsync(new(report, Activity.Current?.Id), ct);

    private async Task<SubmissionFacts?[]> ReadAsync((Guid ReporterId, Guid PostId)[] requests)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportsDbContext>();
        var facts = new SubmissionFacts?[requests.Length];
        var rows = await db.LoadSubmissionFactsAsync(
            [.. requests.Select(r => r.ReporterId)], [.. requests.Select(r => r.PostId)], CancellationToken.None);
        foreach (var row in rows)
        {
            if (row.Known) facts[row.Position - 1] = new(row.Blocked, row.AuthorId, row.ExistingReportId);
        }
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
            var pending = stored.Where(s => s.Report.Status == ReportStatus.Pending)
                .Select(s => new AssessmentRequest(s.Report.Id, s.Report.ReportedUserId, s.Report.PostId, s.TraceParent))
                .ToArray();
            if (pending.Length > 0) await outbox.PublishAsync(new AssessmentsRequested(pending));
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
}
