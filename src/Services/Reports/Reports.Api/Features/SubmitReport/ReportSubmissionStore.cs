using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Wolverine.EntityFrameworkCore;

namespace Reports.Api;

internal sealed class ReportSubmissionStore(IDbContextOutbox<ReportsDbContext> outbox, IOptions<ReportingOptions> options) : IReportSubmissionStore
{
    private readonly ReportsDbContext db = outbox.DbContext;

    public Task<bool> IsKnownAsync(Guid reporterId, CancellationToken ct) =>
        db.KnownUsers.AnyAsync(u => u.UserId == reporterId, ct);

    public Task<bool> IsBlockedAsync(Guid reporterId, CancellationToken ct) =>
        db.BlockedUsers.AnyAsync(b => b.UserId == reporterId, ct);

    public Task<Guid?> FindAuthorAsync(Guid postId, CancellationToken ct) =>
        db.KnownPosts.Where(p => p.PostId == postId).Select(p => (Guid?)p.AuthorId).SingleOrDefaultAsync(ct);

    public async Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct)
    {
        var reporterId = report.ReporterId;
        var reportedUserId = report.ReportedUserId;
        // The unique index still guards concurrent submissions.
        var existing = await FindAsync(reporterId, reportedUserId, ct);
        if (existing is not null)
        {
            return new(SubmitReportStatus.Duplicate, existing);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        db.Reports.Add(report);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(ct);
            db.Entry(report).State = EntityState.Detached;
            return new(SubmitReportStatus.Duplicate, await FindAsync(reporterId, reportedUserId, ct));
        }

        if (report.Status == ReportStatus.Valid)
        {
            await outbox.CountValidReportAsync(reportedUserId, options.Value.BlockThreshold, ct);
        }

        await outbox.PublishAsync(new ReportSubmitted(report.Id, reporterId, reportedUserId, report.PostId, report.Reason, report.Status == ReportStatus.Pending));

        await outbox.SaveChangesAndFlushMessagesAsync(ct);

        return new(SubmitReportStatus.Created, report);
    }

    private Task<Report?> FindAsync(Guid reporterId, Guid reportedUserId, CancellationToken ct) =>
        db.Reports.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ReporterId == reporterId && r.ReportedUserId == reportedUserId, ct);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
