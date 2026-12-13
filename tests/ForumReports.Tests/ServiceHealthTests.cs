using System.Net;
using BuildingBlocks.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForumReports.Tests;

public class ServiceHealthTests
{
    [Fact]
    public async Task All_hosts_are_ready_until_their_own_schema_falls_behind()
    {
        await using var forum = new ForumSystem();
        foreach (var client in new[] { forum.Accounts, forum.Posts, forum.Reports, forum.Moderation })
        {
            await Expect(client, "/health/live", HttpStatusCode.OK);
            await Expect(client, "/health/startup", HttpStatusCode.OK);
            await Expect(client, "/health/ready", HttpStatusCode.OK);
        }

        await forum.WithPostsDbAsync(async db =>
        {
            await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
            return true;
        });
        await Expect(forum.Posts, "/health/ready", HttpStatusCode.ServiceUnavailable);
        await Expect(forum.Posts, "/health/live", HttpStatusCode.OK);
        await Expect(forum.Posts, "/health/startup", HttpStatusCode.OK);
        await Expect(forum.Accounts, "/health/ready", HttpStatusCode.OK);
    }

    [Fact]
    public async Task Startup_and_shutdown_gate_new_work_but_allow_in_flight_requests_to_finish()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var gate = new StartupGate();
        builder.Services.AddSingleton<IHostedService>(gate);
        builder.Services.AddHealthChecks();
        await using var app = builder.Build();
        app.MapServiceHealth("test");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/work", async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return "finished";
        });

        var startup = app.StartAsync();
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var client = app.GetTestClient();
        await Expect(client, "/health/startup", HttpStatusCode.ServiceUnavailable);
        await Expect(client, "/health/ready", HttpStatusCode.ServiceUnavailable);
        await Expect(client, "/health/live", HttpStatusCode.OK);
        await Expect(client, "/work", HttpStatusCode.ServiceUnavailable);
        gate.Release.SetResult();
        await startup;
        await Expect(client, "/health/ready", HttpStatusCode.OK);

        var request = client.GetStringAsync("/work");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.Lifetime.StopApplication();
        await Expect(client, "/health/ready", HttpStatusCode.ServiceUnavailable);
        await Expect(client, "/health/live", HttpStatusCode.OK);
        await Expect(client, "/work", HttpStatusCode.ServiceUnavailable);
        release.SetResult();
        Assert.Equal("finished", await request);
        await app.StopAsync();
    }

    private static async Task Expect(HttpClient client, string path, HttpStatusCode status)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(status, response.StatusCode);
        if (path.StartsWith("/health", StringComparison.Ordinal))
            Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private sealed class StartupGate : IHostedLifecycleService
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartedAsync(CancellationToken ct)
        {
            Entered.SetResult();
            return Release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        public Task StartingAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
