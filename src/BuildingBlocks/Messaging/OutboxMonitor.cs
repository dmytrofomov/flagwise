using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Messaging;

internal sealed class OutboxMonitor<T>(IServiceScopeFactory scopes, ILogger<OutboxMonitor<T>> logger)
    : BackgroundService where T : DbContext
{
    private static readonly Gauge<double> Age = ForumTelemetry.Meter.CreateGauge<double>("outbox.oldest.age", "s");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await SampleAsync(scope.ServiceProvider.GetRequiredService<T>(), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Outbox sample unavailable ({Kind})", ex.GetType().Name);
            }
        }
    }

    // Wolverine's counts omit enqueue time. Read only the aggregate from its own schema.
    internal async Task SampleAsync(T db, CancellationToken ct)
    {
        var age = await db.Database.SqlQuery<double>($"""
            SELECT greatest(0, extract(epoch FROM now() - min("timestamp")))::float8 AS "Value"
            FROM "wolverine"."wolverine_outgoing_envelopes"
            """).SingleAsync(ct);
        Age.Record(age);
        if (age >= 15)
            logger.LogWarning("Oldest outstanding outbox delivery is {AgeSeconds} seconds old", age);
    }
}
