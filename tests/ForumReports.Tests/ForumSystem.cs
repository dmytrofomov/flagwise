using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Accounts.Api;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using BuildingBlocks.Web;
using ForumReports.BrokerTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moderation.Api;
using Posts.Api;
using Reports.Api;
using Wolverine;

namespace ForumReports.Tests;

/// <summary>Four HTTP hosts with isolated PostgreSQL databases and Wolverine local queues.</summary>
public sealed class ForumSystem : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string[] _databases =
        [TestPostgres.NewDatabase("accounts"), TestPostgres.NewDatabase("posts"), TestPostgres.NewDatabase("reports"), TestPostgres.NewDatabase("moderation")];
    private readonly ServiceFactory<AccountsApiMarker> _accounts;
    private readonly ServiceFactory<PostsApiMarker> _posts;
    private readonly ServiceFactory<ReportsApiMarker> _reports;
    private ServiceFactory<ModerationApiMarker> _moderation;
    private int _userNumber;

    public ForumSystem(bool requireModeration = false, IPostAssessor? assessor = null, Action<ReportingOptions>? reporting = null)
    {
        _accounts = new(this, _databases[0]);
        _posts = new(this, _databases[1]);
        _reports = new(this, _databases[2], requireModeration, reporting: reporting);
        _moderation = new(this, _databases[3], requireModeration, assessor);

        // CreateClient starts each host, which also subscribes it to the broker.
        Posts = _posts.CreateClient();
        Moderation = _moderation.CreateClient();
        Reports = _reports.CreateClient();
        Accounts = _accounts.CreateClient();
    }

    private readonly ConcurrentQueue<object> _published = new();
    public IEnumerable<T> Published<T>() => _published.OfType<T>();
    private int _inFlight;

    private IServiceProvider Host(string service) => service switch
    {
        "accounts" => _accounts.Services,
        "posts" => _posts.Services,
        "reports" => _reports.Services,
        "moderation" => _moderation.Services,
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    // These arrive in batches; a direct delivery is a batch of one.
    private static object Batched(object message) => message switch
    {
        AssessmentsRequested submitted => new[] { submitted },
        ReportsAssessed assessed => new[] { assessed },
        UserReportThresholdReached reached => new[] { reached },
        UsersBlocked blocked => new[] { blocked },
        _ => message,
    };

    public Task DeliverToModerationAsync(object message) => DeliverAsync("moderation", message);

    public Task DeliverToAccountsAsync(object message) => DeliverAsync("accounts", message);

    public Task DeliverToReportsAsync(object message) => DeliverAsync("reports", message);

    private async Task DeliverAsync(string service, object message)
    {
        await using var scope = Host(service).CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(message);
    }

    public async Task DeliverAsync(object message)
    {
        // Without this check a test could deliver an event that no service receives, and still pass.
        if (!ForumTopology.Subscriptions.Values.Any(types => types.Contains(message.GetType())))
            throw new ArgumentException($"No service subscribes to {message.GetType().Name}.", nameof(message));
        foreach (var (service, types) in ForumTopology.Subscriptions)
        {
            if (!types.Contains(message.GetType())) continue;
            await using var scope = Host(service).CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(Batched(message));
        }
    }

    // Only the test hosts bridge their local queues. Direct replay bypasses this observation point.
    public sealed class Forward<T>(ForumSystem forum) where T : class
    {
        public async Task HandleAsync(T message)
        {
            Interlocked.Increment(ref forum._inFlight);
            try
            {
                forum._published.Enqueue(message);
                if (message is AssessmentsRequested submitted)
                    foreach (var report in submitted.Requests) forum._published.Enqueue(report);
                if (message is UsersBlocked blocked)
                    foreach (var user in blocked.Users) forum._published.Enqueue(user);
                if (message is ReportsAssessed assessed)
                    foreach (var verdict in assessed.Verdicts) forum._published.Enqueue(verdict);
                await forum.DeliverAsync(message);
            }
            finally
            {
                Interlocked.Decrement(ref forum._inFlight);
            }
        }
    }
    public HttpClient Accounts { get; }
    public HttpClient Posts { get; }
    public HttpClient Reports { get; }
    public HttpClient Moderation { get; private set; }

    public CancellationToken ModerationStopping =>
        _moderation.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

    public async Task RestartModerationAsync(IPostAssessor assessor)
    {
        await _moderation.DisposeAsync();
        _moderation = new(this, _databases[3], true, assessor);
        Moderation = _moderation.CreateClient();
    }

    private readonly ConcurrentDictionary<string, Type[]> _subscriptions = new();
    public IEnumerable<Type> Subscriptions(string service) => _subscriptions[service];

    public Task SeedAccountsAsync() => AccountsSeed.InsertAsync(_accounts.Services, CancellationToken.None);

    public async Task<Guid> CreateUserAsync()
    {
        var name = $"user-{Interlocked.Increment(ref _userNumber)}";
        var response = await Accounts.PostAsJsonAsync("/users", new CreateUserRequest(name));
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<UserResponse>())!.Id;
        await EventuallyAsync(async () =>
            await WithPostsDbAsync(db => db.KnownUsers.AnyAsync(u => u.UserId == id)) &&
            await WithReportsDbAsync(db => db.KnownUsers.AnyAsync(u => u.UserId == id)));
        return id;
    }

    public async Task<Guid[]> CreateUsersAsync(int count)
    {
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = await CreateUserAsync();
        }

        return ids;
    }

    public Task<HttpResponseMessage> TryCreatePostAsync(Guid authorId, string content = "hello forum") =>
        SendAsync(Posts, "/posts", authorId, new CreatePostRequest(content));

    /// <summary>Creates a post and waits until the Reports service has learned about it.</summary>
    public async Task<Guid> CreatePostAsync(Guid authorId, string content = "hello forum")
    {
        var response = await TryCreatePostAsync(authorId, content);
        response.EnsureSuccessStatusCode();
        var postId = (await response.Content.ReadFromJsonAsync<PostResponse>())!.Id;

        await EventuallyAsync(() => WithReportsDbAsync(db => db.KnownPosts.AnyAsync(p => p.PostId == postId)));
        return postId;
    }

    public Task<HttpResponseMessage> ReportAsync(Guid? reporterId, Guid postId, string? reason = "spam") =>
        SendAsync(Reports, "/reports", reporterId, new CreateReportRequest(postId, reason));

    public async Task<ReportSummaryResponse> GetReportSummaryAsync(Guid userId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/users/{userId}/reports");
        request.Headers.Add("X-Role", "Support");
        using var response = await Reports.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ReportSummaryResponse>())!;
    }

    public async Task<UserResponse> GetUserAsync(Guid userId) =>
        (await Accounts.GetFromJsonAsync<UserResponse>($"/users/{userId}"))!;

    /// <summary>Waits until the block has reached Accounts and both downstream services.</summary>
    public async Task WaitUntilBlockedEverywhereAsync(Guid userId)
    {
        await EventuallyAsync(async () => (await GetUserAsync(userId)).IsBlocked);
        await EventuallyAsync(() => WithReportsDbAsync(db => db.BlockedUsers.AnyAsync(b => b.UserId == userId)));
        await EventuallyAsync(() => WithPostsDbAsync(db => db.BlockedAuthors.AnyAsync(b => b.UserId == userId)));
    }

    public async Task WaitUntilQuietAsync()
    {
        await EventuallyAsync(async () =>
        {
            var count = _published.Count;
            await Task.Delay(100);
            return count == _published.Count && Volatile.Read(ref _inFlight) == 0;
        });
    }

    public async Task<int> ReconcileAsync()
    {
        await using var scope = _reports.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReportReconciler>().RunAsync(CancellationToken.None);
    }

    public Task<T> WithReportsDbAsync<T>(Func<ReportsDbContext, Task<T>> query) => WithDbAsync(_reports, query);
    public Task<T> WithModerationDbAsync<T>(Func<ModerationDbContext, Task<T>> query) => WithDbAsync(_moderation, query);
    public Task<T> WithAccountsDbAsync<T>(Func<AccountsDbContext, Task<T>> query) => WithDbAsync(_accounts, query);
    public Task<T> WithPostsDbAsync<T>(Func<PostsDbContext, Task<T>> query) => WithDbAsync(_posts, query);

    public static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition was not met within {Timeout.TotalSeconds}s");
            }

            await Task.Delay(50);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _accounts.DisposeAsync();
        await _posts.DisposeAsync();
        await _reports.DisposeAsync();
        await _moderation.DisposeAsync();

        foreach (var database in _databases)
        {
            await TestPostgres.DropAsync(database);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync<TBody>(HttpClient client, string url, Guid? userId, TBody body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (Activity.Current?.Id is string parent) request.Headers.Add("traceparent", parent);
        if (userId is not null)
        {
            request.Headers.Add(CurrentUser.HeaderName, userId.Value.ToString());
        }

        return await client.SendAsync(request);
    }

    private static async Task<T> WithDbAsync<TMarker, TDb, T>(ServiceFactory<TMarker> factory, Func<TDb, Task<T>> query)
        where TMarker : class
        where TDb : DbContext
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TDb>());
    }

    private sealed class ServiceFactory<TMarker>(ForumSystem forum, string connectionString, bool requireModeration = false,
        IPostAssessor? assessor = null, Action<ReportingOptions>? reporting = null)
        : WebApplicationFactory<TMarker> where TMarker : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var service = typeof(TMarker).Assembly.GetName().Name!.Split('.')[0].ToLowerInvariant();
            using (var db = TestDatabase.Create(service, connectionString))
                db.Database.Migrate();

            builder.UseSetting("Messaging:Transport", "InMemory");
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
            builder.UseSetting("ConnectionStrings:Db", connectionString);
            builder.UseSetting("Reporting:RequireModeration", requireModeration.ToString());
            builder.UseSetting("Moderation:Model:BaseUrl", "");
            // Tests call the reconciler themselves; keep the background pass out of the way.
            builder.UseSetting("Reporting:RedriveIntervalSeconds", "3600");
            // Bridge each host's outgoing contracts into the receiving Wolverine pipelines.
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(forum);
                if (reporting is not null) services.PostConfigure(reporting);
                services.ConfigureWolverine(opts =>
                {
                    opts.AutoBuildMessageStorageOnStartup = JasperFx.AutoCreate.CreateOrUpdate;
                    opts.OnHandlersDiscovered(handlers =>
                        forum._subscriptions[service] = handlers.MessageTypes.Select(t => t.GetElementType() ?? t).Distinct().Where(t =>
                            t.Assembly == typeof(UserCreated).Assembly && !ForumTopology.PublishedBy(service).Contains(t)).ToArray());
                    foreach (var type in ForumTopology.PublishedBy(service))
                        opts.Discovery.IncludeType(typeof(Forward<>).MakeGenericType(type));
                });
                if (assessor is not null) services.AddSingleton(assessor);
            });
        }
    }
}
