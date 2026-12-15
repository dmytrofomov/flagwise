using BuildingBlocks.Contracts;

namespace Posts.Api;

public class RememberBlockedAuthor(PostsDbContext db)
{
    public Task HandleAsync(UsersBlocked[] messages, CancellationToken ct) =>
        db.RememberBlockedAuthorsAsync([.. messages.SelectMany(m => m.Users)], ct);

    public Task HandleAsync(UserBlocked[] users, CancellationToken ct) => db.RememberBlockedAuthorsAsync(users, ct);
}

public class RememberUser(PostsDbContext db)
{
    public Task HandleAsync(UserCreated @event, CancellationToken ct) =>
        db.RememberUserAsync(@event.UserId, ct);
}
