using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Reports.Api;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=reports;Username=reports;Password=forum-local-dev";
builder.Services.AddMessaging<ReportsDbContext>(builder.Configuration, connection, "reports",
    typeof(RememberPost), typeof(RememberBlockedUser), typeof(RememberUser), typeof(ApplyAssessment));
builder.Services.Configure<ReportingOptions>(builder.Configuration.GetSection("Reporting"));
builder.Services.AddScoped<IReportSubmissionStore, ReportSubmissionStore>();
builder.Services.AddScoped(sp =>
{
    var policy = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReportingOptions>>().Value;
    return new ReportService(sp.GetRequiredService<IReportSubmissionStore>(), policy.RequireModeration, policy.MaxReasonLength);
});
builder.Services.AddScoped<ReportReconciler>();
builder.Services.AddHostedService<ReportReconcilerService>();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<ReportsDbContext>().Database.MigrateAsync();
}

app.MapGet("/health", () => Results.Ok(new { service = "reports" }));

app.MapPost("/reports", SubmitReport.HandleAsync);
app.MapGet("/users/{userId:guid}/reports", GetReportSummary.HandleAsync);

app.Run();

namespace Reports.Api
{
    public sealed class ReportsApiMarker;
}
