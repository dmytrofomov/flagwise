using Microsoft.Extensions.Configuration;
using Wolverine;
using Wolverine.ErrorHandling;

namespace BuildingBlocks.Messaging;

/// <summary>
/// Delays for <c>Messaging:Retry</c>. An unset list keeps its default; a configured list replaces it whole.
/// Inline delays hold the listener, so they stay short; scheduled delays are stored in the durable inbox.
/// </summary>
public sealed record MessageRetryOptions(TimeSpan[] Inline, TimeSpan[] Transient, TimeSpan[] NotReady)
{
    public static readonly TimeSpan[] DefaultInline = [TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)];

    // About 43 minutes in total: long enough for a database failover or a broker restart.
    public static readonly TimeSpan[] DefaultTransient =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    // About 13 minutes: events from another service normally arrive within seconds.
    public static readonly TimeSpan[] DefaultNotReady =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    // The binder appends configured items to a pre-filled array, so defaults apply only after binding.
    private sealed class Bound
    {
        public TimeSpan[]? Inline { get; set; }
        public TimeSpan[]? Transient { get; set; }
        public TimeSpan[]? NotReady { get; set; }
    }

    public static MessageRetryOptions From(IConfiguration configuration)
    {
        var bound = configuration.GetSection("Messaging:Retry").Get<Bound>() ?? new();
        return new(
            Validate(bound.Inline ?? DefaultInline, nameof(Inline)),
            Validate(bound.Transient ?? DefaultTransient, nameof(Transient)),
            Validate(bound.NotReady ?? DefaultNotReady, nameof(NotReady)));
    }

    private static TimeSpan[] Validate(TimeSpan[] delays, string name) =>
        delays.Length > 0 && delays.All(d => d > TimeSpan.Zero)
            ? delays
            : throw new InvalidOperationException($"Messaging:Retry:{name} needs at least one positive delay.");

    /// <summary>
    /// Wolverine applies the first matching rule, so the catch-all comes last. Exhausted scheduled retries
    /// move the message to dead-letter storage.
    /// </summary>
    internal void Apply(WolverineOptions opts)
    {
        opts.OnException(e => MessageFailures.Classify(e) is TransientFailure, "transient")
            .RetryWithCooldown(Inline).Then.ScheduleRetry(Transient);
        opts.OnException(e => MessageFailures.Classify(e) is ProjectionNotReady, "projection not ready")
            .ScheduleRetry(NotReady);
        opts.OnException(e => MessageFailures.Classify(e) is RejectedMessage, "rejected")
            .MoveToErrorQueue();
        opts.OnException<Exception>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500)).Then.MoveToErrorQueue();
    }
}
