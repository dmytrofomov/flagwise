using BuildingBlocks.Messaging;

namespace ForumReports.BrokerTests;

internal static class BrokerTestSettings
{
    // Local-development defaults mirror docker-compose.yml; the main suite guards against drift.
    public static RabbitMqOptions Create(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        return new RabbitMqOptions
        {
            Host = environment("RabbitMq__Host") ?? "127.0.0.1",
            Port = int.Parse(environment("RabbitMq__Port") ?? "5672"),
            User = environment("RabbitMq__User") ?? "forum",
            Password = environment("RabbitMq__Password") ?? "forum-local-dev",
            QueuePrefix = "test." + Guid.NewGuid().ToString("N") + ".",
        };
    }
}
