using RabbitMQ.Client;

namespace BuildingBlocks.Messaging;

public sealed class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    /// <summary>Optional deployment namespace, also used to isolate real-broker tests.</summary>
    public string QueuePrefix { get; set; } = "";

    public void Configure(ConnectionFactory factory)
    {
        factory.HostName = Host;
        factory.Port = Port;
        factory.UserName = User;
        factory.Password = Password;
    }
}
