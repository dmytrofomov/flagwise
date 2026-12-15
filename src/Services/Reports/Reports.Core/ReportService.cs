namespace Reports.Core;

public interface IReportSubmissionStore
{
    /// <summary>Everything the rules need, in one read. Null when the reporter is unknown.</summary>
    Task<SubmissionFacts?> LoadFactsAsync(Guid reporterId, Guid postId, CancellationToken ct);

    /// <summary>Must still reject a concurrent duplicate: the facts can be stale by now.</summary>
    Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct);
}

/// <param name="ExistingReportId">This reporter's earlier report against the post's author.</param>
public sealed record SubmissionFacts(bool ReporterBlocked, Guid? AuthorId, Guid? ExistingReportId);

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

public record SubmitReportResult(SubmitReportStatus Status, Report? Report = null, Guid? ExistingReportId = null);

public sealed class ReportService(IReportSubmissionStore store, bool requireModeration, int maxReasonLength)
{
    public async Task<SubmitReportResult> SubmitAsync(Guid reporterId, Guid postId, string? reason, CancellationToken ct)
    {
        if (await store.LoadFactsAsync(reporterId, postId, ct) is not { } facts)
            return new(SubmitReportStatus.ReporterUnknown);

        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > maxReasonLength)
        {
            return new(SubmitReportStatus.InvalidReason);
        }

        if (facts.ReporterBlocked)
        {
            return new(SubmitReportStatus.ReporterBlocked);
        }

        if (facts.AuthorId is not Guid reportedUserId)
        {
            return new(SubmitReportStatus.PostNotFound);
        }

        if (reportedUserId == reporterId)
        {
            return new(SubmitReportStatus.SelfReport);
        }

        if (facts.ExistingReportId is Guid existing)
        {
            return new(SubmitReportStatus.Duplicate, ExistingReportId: existing);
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
