using BuildingBlocks.Hosting;
using BuildingBlocks.Messaging;
using BuildingBlocks.Web;
using Microsoft.EntityFrameworkCore;
using Posts.Api;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=posts;Username=posts;Password=forum-local-dev";
builder.Services.AddMessaging<PostsDbContext>(builder.Configuration, connection, "posts",
    typeof(RememberBlockedAuthor), typeof(RememberUser));

builder.Services.AddScoped<IPublicationStore, PublicationStore>();
builder.Services.AddScoped<PublishPost>();

await using var app = builder.Build();

const int MaxPostsInList = 200;

app.MapServiceHealth("posts");

app.MapGet("/posts", async (PostsDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Posts.OrderByDescending(p => p.CreatedAtUtc).Take(MaxPostsInList).Select(p => PostResponse.From(p)).ToListAsync(ct)));

app.MapGet("/posts/{id:guid}", async (Guid id, PostsDbContext db, CancellationToken ct) =>
    await db.Posts.FindAsync([id], ct) is { } post
        ? Results.Ok(PostResponse.From(post))
        : Results.NotFound());

app.MapPost("/posts", async (CreatePostRequest request, HttpContext http, PublishPost handler, CancellationToken ct) =>
{
    if (!http.TryGetUserId(out var authorId))
    {
        return Results.Unauthorized();
    }

    var result = await handler.ExecuteAsync(authorId, request.Content, ct);
    return result switch
    {
        { Post: { } post } => Results.Created($"/posts/{post.Id}", PostResponse.From(post)),
        { Status: PublicationStatus.UnknownAuthor } => Results.Unauthorized(),
        { Status: PublicationStatus.Blocked } => Results.Json(new { error = "account is blocked" }, statusCode: StatusCodes.Status403Forbidden),
        { Status: PublicationStatus.InvalidContent } => Results.BadRequest(new { error = $"content is required (max {PublishPost.MaxContentLength} characters)" }),
        _ => throw new InvalidOperationException()
    };
});

return await app.RunServiceAsync<PostsDbContext>(args);

namespace Posts.Api
{
    public record CreatePostRequest(string? Content);

    public record PostResponse(Guid Id, Guid AuthorId, string Content, DateTime CreatedAtUtc)
    {
        public static PostResponse From(Post post) => new(post.Id, post.AuthorId, post.Content, post.CreatedAtUtc);
    }

    public sealed class PostsApiMarker;
}
