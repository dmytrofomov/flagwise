using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace BuildingBlocks.Hosting;

public static class ServiceHealth
{
    public static void AddServiceHealth<T>(this IServiceCollection services, bool useRabbitMq) where T : DbContext
    {
        services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
        var checks = services.AddHealthChecks();
        checks.AddCheck<StorageCheck<T>>("postgres", timeout: TimeSpan.FromSeconds(3));
        if (useRabbitMq)
            checks.AddCheck<BrokerCheck>("rabbitmq", timeout: TimeSpan.FromSeconds(3));
    }

    public static void MapServiceHealth(this WebApplication app, string service)
    {
        var lifetime = app.Lifetime;
        bool Started() => lifetime.ApplicationStarted.IsCancellationRequested;
        bool Stopping() => lifetime.ApplicationStopping.IsCancellationRequested;

        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/health"))
                http.Response.Headers.CacheControl = "no-store";
            else if (!Started() || Stopping())
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            await next(http);
        });

        app.MapGet("/health", () => Results.Ok(new { service }));
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/startup", () => Results.StatusCode(Started() ? 200 : 503));
        app.MapGet("/health/ready", async (HealthCheckService checks, CancellationToken ct) =>
        {
            if (!Started() || Stopping()) return Results.StatusCode(503);
            var report = await checks.CheckHealthAsync(ct);
            return Results.StatusCode(report.Status == HealthStatus.Healthy && !Stopping() ? 200 : 503);
        });
    }

    private sealed class StorageCheck<T>(T db, IWolverineRuntime runtime) : IHealthCheck where T : DbContext
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            if ((await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
                return HealthCheckResult.Unhealthy("Pending migrations.");
            await runtime.Storage.Admin.AssertStorageProvisionedAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class BrokerCheck(IWolverineRuntime runtime) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            var check = runtime.Options.Transports.ForScheme("rabbitmq")?.BuildHealthCheck(runtime);
            return check is not null && (await check.CheckHealthAsync(cancellationToken)).Status == TransportHealthStatus.Healthy
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy();
        }
    }
}
