using ForumReports.BrokerTests;

namespace ForumReports.Tests;

public class BrokerConfigurationTests
{
    [Fact]
    public void Local_compose_publishes_only_on_loopback()
    {
        var compose = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"));
        var ports = compose.Select(line => line.Trim()).Where(line => line.StartsWith("- \"")).ToArray();
        Assert.Equal(8, ports.Length);
        Assert.All(ports, port => Assert.StartsWith("- \"127.0.0.1:", port));
    }

    [Fact]
    public void Defaults_match_compose_and_ci_brokers()
    {
        var defaults = BrokerTestSettings.Create(_ => null);
        var compose = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"));
        var ci = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "ci.yml"));

        Assert.Equal(defaults.User, Value(compose, "RABBITMQ_DEFAULT_USER"));
        Assert.Equal(defaults.Password, Value(compose, "RABBITMQ_DEFAULT_PASS"));
        Assert.Equal(defaults.User, Value(ci, "RABBITMQ_DEFAULT_USER"));
        Assert.Equal(defaults.Password, Value(ci, "RABBITMQ_DEFAULT_PASS"));
        Assert.Equal(defaults.Host, Value(ci, "RabbitMq__Host"));
        Assert.Equal(defaults.User, Value(ci, "RabbitMq__User"));
        Assert.Equal(defaults.Password, Value(ci, "RabbitMq__Password"));
        Assert.Contains($"- \"127.0.0.1:{defaults.Port}:5672\"", compose.Select(line => line.Trim()));
        Assert.Contains($"- {defaults.Port}:5672", ci.Select(line => line.Trim()));
    }

    [Fact]
    public void Environment_overrides_every_connection_setting()
    {
        var environment = new Dictionary<string, string>
        {
            ["RabbitMq__Host"] = "custom-broker",
            ["RabbitMq__Port"] = "5679",
            ["RabbitMq__User"] = "custom-user",
            ["RabbitMq__Password"] = "custom-password",
        };
        var options = BrokerTestSettings.Create(key => environment.GetValueOrDefault(key));
        Assert.Equal("custom-broker", options.Host);
        Assert.Equal(5679, options.Port);
        Assert.Equal("custom-user", options.User);
        Assert.Equal("custom-password", options.Password);
    }

    [Fact]
    public void Postgres_defaults_match_compose_and_ci()
    {
        var defaults = TestPostgres.Server(_ => null);
        var compose = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml"));
        var ci = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "ci.yml"));

        Assert.Equal(defaults.Username, Value(compose, "POSTGRES_USER"));
        Assert.Equal(defaults.Password, Value(compose, "POSTGRES_PASSWORD"));
        // ci.yml starts PostgreSQL in both jobs; every copy must match.
        Assert.All(Values(ci, "POSTGRES_USER"), value => Assert.Equal(defaults.Username, value));
        Assert.All(Values(ci, "POSTGRES_PASSWORD"), value => Assert.Equal(defaults.Password, value));
        Assert.Equal(2, Values(ci, "POSTGRES_USER").Length);
        Assert.Contains($"- \"127.0.0.1:{defaults.Port}:5432\"", compose.Select(line => line.Trim()));
        Assert.Equal(2, ci.Count(line => line.Trim() == $"- {defaults.Port}:5432"));
    }

    [Fact]
    public void Broker_tests_use_isolated_queue_prefixes()
    {
        var first = BrokerTestSettings.Create(_ => null);
        var second = BrokerTestSettings.Create(_ => null);
        Assert.StartsWith("test.", first.QueuePrefix);
        Assert.EndsWith(".", first.QueuePrefix);
        Assert.True(Guid.TryParseExact(first.QueuePrefix[5..^1], "N", out _));
        Assert.NotEqual(first.QueuePrefix, second.QueuePrefix);
    }

    private static string Value(string[] lines, string key) => Values(lines, key).Single();

    private static string[] Values(string[] lines, string key) =>
        lines.Select(line => line.Trim())
            .Where(line => line.StartsWith(key + ":", StringComparison.Ordinal))
            .Select(line => line[(key.Length + 1)..].Trim())
            .ToArray();
}
