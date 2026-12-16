using Accounts.Api;
using BuildingBlocks.Hosting;
using BuildingBlocks.Messaging;
using ForumReports.BrokerTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moderation.Api;
using Posts.Api;
using Reports.Api;
using Wolverine.Runtime;

namespace ForumReports.Tests;

public class MigrationTests
{
    [Fact]
    public async Task Schema_check_is_read_only_and_explicit_setup_prepares_both_stores_without_a_broker()
    {
        var connection = TestPostgres.NewDatabase("setup");
        try
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration["RabbitMq:Port"] = "1";
            builder.Services.AddMessaging<AccountsDbContext>(builder.Configuration, connection, "accounts",
                typeof(BlockUserOnThresholdReached));
            using var host = builder.Build();
            var services = host.Services;
            await Assert.ThrowsAsync<InvalidOperationException>(services.RequireCurrentSchemaAsync<AccountsDbContext>);
            await using var db = TestDatabase.Create("accounts", connection);
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());

            Assert.Equal(0, await host.RunServiceAsync<AccountsDbContext>(["migrate"]));
            Assert.Equal(0, await host.RunServiceAsync<AccountsDbContext>(["migrate"]));
            await services.RequireCurrentSchemaAsync<AccountsDbContext>();
            await services.GetRequiredService<IWolverineRuntime>().Storage.Admin.AssertStorageProvisionedAsync(default);
            Assert.False(await db.Set<Accounts.Core.User>().AnyAsync());
        }
        finally
        {
            await TestPostgres.DropAsync(connection);
        }
    }

    [Theory]
    [InlineData("accounts")]
    [InlineData("posts")]
    [InlineData("reports")]
    [InlineData("moderation")]
    public async Task Empty_database_migrates_to_current_model_and_restart_is_current(string service)
    {
        var connection = TestPostgres.NewDatabase(service);
        try
        {
            await using (var db = TestDatabase.Create(service, connection))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
                var migrations = db.Database.GetMigrations().ToArray();
                Assert.NotEmpty(migrations);
                Assert.Equal(migrations, await db.Database.GetAppliedMigrationsAsync());
            }

            await using var restarted = TestDatabase.Create(service, connection);
            await restarted.Database.MigrateAsync();
            Assert.Empty(await restarted.Database.GetPendingMigrationsAsync());
            Assert.False(restarted.Database.HasPendingModelChanges());
        }
        finally
        {
            await TestPostgres.DropAsync(connection);
        }
    }
}

internal static class TestDatabase
{
    public static DbContext Create(string service, string connection) => service switch
    {
        "accounts" => new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(connection).Options),
        "posts" => new PostsDbContext(new DbContextOptionsBuilder<PostsDbContext>().UseNpgsql(connection).Options),
        "reports" => new ReportsDbContext(new DbContextOptionsBuilder<ReportsDbContext>().UseNpgsql(connection).Options),
        _ => new ModerationDbContext(new DbContextOptionsBuilder<ModerationDbContext>().UseNpgsql(connection).Options),
    };
}
