using ForumReports.BrokerTests;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;

namespace ForumReports.Tests;

public sealed class JobLeaseTests : IAsyncLifetime
{
    private readonly string _connection = TestPostgres.NewDatabase("leases");
    private readonly AssessmentJob _job = new()
    {
        PostId = Guid.NewGuid(), ConfigurationId = "config", LeaseToken = Guid.NewGuid(),
        AvailableAtUtc = DateTime.UtcNow.AddMinutes(5), Attempts = 1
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
}
