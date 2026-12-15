using BuildingBlocks.Hosting;
using BuildingBlocks.Messaging;
using Moderation.Api;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=moderation;Username=moderation;Password=forum-local-dev";
builder.Services.AddMessaging<ModerationDbContext>(builder.Configuration, connection, "moderation",
    typeof(RememberPost), typeof(AssessReports));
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
builder.Services.AddOptions<WorkerOptions>().BindConfiguration("Moderation:Worker").ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddHostedService<AssessmentWorker>();

await using var app = builder.Build();

app.MapServiceHealth("moderation");

app.MapGet("/rules", () => Results.Ok(new
{
    version = ForumRules.Version,
    rules = ForumRules.All,
    offlineAssessor = OfflineAssessor.Name + " (checks R1 and R2 only)",
}));

return await app.RunServiceAsync<ModerationDbContext>(args, validateStartup: AssessmentConfiguration.ValidatePendingJobsAsync);

namespace Moderation.Api
{
    public sealed class ModerationApiMarker;
}
