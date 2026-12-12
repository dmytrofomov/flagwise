using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Moderation.Api;

public sealed class RememberPost(ModerationDbContext db)
{
    public Task HandleAsync(PostCreated @event, CancellationToken ct) =>
        db.RememberPostAsync(@event.PostId, @event.AuthorId, @event.Content, ct);
}

public sealed class AssessReport(IDbContextOutbox<ModerationDbContext> outbox, AssessmentConfiguration configuration)
{
    private readonly ModerationDbContext db = outbox.DbContext;
    private static readonly System.Diagnostics.Metrics.Counter<long> CacheHits =
        ForumTelemetry.Meter.CreateCounter<long>("moderation.cache_hits");

    public async Task HandleAsync(ReportSubmitted request, CancellationToken ct)
    {
        if (!request.RequireModeration) return;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var post = await db.LockPostAsync(request.PostId, ct);
        if (post.AuthorId != request.ReportedUserId)
            throw new InvalidOperationException("Post author mismatch");

        var report = await db.Reports.FindAsync([request.ReportId], ct);
        if (report is null)
        {
            report = new AssessedReport
            {
                ReportId = request.ReportId,
                PostId = request.PostId,
                ConfigurationId = configuration.Id,
                TraceParent = System.Diagnostics.Activity.Current?.Id,
            };
            db.Reports.Add(report);
        }
        else if (report.PostId != request.PostId)
        {
            throw new InvalidOperationException("Report already bound to another post");
        }

        var verdict = await db.Assessments.SingleOrDefaultAsync(a => a.PostId == request.PostId
            && a.ConfigurationId == report.ConfigurationId, ct);
        if (verdict is not null)
        {
            CacheHits.Add(1);
            await outbox.PublishAsync(verdict.ForReport(report.ReportId, post.AuthorId));
        }
        else if (report.ConfigurationId == configuration.Id)
        {
            // A retry must not reset a lease or bypass backoff.
            await db.EnsureJobAsync(post.PostId, configuration.Id, ct);
        }
        else
        {
            throw new InvalidOperationException("Pending report requires its original assessment configuration");
        }

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
