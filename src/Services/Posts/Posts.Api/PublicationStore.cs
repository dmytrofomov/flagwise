using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Posts.Api;

internal sealed class PublicationStore(IDbContextOutbox<PostsDbContext> outbox) : IPublicationStore
{
    public Task<bool> IsKnownAsync(Guid authorId, CancellationToken ct) =>
        outbox.DbContext.KnownUsers.AnyAsync(u => u.UserId == authorId, ct);

    public Task<bool> IsBlockedAsync(Guid authorId, CancellationToken ct) =>
        outbox.DbContext.BlockedAuthors.AnyAsync(b => b.UserId == authorId, ct);

    public async Task PublishAsync(Post post, CancellationToken ct)
    {
        outbox.DbContext.Posts.Add(post);
        await outbox.PublishAsync(new PostCreated(post.Id, post.AuthorId, post.Content));
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
