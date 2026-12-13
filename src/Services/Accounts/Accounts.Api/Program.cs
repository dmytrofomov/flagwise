using Accounts.Api;
using BuildingBlocks.Hosting;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=accounts;Username=accounts;Password=forum-local-dev";

builder.Services.AddMessaging<AccountsDbContext>(builder.Configuration, connection, "accounts",
    typeof(BlockUserOnThresholdReached));

builder.Services.AddScoped<IRegistrationStore, RegistrationStore>();
builder.Services.AddScoped<RegisterUser>();

await using var app = builder.Build();

app.MapServiceHealth("accounts");

app.MapGet("/users", async (AccountsDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Users.OrderBy(u => u.UserName).Select(u => UserResponse.From(u)).ToListAsync(ct)));

app.MapGet("/users/{id:guid}", async (Guid id, AccountsDbContext db, CancellationToken ct) =>
    await db.Users.FindAsync([id], ct) is { } user
        ? Results.Ok(UserResponse.From(user))
        : Results.NotFound());

app.MapPost("/users", async (CreateUserRequest request, RegisterUser handler, CancellationToken ct) =>
{
    var result = await handler.ExecuteAsync(request.UserName, ct);
    return result switch
    {
        { User: { } user } => Results.Created($"/users/{user.Id}", UserResponse.From(user)),
        { Status: RegistrationStatus.NameTaken } => Results.Conflict(new { error = "userName is taken" }),
        { Status: RegistrationStatus.InvalidName } => Results.BadRequest(new { error = "userName is required" }),
        _ => throw new InvalidOperationException()
    };
});

return await app.RunServiceAsync<AccountsDbContext>(args, seed: () => AccountsSeed.RunAsync(app.Configuration, connection));

namespace Accounts.Api
{
    public record CreateUserRequest(string? UserName);

    public record UserResponse(Guid Id, string UserName, bool IsBlocked, DateTime? BlockedAtUtc)
    {
        public static UserResponse From(User user) => new(user.Id, user.UserName, user.IsBlocked, user.BlockedAtUtc);
    }

    public sealed class AccountsApiMarker;
}
