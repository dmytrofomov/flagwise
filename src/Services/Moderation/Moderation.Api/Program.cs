using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=moderation;Username=moderation;Password=forum-local-dev";
builder.Services.AddMessaging<ModerationDbContext>(builder.Configuration, connection, "moderation",
    typeof(RememberPost), typeof(AssessReport));
builder.Services.Configure<ModelOptions>(builder.Configuration.GetSection("Moderation:Model"));

if (string.IsNullOrWhiteSpace(builder.Configuration["Moderation:Model:BaseUrl"]))
{
    builder.Services.AddSingleton<IPostAssessor, OfflineAssessor>();
}
else
{
    builder.Services.AddSingleton<HttpClient>();
    builder.Services.AddSingleton<IPostAssessor, LlmAssessor>();
}

builder.Services.AddSingleton<AssessmentConfiguration>();
builder.Services.AddHostedService<AssessmentWorker>();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ModerationDbContext>();
    await db.Database.MigrateAsync();
    var configuration = scope.ServiceProvider.GetRequiredService<AssessmentConfiguration>();
    if (await db.Jobs.AnyAsync(j => j.ConfigurationId != configuration.Id))
        throw new InvalidOperationException(
            "Pending assessments require the previous configuration. Restore it and drain Jobs before switching.");
}

app.MapGet("/health", () => Results.Ok(new { service = "moderation" }));

app.MapGet("/rules", () => Results.Ok(new
{
    version = ForumRules.Version,
    rules = ForumRules.All,
    offlineAssessor = OfflineAssessor.Name + " (checks R1 and R2 only)",
}));

app.Run();

namespace Moderation.Api
{
    public sealed class ModerationApiMarker;
}
