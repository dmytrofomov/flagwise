using BuildingBlocks.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace BuildingBlocks.Messaging;

public static class MessagingExtensions
{
    public static void AddMessaging<TDbContext>(this IServiceCollection services, IConfiguration configuration,
        string connection, string service, params Type[] handlers) where TDbContext : DbContext
    {
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            services.AddForumTelemetry(service);
            services.AddHostedService<OutboxMonitor<TDbContext>>();
        }

        var useRabbitMq = configuration["Messaging:Transport"] != "InMemory";
        services.AddServiceHealth<TDbContext>(useRabbitMq);
        services.AddDbContext<TDbContext>(options => options.UseNpgsql(connection));
        services.AddWolverine(opts =>
        {
            opts.AutoBuildMessageStorageOnStartup = JasperFx.AutoCreate.None;
            opts.UseRuntimeCompilation();
            opts.CodeGeneration.TypeLoadMode = JasperFx.CodeGeneration.TypeLoadMode.Dynamic;
            opts.ApplicationAssembly = typeof(TDbContext).Assembly;
            opts.RememberApplicationAssembly = false;
            opts.ServiceName = "flagwise-" + service;
            opts.UseSystemTextJsonForSerialization(json => json.PropertyNamingPolicy = null);
            opts.Discovery.DisableConventionalDiscovery();
            foreach (var handler in handlers)
                opts.Discovery.IncludeType(handler);

            opts.PersistMessagesWithPostgresql(connection, "wolverine");
            opts.UseEntityFrameworkCoreTransactions();
            opts.OnException<Exception>().RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500))
                .Then.MoveToErrorQueue();

            if (!useRabbitMq)
            {
                // Only test hosts register local handlers for every outbound contract.
                opts.OnHandlersDiscovered(discovered =>
                {
                    if (!ForumTopology.PublishedBy(service).All(discovered.Handles))
                        throw new InvalidOperationException("In-memory messaging requires local test subscribers.");
                });
                return;
            }

            var broker = configuration.GetSection("RabbitMq").Get<RabbitMqOptions>() ?? new();
            opts.UseRabbitMq(broker.Configure).AutoProvision().UseQuorumQueues()
                .ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
                })
                .CustomizeDeadLetterQueueing(new DeadLetterQueue("flagwise.errors", DeadLetterQueueMode.WolverineStorage));

            // Producer and consumer must declare identical quorum arguments in either startup order.
            static void ConfigureQueue(IRabbitMqQueue queue) => queue.Arguments["x-delivery-limit"] = -1;

            opts.ListenToRabbitQueue(ForumTopology.Queue(service, broker.QueuePrefix), ConfigureQueue).UseDurableInbox();
            foreach (var message in ForumTopology.PublishedBy(service))
            {
                foreach (var (target, events) in ForumTopology.Subscriptions)
                {
                    if (events.Contains(message))
                        opts.PublishMessage(message).ToRabbitQueue(ForumTopology.Queue(target, broker.QueuePrefix), ConfigureQueue)
                            .UseDurableOutbox();
                }
            }
        });
    }
}
