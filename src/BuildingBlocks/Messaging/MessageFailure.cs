using Npgsql;

namespace BuildingBlocks.Messaging;

/// <summary>A database or connection fault that clears by itself: failover, restart, pool exhaustion, deadlock.</summary>
public sealed record TransientFailure;

/// <summary>A local copy still lacks a record that another service's event will deliver.</summary>
public sealed record ProjectionNotReady(string Projection);

/// <summary>The message contradicts state this service owns. Retrying cannot change the outcome.</summary>
public sealed record RejectedMessage(string Reason);

/// <summary>Anything unclassified, usually a defect. Kept on the short retry path so it surfaces quickly.</summary>
public sealed record UnknownFailure(string ExceptionType);

/// <summary>Why a handler failed. The kind alone decides how Wolverine retries the message.</summary>
public union MessageFailure(TransientFailure, ProjectionNotReady, RejectedMessage, UnknownFailure);

/// <summary>Thrown when a handler needs a projection record that has not arrived yet. Carries no user text.</summary>
public sealed class ProjectionNotReadyException(string projection)
    : Exception($"Projection {projection} has not received the required record yet.")
{
    public string Projection { get; } = projection;
}

/// <summary>Thrown when a message contradicts owned state. Carries no user text.</summary>
public sealed class MessageRejectedException(string reason) : Exception(reason);

public static class MessageFailures
{
    public static MessageFailure Classify(Exception exception) => exception switch
    {
        ProjectionNotReadyException notReady => new ProjectionNotReady(notReady.Projection),
        MessageRejectedException rejected => new RejectedMessage(rejected.Message),
        _ when IsTransient(exception) => new TransientFailure(),
        _ => new UnknownFailure(exception.GetType().Name),
    };

    // EF wraps provider errors (DbUpdateException, InvalidOperationException), so inspect the whole chain.
    private static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case PostgresException postgres when IsTransientState(postgres.SqlState):
                    return true;
                case PostgresException:
                    return false;
                case NpgsqlException { IsTransient: true }:
                case TimeoutException:
                    return true;
            }
        }

        return false;
    }

    // Connection loss (class 08), serialization failure, deadlock, too many connections,
    // and server shutdown or start-up. Constraint violations and syntax errors stay permanent.
    private static bool IsTransientState(string state) =>
        state.StartsWith("08", StringComparison.Ordinal) || state is
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or
            PostgresErrorCodes.TooManyConnections or PostgresErrorCodes.AdminShutdown or
            PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow;
}
