namespace Reports.Core;

public interface IReportSubmissionStore
{
    Task<bool> IsKnownAsync(Guid reporterId, CancellationToken ct);
    Task<bool> IsBlockedAsync(Guid reporterId, CancellationToken ct);
    Task<Guid?> FindAuthorAsync(Guid postId, CancellationToken ct);
    Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct);
}

public enum SubmitReportStatus
{
    Created,
    Duplicate,
    InvalidReason,
    PostNotFound,
    SelfReport,
    ReporterBlocked,
    ReporterUnknown,
}

public record SubmitReportResult(SubmitReportStatus Status, Report? Report = null);

public sealed class ReportService(IReportSubmissionStore store, bool requireModeration, int maxReasonLength)
{
    public async Task<SubmitReportResult> SubmitAsync(Guid reporterId, Guid postId, string? reason, CancellationToken ct)
    {
        if (!await store.IsKnownAsync(reporterId, ct))
            return new(SubmitReportStatus.ReporterUnknown);

        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > maxReasonLength)
        {
            return new(SubmitReportStatus.InvalidReason);
        }

        if (await store.IsBlockedAsync(reporterId, ct))
        {
            return new(SubmitReportStatus.ReporterBlocked);
        }

        if (await store.FindAuthorAsync(postId, ct) is not Guid reportedUserId)
        {
            return new(SubmitReportStatus.PostNotFound);
        }

        if (reportedUserId == reporterId)
        {
            return new(SubmitReportStatus.SelfReport);
        }

        var report = new Report
        {
            Id = Guid.NewGuid(),
            ReporterId = reporterId,
            ReportedUserId = reportedUserId,
            PostId = postId,
            Reason = reason,
            CreatedAtUtc = DateTime.UtcNow,
            Status = requireModeration ? ReportStatus.Pending : ReportStatus.Valid,
        };

        return await store.TrySubmitAsync(report, ct);
    }
}
