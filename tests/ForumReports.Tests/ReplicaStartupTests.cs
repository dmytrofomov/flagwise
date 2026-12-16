using Accounts.Api;
using BuildingBlocks.Messaging;
using ForumReports.BrokerTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Hosting;
using Moderation.Api;
using Posts.Api;
using Reports.Api;
using Wolverine;

namespace ForumReports.Tests;

public class ReplicaStartupTests
{
    [Fact]
    public Task Accounts() => CheckAsync<AccountsApiMarker, AccountsDbContext>("accounts");

    [Fact]
    public Task Posts() => CheckAsync<PostsApiMarker, PostsDbContext>("posts");

    [Fact]
    public Task Reports() => CheckAsync<ReportsApiMarker, ReportsDbContext>("reports");

    [Fact]
    public Task Moderation() => CheckAsync<ModerationApiMarker, ModerationDbContext>("moderation");

    private static async Task CheckAsync<TMarker, TDb>(string service)
        where TMarker : class where TDb : DbContext
    {
        var connection = TestPostgres.NewDatabase(service);
        try
        {
            await using var db = TestDatabase.Create(service, connection);
            await db.GetService<IRelationalDatabaseCreator>().CreateAsync();
            await StartPairAsync<TMarker>(connection, service, expectReady: false);
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());

            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddMessaging<TDb>(builder.Configuration, connection, service);
            using var setup = builder.Build();
            await setup.Services.MigrateAsync<TDb>();
            if (service is "reports" or "moderation")
            {
                await using var replica = new Replica<TMarker>(connection, service);
                var settings = service == "reports"
                    ? new[] { "Reporting:BlockThreshold", "Reporting:RedriveIntervalSeconds", "Reporting:QueueCapacity" }
                    : new[] { "Moderation:Model:TimeoutSeconds", "Moderation:Model:BaseUrl" };
                foreach (var key in settings)
                {
                    await using var invalid = replica.WithWebHostBuilder(b => b.UseSetting(key, "0"));
                    Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => invalid.CreateClient());
                }
            }
            await StartPairAsync<TMarker>(connection, service, expectReady: true);
            Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            await TestPostgres.DropAsync(connection);
        }
    }

    private static async Task StartPairAsync<T>(string connection, string service, bool expectReady) where T : class
    {
        await using var first = new Replica<T>(connection, service);
        await using var second = new Replica<T>(connection, service);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = Task.WhenAll(StartAsync(first), StartAsync(second));
        start.SetResult();
        await pair.WaitAsync(TimeSpan.FromSeconds(45));

        async Task StartAsync(Replica<T> replica)
        {
            await start.Task;
            if (!expectReady)
            {
                var error = Assert.Throws<InvalidOperationException>(() => replica.CreateClient());
                Assert.Contains("Pending migrations", error.Message);
                return;
            }

            using var client = replica.CreateClient();
            using var response = await client.GetAsync("/health/ready");
            response.EnsureSuccessStatusCode();
        }
    }

    private sealed class Replica<T>(string connection, string service) : WebApplicationFactory<T> where T : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:Db", connection);
            builder.UseSetting("Messaging:Transport", "InMemory");
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
            builder.UseSetting("Moderation:Model:BaseUrl", "");
            builder.ConfigureTestServices(services => services.ConfigureWolverine(options =>
            {
                foreach (var type in ForumTopology.PublishedBy(service))
                    options.Discovery.IncludeType(typeof(Sink<>).MakeGenericType(type));
            }));
        }
    }

    public static class Sink<T> where T : class
    {
        public static void Handle(T message) => throw new InvalidOperationException("Unexpected startup event.");
    }
}
