using System.Diagnostics;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace Moderation.Api;

public sealed class RememberPost(ModerationDbContext db)
{
    public Task HandleAsync(PostCreated @event, CancellationToken ct) =>
        db.RememberPostAsync(@event.PostId, @event.AuthorId, @event.Content, ct);
}

/// <summary>A report that reached Moderation before its post. It leaves its batch and retries alone (ADR 0009).</summary>
public sealed record AssessReportLater(AssessmentRequest Request);

public sealed class AssessReports(IDbContextOutbox<ModerationDbContext> outbox, AssessmentConfiguration configuration)
{
    private readonly ModerationDbContext db = outbox.DbContext;
    private static readonly System.Diagnostics.Metrics.Counter<long> CacheHits =
        ForumTelemetry.Meter.CreateCounter<long>("moderation.cache_hits");

    public async Task HandleAsync(AssessmentsRequested[] messages, CancellationToken ct)
    {
        var (_, rejected) = await RegisterAsync(messages.SelectMany(m => m.Requests), deferEarly: true, ct);
        if (rejected.Count == 0) return;

        // Accepted items have committed. Replay of a mixed envelope is idempotent.
        var conflicts = rejected.Select(r => r.Request).ToHashSet();
        throw ApplyItemException.DeadLetterAndAckOthers(
            messages.Where(m => m.Requests.Any(conflicts.Contains)).ToArray<object>());
    }

    public async Task HandleAsync(AssessReportLater request, CancellationToken ct)
    {
        var (early, rejected) = await RegisterAsync([request.Request], deferEarly: false, ct);
        if (early.Count > 0) throw new ProjectionNotReadyException("moderation.posts");
        if (rejected.Count > 0) throw new MessageRejectedException(rejected[0].Reason);
    }

    private async Task<(List<AssessmentRequest> Early, List<(AssessmentRequest Request, string Reason)> Rejected)> RegisterAsync(
        IEnumerable<AssessmentRequest> requests, bool deferEarly, CancellationToken ct)
    {
        var early = new List<AssessmentRequest>();
        var rejected = new List<(AssessmentRequest, string)>();
        var accepted = new List<AssessmentRequest>();
        foreach (var group in requests.GroupBy(r => r.ReportId))
        {
            var first = group.First();
            // The reconciler may submit the same binding with a different trace.
            if (group.Any(r => r.PostId != first.PostId || r.ReportedUserId != first.ReportedUserId))
                rejected.AddRange(group.Select(r => (r, "Conflicting report bindings")));
            else
                accepted.Add(first);
        }
        if (accepted.Count == 0) return (early, rejected);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var posts = await db.LockPostsAsync([.. accepted.Select(r => r.PostId).Distinct()], ct);

        // Read after the post locks: another delivery of the same report has committed by now.
        var reportIds = accepted.Select(r => r.ReportId).ToArray();
        var reports = await db.Reports.AsNoTracking().Where(r => reportIds.Contains(r.ReportId)).ToDictionaryAsync(r => r.ReportId, ct);
        var postIds = posts.Keys.ToArray();
        var verdicts = await db.Assessments.AsNoTracking().Where(a => postIds.Contains(a.PostId))
            .ToDictionaryAsync(a => (a.PostId, a.ConfigurationId), ct);

        var added = new List<AssessedReport>();
        var jobs = new HashSet<Guid>();
        var replies = new List<ReportAssessed>();
        foreach (var request in accepted)
        {
            if (!posts.TryGetValue(request.PostId, out var post))
            {
                early.Add(request);
                continue;
            }
            if (post.AuthorId != request.ReportedUserId)
            {
                rejected.Add((request, "Post author mismatch"));
                continue;
            }

            var known = reports.TryGetValue(request.ReportId, out var report);
            report ??= new AssessedReport
            {
                ReportId = request.ReportId,
                PostId = request.PostId,
                ConfigurationId = configuration.Id,
                TraceParent = request.TraceParent ?? Activity.Current?.Id,
            };
            if (report.PostId != request.PostId)
            {
                rejected.Add((request, "Report already bound to another post"));
                continue;
            }

            if (verdicts.TryGetValue((request.PostId, report.ConfigurationId), out var verdict))
            {
                CacheHits.Add(1);
                replies.Add(verdict.ForReport(report.ReportId, post.AuthorId));
            }
            else if (report.ConfigurationId == configuration.Id)
            {
                jobs.Add(post.PostId);
            }
            else
            {
                rejected.Add((request, "Pending report requires its original assessment configuration"));
                continue;
            }
            if (!known) added.Add(report);
        }

        if (added.Count > 0) await db.AddReportsAsync(added, ct);

        foreach (var reply in ReportsAssessed.From(replies))
            await outbox.PublishAsync(reply);

        // A retry must not reset a lease or bypass backoff.
        if (jobs.Count > 0) await db.EnsureJobsAsync([.. jobs], configuration.Id, ct);
        if (deferEarly)
            foreach (var request in early)
                await outbox.PublishAsync(new AssessReportLater(request));

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return (early, rejected);
    }
}
