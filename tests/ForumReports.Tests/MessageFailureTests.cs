using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace ForumReports.Tests;

public class MessageFailureTests
{
    private static PostgresException Postgres(string state) => new("injected", "ERROR", "ERROR", state);

    public static TheoryData<Exception, string> Failures => new()
    {
        { Postgres(PostgresErrorCodes.SerializationFailure), "transient" },
        { Postgres(PostgresErrorCodes.DeadlockDetected), "transient" },
        { Postgres(PostgresErrorCodes.TooManyConnections), "transient" },
        { Postgres(PostgresErrorCodes.AdminShutdown), "transient" },
        { Postgres(PostgresErrorCodes.CannotConnectNow), "transient" },
        { Postgres(PostgresErrorCodes.ConnectionFailure), "transient" },
        { new NpgsqlException("pool exhausted", new TimeoutException()), "transient" },
        { new TimeoutException(), "transient" },
        // EF wraps provider errors; the chain decides.
        { new DbUpdateException("save failed", Postgres(PostgresErrorCodes.DeadlockDetected)), "transient" },
        { new InvalidOperationException("query failed", new NpgsqlException("io", new IOException())), "transient" },
        { new ProjectionNotReadyException("moderation.posts"), "not-ready" },
        { new MessageRejectedException("Post author mismatch"), "rejected" },
        // A constraint violation is a defect in a handler that should use ON CONFLICT, not a reason to wait.
        { Postgres(PostgresErrorCodes.UniqueViolation), "unknown" },
        { new DbUpdateException("save failed", Postgres(PostgresErrorCodes.UniqueViolation)), "unknown" },
        { new InvalidOperationException("bug"), "unknown" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Each_failure_has_exactly_one_kind(Exception exception, string expected)
    {
        var kind = MessageFailures.Classify(exception) switch
        {
            TransientFailure => "transient",
            ProjectionNotReady => "not-ready",
            RejectedMessage => "rejected",
            UnknownFailure => "unknown",
        };
        Assert.Equal(expected, kind);
    }

    [Fact]
    public void Classification_keeps_the_projection_name_and_reason()
    {
        Assert.Equal(new ProjectionNotReady("moderation.posts"),
            MessageFailures.Classify(new ProjectionNotReadyException("moderation.posts")));
        Assert.Equal(new RejectedMessage("Unknown verdict"), MessageFailures.Classify(new MessageRejectedException("Unknown verdict")));
        Assert.Equal(new UnknownFailure(nameof(ArgumentException)), MessageFailures.Classify(new ArgumentException()));
    }

    [Fact]
    public void Defaults_wait_long_enough_for_a_database_failover()
    {
        var options = MessageRetryOptions.From(Configuration([]));
        Assert.Equal(MessageRetryOptions.DefaultInline, options.Inline);
        Assert.True(options.Transient.Aggregate(TimeSpan.Zero, (sum, d) => sum + d) >= TimeSpan.FromMinutes(30));
        Assert.True(options.NotReady.Aggregate(TimeSpan.Zero, (sum, d) => sum + d) >= TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Configured_delays_replace_the_defaults()
    {
        var options = MessageRetryOptions.From(Configuration(new()
        {
            ["Messaging:Retry:Transient:0"] = "00:00:00.2",
            ["Messaging:Retry:Transient:1"] = "00:00:01",
        }));
        Assert.Equal([TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1)], options.Transient);
        Assert.Equal(MessageRetryOptions.DefaultNotReady, options.NotReady);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public void Non_positive_delays_fail_at_startup(string delay) =>
        Assert.Throws<InvalidOperationException>(() =>
            MessageRetryOptions.From(Configuration(new() { ["Messaging:Retry:NotReady:0"] = delay })));

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
