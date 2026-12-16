using BuildingBlocks.Hosting;
using BuildingBlocks.Messaging;
using Reports.Api;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Db")
    ?? "Host=localhost;Database=reports;Username=reports;Password=forum-local-dev";
builder.Services.AddMessaging<ReportsDbContext>(builder.Configuration, connection, "reports",
    typeof(RememberPost), typeof(RememberBlockedUser), typeof(RememberUser), typeof(ApplyAssessments));
builder.Services.AddOptions<ReportingOptions>().BindConfiguration("Reporting").ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddSingleton<ReportSubmissionStore>();
builder.Services.AddSingleton<IReportSubmissionStore>(sp => sp.GetRequiredService<ReportSubmissionStore>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportSubmissionStore>());
builder.Services.AddScoped(sp =>
{
    var policy = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReportingOptions>>().Value;
    return new ReportService(sp.GetRequiredService<IReportSubmissionStore>(), policy.RequireModeration, policy.MaxReasonLength);
});
builder.Services.AddScoped<ReportReconciler>();
builder.Services.AddHostedService<ReportReconcilerService>();

await using var app = builder.Build();

app.MapServiceHealth("reports");

app.MapPost("/reports", SubmitReport.HandleAsync);
app.MapGet("/users/{userId:guid}/reports", GetReportSummary.HandleAsync);

return await app.RunServiceAsync<ReportsDbContext>(args);

namespace Reports.Api
{
    public sealed class ReportsApiMarker;
}
