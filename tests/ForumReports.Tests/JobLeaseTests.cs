using ForumReports.BrokerTests;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;
using Npgsql;

namespace ForumReports.Tests;

public sealed class JobLeaseTests : IAsyncLifetime
{
    private readonly string _connection = TestPostgres.NewDatabase("leases");
    private readonly AssessmentJob _job = new()
    {
        PostId = Guid.NewGuid(),
        ConfigurationId = "config",
        LeaseToken = Guid.NewGuid(),
        AvailableAtUtc = DateTime.UtcNow.AddMinutes(5),
        Attempts = 1
    };

    private ModerationDbContext Open() =>
        new(new DbContextOptionsBuilder<ModerationDbContext>().UseNpgsql(_connection).Options);

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        db.Jobs.Add(_job);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => TestPostgres.DropAsync(_connection);

    [Fact]
    public async Task Retry_uses_transaction_time_and_releases_the_lease_once()
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync();
        var now = await db.Jobs.Select(j => DateTime.UtcNow).SingleAsync();
        var delay = TimeSpan.FromSeconds(4);
        Assert.Equal(1, await db.ScheduleRetryAsync(_job, delay, default));
        Assert.Equal(0, await db.ScheduleRetryAsync(_job, delay, default));
        Assert.Equal(0, await db.DeleteOwnedJobAsync(_job, default));

        var saved = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Null(saved.LeaseToken);
        Assert.Equal(now + delay, saved.AvailableAtUtc);
        Assert.Equal(1, saved.Attempts);
    }

    [Fact]
    public async Task Completion_checks_wall_time_even_when_transaction_time_precedes_expiry()
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync();
        var start = await db.Jobs.Select(j => DateTime.UtcNow).SingleAsync();
        var deadline = start.AddMilliseconds(100);
        await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.AvailableAtUtc, deadline));
        await Task.Delay(150);
        Assert.Equal(0, await db.DeleteOwnedJobAsync(_job, default));
        Assert.True(await db.Jobs.AnyAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expired_or_replaced_lease_cannot_retry_or_complete(bool expired)
    {
        await using var db = Open();
        if (expired)
            await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.AvailableAtUtc, DateTime.UnixEpoch));
        else
            _job.LeaseToken = Guid.NewGuid();

        Assert.Equal(0, await db.ScheduleRetryAsync(_job, TimeSpan.FromSeconds(4), default));
        Assert.Equal(0, await db.DeleteOwnedJobAsync(_job, default));
        Assert.Equal(1, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task Prepared_statements_survive_a_migration_that_adds_columns()
    {
        // One pooled session that prepares on first use, as the EF connection strings do (ADR 0008).
        var pooled = new NpgsqlConnectionStringBuilder(_connection)
        {
            Pooling = true,
            MaxPoolSize = 1,
            MaxAutoPrepare = 10,
            AutoPrepareMinUsages = 1,
            NoResetOnClose = true,
        }.ConnectionString;
        await using var db = new ModerationDbContext(
            new DbContextOptionsBuilder<ModerationDbContext>().UseNpgsql(pooled).Options);
        try
        {
            var post = Guid.NewGuid();
            await db.RememberPostAsync(post, Guid.NewGuid(), "content", default);
            await db.EnsureJobsAsync([post], "c", default);
            for (var i = 0; i < 2; i++)
            {
                await db.LockPostAsync(post, default);
                Assert.Single(await db.ClaimAsync("c", TimeSpan.Zero, 1, default));
            }

            await using (var migration = Open())
                await migration.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "Posts" ADD COLUMN "Added" int; ALTER TABLE "Jobs" ADD COLUMN "Added" int
                    """);

            await db.LockPostAsync(post, default);
            Assert.Single(await db.ClaimAsync("c", TimeSpan.Zero, 1, default));
        }
        finally
        {
            await using var connection = new NpgsqlConnection(pooled);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    [Fact]
    public async Task Concurrent_batch_claims_respect_the_limit_and_never_share_a_job()
    {
        await using (var db = Open())
            await db.EnsureJobsAsync([.. Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())], "batch", default);

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = Open();
            var mine = new List<AssessmentJob>();
            while (await db.ClaimAsync("batch", TimeSpan.FromMinutes(1), 7, default) is { Count: > 0 } batch)
            {
                Assert.InRange(batch.Count, 1, 7);
                mine.AddRange(batch);
            }
            return mine;
        }));

        var jobs = claims.SelectMany(c => c).ToList();
        Assert.Equal(100, jobs.Count);
        Assert.Equal(100, jobs.Select(j => j.PostId).Distinct().Count());
        Assert.All(jobs, j => Assert.Equal(1, j.Attempts));
    }
}
