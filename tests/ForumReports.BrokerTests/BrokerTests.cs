using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Accounts.Api;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Reports.Api;
using Reports.Core;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace ForumReports.BrokerTests;

// Every instance has its own queue prefix, service databases and Wolverine stores.
public sealed partial class BrokerTests : IAsyncLifetime
{
    private readonly RabbitMqOptions _options = BrokerTestSettings.Create();
    private readonly string _accounts = TestPostgres.NewDatabase("broker_accounts");
    private readonly string _reports = TestPostgres.NewDatabase("broker_reports");
    private string? _moderation;
    private readonly List<IHost> _hosts = [];
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(45));
    private CancellationToken Ct => _deadline.Token;
    private IConnection _connection = null!;
    private IChannel _channel = null!;
    private string Queue(string service) => ForumTopology.Queue(service, _options.QueuePrefix);

    public async Task InitializeAsync()
    {
        var factory = new ConnectionFactory();
        _options.Configure(factory);
        _connection = await factory.CreateConnectionAsync(Ct);
        _channel = await _connection.CreateChannelAsync(cancellationToken: Ct);
    }

    private IHost BuildHost<T>(string service, string connection, bool solo, params Type[] handlers)
        where T : DbContext
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration["RabbitMq:Host"] = _options.Host;
        builder.Configuration["RabbitMq:Port"] = _options.Port.ToString();
        builder.Configuration["RabbitMq:User"] = _options.User;
        builder.Configuration["RabbitMq:Password"] = _options.Password;
        builder.Configuration["RabbitMq:QueuePrefix"] = _options.QueuePrefix;
        // Short delays with the production shape: two inline retries, then three scheduled ones.
        foreach (var (kind, count, delay) in new[] { ("Inline", 2, "00:00:00.01"), ("Transient", 3, "00:00:00.2"), ("NotReady", 3, "00:00:00.2") })
            for (var i = 0; i < count; i++)
                builder.Configuration[$"Messaging:Retry:{kind}:{i}"] = delay;
        builder.Services.AddSingleton(new Probe());
        builder.Services.AddMessaging<T>(builder.Configuration, connection, service, handlers);
        if (typeof(T) == typeof(ReportsDbContext)) builder.Services.AddScoped<ReportReconciler>();
        if (solo)
        {
            builder.Services.ConfigureWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.OrphanedMessageSweepPollingTime = TimeSpan.FromMilliseconds(250);
                opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(100);
            });
        }
        var host = builder.Build();
        _hosts.Add(host);
        return host;
    }

    private async Task<IHost> StartAsync<T>(string service, string connection, params Type[] handlers)
        where T : DbContext
    {
        var host = BuildHost<T>(service, connection, true, handlers);
        await host.Services.MigrateAsync<T>(Ct);
        await host.StartAsync(Ct);
        return host;
    }

    private Task<IHost> AccountsAsync() =>
        StartAsync<AccountsDbContext>("accounts", _accounts, typeof(BlockUserOnThresholdReached));

    private Task<IHost> ReportsAsync() =>
        StartAsync<ReportsDbContext>("reports", _reports, typeof(RememberBlockedUser), typeof(RememberUser));

    private async Task ThresholdAsync(IHost reports, Guid id)
    {
        await using var scope = reports.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<ReportsDbContext>>();
        await outbox.PublishAsync(new UserReportThresholdReached(id, 5) { TraceParent = Activity.Current?.Id });
        await outbox.SaveChangesAndFlushMessagesAsync(Ct);
    }

    private static IWolverineRuntime Runtime(IHost host) => host.Services.GetRequiredService<IWolverineRuntime>();

    [Fact]
    public async Task Readiness_uses_the_connected_Wolverine_transport()
    {
        var accounts = await AccountsAsync();
        var health = accounts.Services.GetRequiredService<HealthCheckService>();
        var report = await health.CheckHealthAsync(Ct);
        Assert.Equal(HealthStatus.Healthy, report.Entries["rabbitmq"].Status);
        Assert.Equal(HealthStatus.Healthy, report.Entries["postgres"].Status);
    }

    [Fact]
    public async Task Two_seeders_create_seven_accounts_and_publish_once_to_each_queue()
    {
        var first = BuildHost<AccountsDbContext>("accounts", _accounts, false, typeof(BlockUserOnThresholdReached));
        var second = BuildHost<AccountsDbContext>("accounts", _accounts, false, typeof(BlockUserOnThresholdReached));
        await first.Services.MigrateAsync<AccountsDbContext>(Ct);
        await Task.WhenAll(first.StartAsync(Ct), second.StartAsync(Ct));
        await Task.WhenAll(AccountsSeed.InsertAsync(first.Services, Ct), AccountsSeed.InsertAsync(second.Services, Ct));
        await AccountsSeed.InsertAsync(first.Services, Ct);

        await using var scope = first.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(7, await db.Users.CountAsync(Ct));
        var ids = await db.Users.Select(u => u.Id).ToArrayAsync(Ct);
        foreach (var target in new[] { "posts", "reports" })
            await VerifyQueueAsync<UserCreated>(target, ids, message => message.UserId);
    }

    [Fact]
    public async Task Two_replicas_retry_each_unanswered_record_once_per_interval_after_upgrade()
    {
        var first = BuildHost<ReportsDbContext>("reports", _reports, false, typeof(RememberUser), typeof(RememberBlockedUser));
        var second = BuildHost<ReportsDbContext>("reports", _reports, false, typeof(RememberUser), typeof(RememberBlockedUser));
        await using var scope = first.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportsDbContext>();
        await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().First(), Ct);
        var stale = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < 2; i++)
        {
            db.Reports.Add(new Report
            {
                Id = Guid.NewGuid(), ReporterId = Guid.NewGuid(), ReportedUserId = Guid.NewGuid(),
                PostId = Guid.NewGuid(), Reason = "spam", CreatedAtUtc = stale, Status = ReportStatus.Pending
            });
            db.ReportedUserCounters.Add(new ReportedUserCounter
            {
                UserId = Guid.NewGuid(), DistinctReporters = 5, ThresholdAnnouncedAtUtc = stale
            });
        }
        await db.SaveChangesAsync(Ct);
        await first.Services.MigrateAsync<ReportsDbContext>(Ct);
        await Task.WhenAll(first.StartAsync(Ct), second.StartAsync(Ct));

        var redrives = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "reports.redrives") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "kind" && tag.Value is string kind)
                    redrives.AddOrUpdate(kind, count, (_, current) => current + count);
        });
        listener.Start();
        await using (var failed = first.Services.CreateAsyncScope())
        {
            var store = failed.ServiceProvider.GetRequiredService<ReportsDbContext>();
            store.SavingChanges += (_, _) => throw new InvalidOperationException("Injected outbox failure");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => failed.ServiceProvider.GetRequiredService<ReportReconciler>().RunAsync(Ct));
            Assert.Equal("Injected outbox failure", error.Message);
        }
        Assert.Empty(redrives);
        Assert.Empty(await Runtime(first).Storage.Admin.AllOutgoingAsync());
        await CheckIntervalAsync();
        await db.Reports.ExecuteUpdateAsync(s => s.SetProperty(r => r.LastSubmittedAtUtc, stale), Ct);
        await db.ReportedUserCounters.ExecuteUpdateAsync(s => s.SetProperty(c => c.ThresholdAnnouncedAtUtc, stale), Ct);
        await CheckIntervalAsync();
        Assert.Equal(4, redrives["submission"]);
        Assert.Equal(4, redrives["threshold"]);

        async Task CheckIntervalAsync()
        {
            Assert.Equal(4, (await Task.WhenAll(RunAsync(first), RunAsync(second))).Sum());
            Assert.Equal(0, (await Task.WhenAll(RunAsync(first), RunAsync(second))).Sum());
            var queue = Queue("moderation");
            await EventuallyAsync(async () => await _channel.MessageCountAsync(queue, Ct) > 0);
            var delivery = await _channel.BasicGetAsync(queue, true, Ct);
            var requests = JsonSerializer.Deserialize<AssessmentsRequested>(delivery!.Body.Span)!.Requests;
            Assert.Equal((await db.Reports.Select(r => r.Id).ToArrayAsync(Ct)).Order(), requests.Select(r => r.ReportId).Order());
            Assert.Equal(0u, await _channel.MessageCountAsync(queue, Ct));
            await VerifyQueueAsync<UserReportThresholdReached>("accounts",
                await db.ReportedUserCounters.Select(c => c.UserId).ToArrayAsync(Ct), message => message.UserId);
        }

        async Task<int> RunAsync(IHost host)
        {
            await using var pass = host.Services.CreateAsyncScope();
            return await pass.ServiceProvider.GetRequiredService<ReportReconciler>().RunAsync(Ct);
        }
    }

    private async Task VerifyQueueAsync<T>(string target, Guid[] expected, Func<T, Guid> key)
    {
        var queue = Queue(target);
        await EventuallyAsync(async () => await _channel.MessageCountAsync(queue, Ct) >= expected.Length);
        var actual = new List<Guid>();
        while (await _channel.BasicGetAsync(queue, true, Ct) is { } delivery)
            actual.Add(key(JsonSerializer.Deserialize<T>(delivery.Body.Span)!));
        Assert.Equal(expected.Order(), actual.Order());
    }

    [Fact]
    public async Task Publisher_provisions_both_durable_subscriptions_before_consumers_start()
    {
        var accounts = await AccountsAsync();
        await using var scope = accounts.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var id = Guid.NewGuid();
        await outbox.PublishAsync(new UserCreated(id));
        await outbox.SaveChangesAndFlushMessagesAsync(Ct);

        foreach (var target in new[] { "posts", "reports" })
            await EventuallyAsync(async () => await _channel.MessageCountAsync(Queue(target), Ct) == 1);

        var reports = await ReportsAsync();
        await using var reader = reports.Services.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<ReportsDbContext>();
        await EventuallyAsync(() => db.KnownUsers.AnyAsync(u => u.UserId == id, Ct));
        var copy = await _channel.BasicGetAsync(Queue("posts"), true, Ct);
        Assert.NotNull(copy);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new UserCreated(id)),
            System.Text.Encoding.UTF8.GetString(copy.Body.Span));
    }

    [Fact]
    public async Task Inbox_deduplicates_a_redelivered_envelope()
    {
        var reports = await ReportsAsync();
        await ThresholdAsync(reports, Guid.NewGuid());
        var queue = Queue("accounts");
        await EventuallyAsync(async () => await _channel.MessageCountAsync(queue, Ct) == 1);
        var original = await _channel.BasicGetAsync(queue, false, Ct);
        Assert.NotNull(original);
        await _channel.BasicNackAsync(original.DeliveryTag, false, true, Ct);
        await _channel.BasicPublishAsync("", queue, true, new BasicProperties(original.BasicProperties),
            original.Body, Ct);
        await EventuallyAsync(async () => await _channel.MessageCountAsync(queue, Ct) == 2);

        var accounts = await StartAsync<AccountsDbContext>("accounts", _accounts, typeof(CountingHandler));
        var probe = accounts.Services.GetRequiredService<Probe>();
        await EventuallyAsync(async () => (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).Handled == 1
            && await _channel.MessageCountAsync(queue, Ct) == 0);
        await StopAsync(accounts);
        Assert.Equal(1, probe.Attempts);
    }

    public static class CountingHandler
    {
        public static void Handle(UserReportThresholdReached message, Probe probe) =>
            Interlocked.Increment(ref probe.Attempts);
    }

    [Fact]
    public async Task Repeated_thresholds_in_distinct_envelopes_block_once_and_republish_the_block()
    {
        var received = new TaskCompletionSource<ActivityTraceId>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Flagwise" or "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "account.block") received.TrySetResult(activity.TraceId);
            }
        };
        ActivitySource.AddActivityListener(listener);
        var accounts = await AccountsAsync();
        var reports = await ReportsAsync();
        var id = Guid.NewGuid();
        await using var scope = accounts.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        db.Users.Add(new() { Id = id, UserName = "author" });
        await db.SaveChangesAsync(Ct);
        using var trace = new Activity("test.threshold").Start();
        await ThresholdAsync(reports, id);
        // Separate batches: the second request must find the user already blocked.
        await EventuallyAsync(async () => (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).Handled >= 1);
        await ThresholdAsync(reports, id);
        Assert.Equal(trace.TraceId, await received.Task.WaitAsync(Ct));
        await EventuallyAsync(async () => (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).Handled >= 2);
        Assert.True(await db.Users.AnyAsync(u => u.Id == id && u.IsBlocked, Ct));
        await using var reader = reports.Services.CreateAsyncScope();
        var projection = reader.ServiceProvider.GetRequiredService<ReportsDbContext>();
        await EventuallyAsync(() => projection.BlockedUsers.AnyAsync(b => b.UserId == id, Ct));
        // ADR 0009: a repeated threshold for a blocked user republishes the block with the original time.
        Assert.Equal(2u, await _channel.MessageCountAsync(Queue("posts"), Ct));
    }

    [Fact]
    public async Task Contradictory_verdicts_dead_letter_the_envelope_but_commit_other_reports()
    {
        var reports = await StartAsync<ReportsDbContext>("reports", _reports, typeof(ApplyAssessments));
        await using var scope = reports.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportsDbContext>();
        var author = Guid.NewGuid();
        var conflict = Guid.NewGuid();
        var good = Guid.NewGuid();
        foreach (var id in new[] { conflict, good })
            db.Reports.Add(new Report
            {
                Id = id,
                ReporterId = Guid.NewGuid(),
                ReportedUserId = author,
                PostId = Guid.NewGuid(),
                Reason = "spam",
                Status = ReportStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync(Ct);

        _moderation = TestPostgres.NewDatabase("broker_moderation");
        var sender = await StartAsync<Moderation.Api.ModerationDbContext>("moderation", _moderation);
        await using var source = sender.Services.CreateAsyncScope();
        var outbox = source.ServiceProvider.GetRequiredService<IDbContextOutbox<Moderation.Api.ModerationDbContext>>();
        var verdict = new ReportAssessed(conflict, author, "valid", "R1", "test", "fake", "1");
        await outbox.PublishAsync(new ReportsAssessed([verdict, verdict with { Verdict = "rejected" }, verdict with { ReportId = good }]));
        await outbox.SaveChangesAndFlushMessagesAsync(Ct);

        await EventuallyAsync(async () => (await Runtime(reports).Storage.Admin.FetchCountsAsync()).DeadLetter == 1);
        Assert.True(await db.Reports.AnyAsync(r => r.Id == conflict && r.Status == ReportStatus.Pending, Ct));
        Assert.True(await db.Reports.AnyAsync(r => r.Id == good && r.Status == ReportStatus.Valid, Ct));
        Assert.Equal(1, (await db.ReportedUserCounters.SingleAsync(Ct)).DistinctReporters);
    }

    [Fact]
    public async Task One_rejected_message_leaves_its_batch_for_dead_letter_storage_without_repeating_the_others()
    {
        var reports = await ReportsAsync();
        var known = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        // Both wait in the queue before Accounts starts, so they arrive together.
        await ThresholdAsync(reports, unknown);
        await ThresholdAsync(reports, known);
        await EventuallyAsync(async () => await _channel.MessageCountAsync(Queue("accounts"), Ct) == 2);
        var accounts = BuildHost<AccountsDbContext>("accounts", _accounts, true, typeof(BlockUserOnThresholdReached));
        await accounts.Services.MigrateAsync<AccountsDbContext>(Ct);
        await using var scope = accounts.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        db.Users.Add(new() { Id = known, UserName = "author" });
        await db.SaveChangesAsync(Ct);

        await accounts.StartAsync(Ct);

        var storage = Runtime(accounts).Storage.Admin;
        await EventuallyAsync(async () => await storage.FetchCountsAsync() is { Handled: 1, DeadLetter: 1, Incoming: 0 });
        Assert.True(await db.Users.AnyAsync(u => u.Id == known && u.IsBlocked, Ct));
        Assert.Equal(1u, await _channel.MessageCountAsync(Queue("posts"), Ct));
    }

    [Fact]
    public async Task Rollback_discards_the_conditional_write_and_outgoing_envelopes()
    {
        var accounts = await AccountsAsync();
        await using var scope = accounts.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var db = outbox.DbContext;
        var id = Guid.NewGuid();
        db.Users.Add(new() { Id = id, UserName = "author" });
        await db.SaveChangesAsync(Ct);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        Assert.Equal(1, await db.Users.Where(u => !u.IsBlocked).ExecuteUpdateAsync(
            set => set.SetProperty(u => u.IsBlocked, true), Ct));
        await outbox.PublishAsync(new UsersBlocked([new(id, DateTime.UtcNow)]));
        await db.SaveChangesAsync(Ct);
        await tx.RollbackAsync(Ct);
        Assert.False(await db.Users.AnyAsync(u => u.IsBlocked, Ct));
        Assert.Empty(await Runtime(accounts).Storage.Admin.AllOutgoingAsync());
        Assert.Equal(0u, await _channel.MessageCountAsync(Queue("posts"), Ct));
    }

    [Fact]
    public async Task Broker_rejection_keeps_the_outgoing_envelope_until_confirmed()
    {
        var host = await AccountsAsync();
        var queue = Queue("posts");
        await FillQueueAsync(queue);

        await using var scope = host.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var id = Guid.NewGuid();
        await outbox.PublishAsync(new UserCreated(id));
        await outbox.SaveChangesAndFlushMessagesAsync(Ct);
        var storage = Runtime(host).Storage.Admin;
        await EventuallyAsync(async () => await _channel.MessageCountAsync(Queue("reports"), Ct) == 1
            && (await storage.FetchCountsAsync()).Outgoing == 1);
        var samples = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "outbox.oldest.age") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => samples.Add(value));
        listener.Start();
        var monitor = ActivatorUtilities.CreateInstance<OutboxMonitor<AccountsDbContext>>(scope.ServiceProvider);
        await monitor.SampleAsync(outbox.DbContext, Ct);
        Assert.True(Assert.Single(samples) > 0);
        Assert.NotNull(await _channel.BasicGetAsync(queue, true, Ct));
        await EventuallyAsync(async () => (await storage.FetchCountsAsync()).Outgoing == 0);
        await monitor.SampleAsync(outbox.DbContext, Ct);
        Assert.Equal(0, samples.Last());
        var delivered = await _channel.BasicGetAsync(queue, true, Ct);
        Assert.NotNull(delivered);
        Assert.Contains(id.ToString(), System.Text.Encoding.UTF8.GetString(delivered.Body.Span));
    }

    private async Task FillQueueAsync(string queue)
    {
        // Only this test's unconsumed queue is constrained.
        await _channel.QueueDeleteAsync(queue, cancellationToken: Ct);
        await _channel.QueueDeclareAsync(queue, true, false, false, new Dictionary<string, object?>
        {
            ["x-max-length"] = 1,
            ["x-overflow"] = "reject-publish"
        }, cancellationToken: Ct);
        await using var fill = await _connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        await fill.BasicPublishAsync("", queue, true, new BasicProperties { Persistent = true }, "full"u8.ToArray(), Ct);
    }

    [Fact]
    public async Task Restart_recovers_a_committed_outbox_before_flush()
    {
        var accounts = await AccountsAsync();
        await using (var scope = accounts.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
            await using var tx = await outbox.DbContext.Database.BeginTransactionAsync(Ct);
            await outbox.PublishAsync(new UserCreated(Guid.NewGuid()));
            await outbox.DbContext.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
            Assert.Equal(2, (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).Outgoing);
        }
        await StopAsync(accounts);
        var restarted = await AccountsAsync();
        await EventuallyAsync(async () => await _channel.MessageCountAsync(Queue("posts"), Ct) == 1);
        await EventuallyAsync(async () => (await Runtime(restarted).Storage.Admin.FetchCountsAsync()).Outgoing == 0);
        Assert.Equal(1u, await _channel.MessageCountAsync(Queue("reports"), Ct));
    }

    public enum Failure { Unknown, Transient, NotReady, Rejected }

    public sealed class Probe
    {
        public int Attempts;
        public int Failures;
        public Failure Kind;
        public Guid? Poison;
    }

    public static class FailingHandler
    {
        public static void Handle(UserReportThresholdReached message, Probe probe)
        {
            if (Interlocked.Increment(ref probe.Attempts) > probe.Failures && probe.Poison != message.UserId) return;
            throw probe.Kind switch
            {
                Failure.Transient => new Npgsql.PostgresException("injected", "FATAL", "FATAL", Npgsql.PostgresErrorCodes.AdminShutdown),
                Failure.NotReady => new ProjectionNotReadyException("accounts.users"),
                Failure.Rejected => new MessageRejectedException("Injected rejection"),
                _ => new InvalidOperationException("Injected failure"),
            };
        }
    }

    // Attempts follow the configured shape: unknown 1 + 2 inline; transient 1 + 2 inline + 3 scheduled;
    // not ready 1 + 3 scheduled; rejected once. A message that recovers before the last slot is handled.
    [Theory]
    [InlineData(Failure.Unknown, 2, 3, false)]
    [InlineData(Failure.Unknown, int.MaxValue, 3, true)]
    [InlineData(Failure.Transient, 5, 6, false)]
    [InlineData(Failure.Transient, int.MaxValue, 6, true)]
    [InlineData(Failure.NotReady, 3, 4, false)]
    [InlineData(Failure.NotReady, int.MaxValue, 4, true)]
    [InlineData(Failure.Rejected, int.MaxValue, 1, true)]
    public async Task Failure_kind_decides_retries_before_handling_or_durable_dead_letter(
        Failure kind, int failures, int attempts, bool deadLettered)
    {
        var accounts = await StartAsync<AccountsDbContext>("accounts", _accounts, typeof(FailingHandler));
        var probe = accounts.Services.GetRequiredService<Probe>();
        probe.Kind = kind;
        probe.Failures = failures;
        var reports = await ReportsAsync();
        var id = Guid.NewGuid();
        if (deadLettered) probe.Poison = id;
        await ThresholdAsync(reports, id);
        await EventuallyAsync(async () =>
        {
            var counts = await Runtime(accounts).Storage.Admin.FetchCountsAsync();
            return deadLettered ? counts.DeadLetter == 1 : counts.Handled == 1;
        });
        Assert.Equal(attempts, probe.Attempts);
        if (deadLettered)
        {
            // The listener keeps working after isolating the message.
            probe.Failures = 0;
            await ThresholdAsync(reports, Guid.NewGuid());
            await EventuallyAsync(async () => (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).Handled == 1);
            Assert.Equal(attempts + 1, probe.Attempts);
        }
        Assert.Equal(deadLettered ? 1 : 0, (await Runtime(accounts).Storage.Admin.FetchCountsAsync()).DeadLetter);
    }

    private async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        while (!await condition()) await Task.Delay(100, Ct);
    }

    private async Task StopAsync(IHost host)
    {
        await host.StopAsync();
        host.Dispose();
        _hosts.Remove(host);
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts.ToArray()) await StopAsync(host);
        foreach (var name in ForumTopology.Subscriptions.Keys)
            await _channel.QueueDeleteAsync(Queue(name), ifUnused: false, ifEmpty: false);
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
        await TestPostgres.DropAsync(_accounts);
        await TestPostgres.DropAsync(_reports);
        if (_moderation is not null) await TestPostgres.DropAsync(_moderation);
        _deadline.Dispose();
    }
}
