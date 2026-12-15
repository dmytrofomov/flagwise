using Npgsql;

namespace ForumReports.BrokerTests;

/// <summary>Each test owns disposable databases on the server selected by Postgres__ConnectionString.</summary>
internal static class TestPostgres
{
    public const string DefaultServer = "Host=127.0.0.1;Port=5432;Username=forum;Password=forum-local-dev";

    public static NpgsqlConnectionStringBuilder Server(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        return new NpgsqlConnectionStringBuilder(environment("Postgres__ConnectionString") ?? DefaultServer);
    }

    /// <summary>A connection string for a database that does not exist yet.</summary>
    public static string NewDatabase(string service)
    {
        var builder = Server();
        builder.Database = $"test_{service}_{Guid.NewGuid():N}";
        // No pool: dozens of short-lived databases would each keep idle connections open.
        builder.Pooling = false;
        return builder.ConnectionString;
    }

    /// <summary>
    /// The same database through the transaction-pooling PgBouncer named by Postgres__PooledConnectionString,
    /// or null when none is configured (ADR 0008).
    /// </summary>
    public static string? Pooled(string direct, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        if (environment("Postgres__PooledConnectionString") is not { Length: > 0 } pooler) return null;
        var builder = new NpgsqlConnectionStringBuilder(pooler)
        {
            Database = new NpgsqlConnectionStringBuilder(direct).Database,
            NoResetOnClose = true,
            MaxAutoPrepare = 100,
            AutoPrepareMinUsages = 2,
        };
        return builder.ConnectionString;
    }

    public static async Task DropAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var database = builder.Database!;
        builder.Database = "postgres";
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        // The name is generated above, never user input; FORCE ends a session the host left behind.
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }
}
