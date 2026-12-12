namespace Posts.Core;

public interface IPublicationStore
{
    Task<bool> IsKnownAsync(Guid authorId, CancellationToken ct);
    Task<bool> IsBlockedAsync(Guid authorId, CancellationToken ct);
    Task PublishAsync(Post post, CancellationToken ct);
}

public enum PublicationStatus { Created, UnknownAuthor, Blocked, InvalidContent }
public sealed record PublicationResult(PublicationStatus Status, Post? Post = null);

public sealed class PublishPost(IPublicationStore store)
{
    public const int MaxContentLength = 5000;

    public async Task<PublicationResult> ExecuteAsync(Guid authorId, string? content, CancellationToken ct)
    {
        if (!await store.IsKnownAsync(authorId, ct))
            return new(PublicationStatus.UnknownAuthor);
        if (await store.IsBlockedAsync(authorId, ct))
            return new(PublicationStatus.Blocked);

        content = content?.Trim();
        if (string.IsNullOrEmpty(content) || content.Length > MaxContentLength)
            return new(PublicationStatus.InvalidContent);

        var post = new Post { Id = Guid.NewGuid(), AuthorId = authorId, Content = content, CreatedAtUtc = DateTime.UtcNow };
        await store.PublishAsync(post, ct);
        return new(PublicationStatus.Created, post);
    }
}
