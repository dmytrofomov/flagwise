using Accounts.Api;
using BuildingBlocks.Messaging;
using ForumReports.BrokerTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;

namespace ForumReports.Tests;

/// <summary>
/// ADR 0008: EF traffic may go through a transaction-pooling PgBouncer, so Wolverine's session-level
/// advisory locks must live only on the separate, direct durability connection.
/// </summary>
public class ConnectionSplitTests
{
    [Fact]
    public void Durability_connection_falls_back_to_the_ef_connection()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal("ef", MessagingExtensions.DurabilityConnection(empty, "ef"));

        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Durability"] = "direct" })
            .Build();
        Assert.Equal("direct", MessagingExtensions.DurabilityConnection(configured, "ef"));
    }

    [Fact]
    public async Task Advisory_locks_are_held_only_on_the_durability_connection()
    {
        // The deployed setting: a closed connection keeps its session, so Wolverine must release its own locks.
        var durability = new NpgsqlConnectionStringBuilder(TestPostgres.NewDatabase("accounts")) { NoResetOnClose = true }.ConnectionString;
        var owner = new NpgsqlConnectionStringBuilder(durability).Username!;
        // Wolverine renames its lock connection, so the EF side is told apart by a login role of its own.
        var efRole = $"ef_{Guid.NewGuid():N}"[..24];
        var ef = new NpgsqlConnectionStringBuilder(durability) { Username = efRole, Password = efRole }.ConnectionString;
        try
        {
            var setupBuilder = Host.CreateApplicationBuilder();
            setupBuilder.Services.AddMessaging<AccountsDbContext>(setupBuilder.Configuration, durability, "accounts");
            using (var setup = setupBuilder.Build())
            {
                await setup.Services.MigrateAsync<AccountsDbContext>();
            }
            // Membership inherits the owner's table privileges without its superuser attribute.
            await AdminAsync($"CREATE ROLE \"{efRole}\" LOGIN PASSWORD '{efRole}' IN ROLE \"{owner}\"");

            var database = new NpgsqlConnectionStringBuilder(durability).Database!;
            await using (var replica = new Replica(ef, durability))
            {
                using var client = replica.CreateClient();
                (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();

                // Leadership election runs on a timer after startup, so the lock can take a while to appear.
                string[] holders = [];
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while ((holders = await AdvisoryLockHoldersAsync(database)).Length == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(250);
                Assert.NotEmpty(holders);
                Assert.All(holders, role => Assert.Equal(owner, role));
            }

            // This process still pools the sessions. A lock left on one would block every other node.
            Assert.Empty(await AdvisoryLockHoldersAsync(database));
        }
        finally
        {
            await TestPostgres.DropAsync(durability);
            await AdminAsync($"DROP ROLE IF EXISTS \"{efRole}\"");
        }
    }

    private static async Task AdminAsync(string statement)
    {
        await using var admin = await OpenAdminAsync();
        await using var command = new NpgsqlCommand(statement, admin);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var server = TestPostgres.Server();
        server.Database = "postgres";
        server.Pooling = false;
        var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<string[]> AdvisoryLockHoldersAsync(string database)
    {
        await using var admin = await OpenAdminAsync();
        await using var query = new NpgsqlCommand("""
            SELECT DISTINCT a.usename
            FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
            WHERE l.locktype = 'advisory' AND a.datname = @database
            """, admin);
        query.Parameters.AddWithValue("database", database);
        var roles = new List<string>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            roles.Add(reader.GetString(0));
        return [.. roles];
    }

    private sealed class Replica(string ef, string durability) : WebApplicationFactory<AccountsApiMarker>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:Db", ef);
            builder.UseSetting("ConnectionStrings:Durability", durability);
            builder.UseSetting("Messaging:Transport", "InMemory");
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
            builder.ConfigureTestServices(services => services.ConfigureWolverine(options =>
            {
                foreach (var type in ForumTopology.PublishedBy("accounts"))
                    options.Discovery.IncludeType(typeof(ReplicaStartupTests.Sink<>).MakeGenericType(type));
            }));
        }
    }
}
