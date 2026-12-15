using BuildingBlocks.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Transports;

namespace BuildingBlocks.Messaging;

/// <summary><c>Messaging:Batch</c>: a batch closes when it is full or when its first message has waited this long.</summary>
public sealed class MessageBatchOptions
{
    public int Size { get; set; } = 100;
    public int WaitMilliseconds { get; set; } = 20;

    /// <summary>
    /// Batches of one message type that one instance runs at the same time. After its commit a batch publishes its
    /// replies one by one, each waiting for the broker, so most running batches wait and use no CPU or row locks.
    /// </summary>
    public int Parallel { get; set; } = 24;
}

public static class MessagingExtensions
{
    /// <summary>
    /// Wolverine's own storage connection. Its node agents hold session-level advisory locks, so it must reach
    /// PostgreSQL directly even when <c>ConnectionStrings:Db</c> goes through a transaction-pooling PgBouncer
    /// (ADR 0008). Falls back to the EF connection when no separate one is configured.
    /// </summary>
    public static string DurabilityConnection(IConfiguration configuration, string connection) =>
        configuration.GetConnectionString("Durability") is { Length: > 0 } direct ? direct : connection;

    private static IEnumerable<Type> HandledMessages(Type handler) =>
        handler.GetMethods().Where(m => m.Name == "HandleAsync").Select(m => m.GetParameters()[0].ParameterType);

    public static void AddMessaging<TDbContext>(this IServiceCollection services, IConfiguration configuration,
        string connection, string service, params Type[] handlers) where TDbContext : DbContext
    {
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            services.AddForumTelemetry(service);
            services.AddHostedService<OutboxMonitor<TDbContext>>();
        }

        var useRabbitMq = configuration["Messaging:Transport"] != "InMemory";
        var retry = MessageRetryOptions.From(configuration);
        var batching = configuration.GetSection("Messaging:Batch").Get<MessageBatchOptions>() ?? new();
        if (batching is not { Size: > 0, WaitMilliseconds: > 0, Parallel: > 0 })
            throw new InvalidOperationException("Messaging:Batch needs a positive Size, WaitMilliseconds and Parallel.");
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
            {
                opts.Discovery.IncludeType(handler);
                foreach (var message in HandledMessages(handler))
                {
                    if (message.IsArray)
                    {
                        // One transaction per batch. The short wait keeps verdicts quick when traffic is low.
                        var queue = message.GetElementType()!.Name.ToLowerInvariant() + "-batches";
                        opts.LocalQueue(queue).MaximumParallelMessages(batching.Parallel);
                        opts.BatchMessagesOf(message.GetElementType()!, batch =>
                        {
                            batch.LocalExecutionQueueName = queue;
                            batch.BatchSize = batching.Size;
                            batch.TriggerTime = TimeSpan.FromMilliseconds(batching.WaitMilliseconds);
                        });
                    }
                    else if (!ForumTopology.Subscriptions[service].Contains(message))
                    {
                        // A service's own follow-up message must survive a restart like any broker message.
                        opts.PublishMessage(message).ToLocalQueue(message.Name.ToLowerInvariant()).UseDurableInbox();
                    }
                }
            }

            // Envelopes written inside EF transactions still go through the EF connection.
            opts.PersistMessagesWithPostgresql(DurabilityConnection(configuration, connection), "wolverine");
            opts.UseEntityFrameworkCoreTransactions();

            // Handled messages are deleted little and often. The default, every minute in batches of 5,000, floods the
            // write-ahead log under load and stalls every commit for a second or two.
            opts.Durability.HandledMessageCleanupPollingTime = TimeSpan.FromSeconds(5);
            opts.Durability.HandledMessageCleanupBatchSize = 1_000;

            retry.Apply(opts);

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

            // Wolverine's default prefetch of 20 caps how many messages one inbox insert can store. Its default buffer
            // of 1,000 is one second of load-test traffic, and a listener that passes it pauses for about 12 seconds.
            opts.ListenToRabbitQueue(ForumTopology.Queue(service, broker.QueuePrefix), ConfigureQueue)
                .UseDurableInbox(new BufferingLimits(10_000, 5_000))
                .PreFetchCount(500);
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
