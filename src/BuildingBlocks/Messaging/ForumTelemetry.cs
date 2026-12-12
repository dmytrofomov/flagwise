using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace BuildingBlocks.Messaging;

public static class ForumTelemetry
{
    private const string Name = "Flagwise";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);

    public static ActivityContext Parent(string? traceParent) =>
        ActivityContext.TryParse(traceParent, null, isRemote: true, out var context) ? context : default;

    internal static void AddForumTelemetry(this IServiceCollection services, string serviceName)
    {
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("flagwise." + serviceName))
            // The uninstrumented ASP.NET request parent can have Recorded=false.
            // Export our explicit spans when opted in, without collecting request URLs.
            .WithTracing(tracing => tracing.AddSource(Name, "Wolverine").SetSampler(new AlwaysOnSampler()).AddOtlpExporter())
            .WithMetrics(metrics => metrics.AddMeter(Name, "Wolverine").AddOtlpExporter());
    }
}
