using System.Net.Http.Json;
using System.Text;
using Accounts.Api;
using BuildingBlocks.Contracts;
using ForumReports.BrokerTests.Scale;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Reports.Api;
using Wolverine.EntityFrameworkCore;

namespace ForumReports.BrokerTests;

public sealed partial class BrokerTests
{
    [Fact]
    public async Task Killed_producer_recovers_unconfirmed_committed_user()
    {
        _deadline.CancelAfter(TimeSpan.FromMinutes(3));
        await using var migrate = new ApiProcess("Accounts", _accounts, _options, "", migrate: true);
        await migrate.WaitAsync(Ct);
        await using var producer = new ApiProcess("Accounts", _accounts, _options, "", migrate: false);
        await producer.WaitAsync(Ct);
        var queue = Queue("posts");
        await FillQueueAsync(queue);
        await using var db = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(_accounts).Options);
        using var response = await producer.Http.PostAsJsonAsync("/users", new { userName = "committed" }, Ct);
        response.EnsureSuccessStatusCode();
        var id = await db.Users.Select(u => u.Id).SingleAsync(Ct);
        Task<int> PendingAsync() => db.Database.SqlQuery<int>(
            $"""SELECT count(*)::int AS "Value" FROM "wolverine"."wolverine_outgoing_envelopes" """).SingleAsync(Ct);
        await db.Database.OpenConnectionAsync(Ct);
        await EventuallyAsync(async () => await _channel.MessageCountAsync(Queue("reports"), Ct) == 1 && await PendingAsync() == 1);
        await producer.StopAsync(crash: true);
        _deadline.CancelAfter(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await PendingAsync());
        await _channel.QueueDeleteAsync(queue, ifEmpty: false, ifUnused: false, cancellationToken: Ct);

        await using var replacement = new ApiProcess("Accounts", _accounts, _options, "", migrate: false);
        await replacement.WaitAsync(Ct);
        await EventuallyAsync(async () => await PendingAsync() == 0 && await _channel.MessageCountAsync(queue, Ct) == 1);
        foreach (var target in new[] { queue, Queue("reports") })
        {
            var delivery = await _channel.BasicGetAsync(target, true, Ct);
            Assert.NotNull(delivery);
            Assert.Contains(id.ToString(), Encoding.UTF8.GetString(delivery.Body.Span));
        }
    }

    [Fact]
    public async Task Killed_consumer_before_durable_inbox_ack_causes_redelivery()
    {
        _deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var migrate = new ApiProcess("Reports", _reports, _options, "", migrate: true);
        await migrate.WaitAsync(Ct);
        await using var consumer = new ApiProcess("Reports", _reports, _options, "", migrate: false);
        await consumer.WaitAsync(Ct);
        await using var db = new ReportsDbContext(new DbContextOptionsBuilder<ReportsDbContext>().UseNpgsql(_reports).Options);
        var accounts = await AccountsAsync();
        await using var scope = accounts.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var id = Guid.NewGuid();
        await using (var tx = await db.Database.BeginTransactionAsync(Ct))
        {
            // Hold the inbox write so the broker delivery remains unacknowledged.
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "wolverine"."wolverine_incoming_envelopes" IN SHARE MODE""", Ct);
            await outbox.PublishAsync(new UserCreated(id));
            await outbox.SaveChangesAndFlushMessagesAsync(Ct);
            await EventuallyAsync(async () =>
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", Ct);
                return await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM "pg_stat_activity" WHERE "datname" = current_database()
                        AND "wait_event_type" = 'Lock' AND "query" ILIKE '%wolverine_incoming_envelopes%'
                        AND pg_backend_pid() = ANY(pg_blocking_pids("pid"))) AS "Value"
                    """).SingleAsync(Ct);
            });
            await consumer.StopAsync(crash: true);
            await tx.RollbackAsync(Ct);
        }

        var queue = Queue("reports");
        await EventuallyAsync(async () => await _channel.MessageCountAsync(queue, Ct) == 1);
        var delivery = await _channel.BasicGetAsync(queue, false, Ct);
        Assert.NotNull(delivery);
        Assert.True(delivery.Redelivered);
        Assert.Contains(id.ToString(), Encoding.UTF8.GetString(delivery.Body.Span));
        await _channel.BasicNackAsync(delivery.DeliveryTag, false, true, Ct);
        await using var replacement = new ApiProcess("Reports", _reports, _options, "", migrate: false);
        await replacement.WaitAsync(Ct);
        await EventuallyAsync(() => db.KnownUsers.AnyAsync(u => u.UserId == id, Ct));
        Assert.Equal(1, await db.KnownUsers.CountAsync(Ct));
    }
}
