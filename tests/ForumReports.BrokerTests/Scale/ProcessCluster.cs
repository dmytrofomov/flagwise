using System.Net;
using BuildingBlocks.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace ForumReports.BrokerTests.Scale;

internal sealed class ProcessCluster : IAsyncDisposable
{
    private readonly WebApplication _model;
    private readonly List<ApiProcess> _processes = [];
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public RabbitMqOptions Broker { get; } = BrokerTestSettings.Create();
    public Dictionary<string, string> Databases { get; } = new[] { "Accounts", "Posts", "Reports", "Moderation" }
        .ToDictionary(name => name, name => TestPostgres.NewDatabase(name.ToLowerInvariant()));

    public ProcessCluster()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _model = builder.Build();
        _model.MapPost("/chat/completions", async (CancellationToken ct) =>
        {
            Interlocked.Increment(ref _calls);
            await _release.Task.WaitAsync(ct);
            const string content = """{"verdict":"valid","ruleId":"R1","explanation":"Repeated link."}""";
            return new { choices = new[] { new { message = new { content } } } };
        });
    }

    public void ReleaseModel() => _release.TrySetResult();

    public async Task InitializeAsync(CancellationToken ct)
    {
        await _model.StartAsync(ct);
        await Task.WhenAll(Databases.Keys.Select(async name =>
        {
            await using var job = new ApiProcess(name, Databases[name], Broker, _model.Urls.Single(), migrate: true);
            await job.WaitAsync(ct);
        }));
    }

    public async Task<Replicas> StartAsync(CancellationToken ct)
    {
        ApiProcess Launch(string name)
        {
            var process = new ApiProcess(name, Databases[name], Broker, _model.Urls.Single(), migrate: false);
            _processes.Add(process);
            return process;
        }

        var replicas = new Replicas(Launch("Accounts"), Launch("Posts"), Launch("Reports"), Launch("Moderation"));
        await Task.WhenAll(replicas.All.Select(p => p.WaitAsync(ct)));
        return replicas;
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseModel();
        await Task.WhenAll(_processes.Select(p => p.DisposeAsync().AsTask()));
        await _model.DisposeAsync();
        try
        {
            var factory = new ConnectionFactory();
            Broker.Configure(factory);
            await using var connection = await factory.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            foreach (var name in ForumTopology.Subscriptions.Keys)
                await channel.QueueDeleteAsync(ForumTopology.Queue(name, Broker.QueuePrefix), false, false);
        }
        finally
        {
            await Task.WhenAll(Databases.Values.Select(TestPostgres.DropAsync));
        }
    }
}

internal record Replicas(ApiProcess Accounts, ApiProcess Posts, ApiProcess Reports, ApiProcess Moderation)
{
    public ApiProcess[] All => [Accounts, Posts, Reports, Moderation];
}
