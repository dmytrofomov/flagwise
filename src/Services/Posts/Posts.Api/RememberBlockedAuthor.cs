using BuildingBlocks.Contracts;

namespace Posts.Api;

public class RememberBlockedAuthor(PostsDbContext db)
{
    public Task HandleAsync(UserBlocked @event, CancellationToken ct) =>
        db.RememberBlockedAuthorAsync(@event.UserId, @event.BlockedAtUtc, ct);
}

public class RememberUser(PostsDbContext db)
{
    public Task HandleAsync(UserCreated @event, CancellationToken ct) =>
        db.RememberUserAsync(@event.UserId, ct);
}
