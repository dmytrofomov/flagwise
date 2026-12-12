using BuildingBlocks.Contracts;

namespace BuildingBlocks.Messaging;

public static class ForumTopology
{
    public static IReadOnlyDictionary<string, Type[]> Subscriptions { get; } =
        new Dictionary<string, Type[]>
        {
            ["accounts"] = [typeof(UserReportThresholdReached)],
            ["posts"] = [typeof(UserCreated), typeof(UserBlocked)],
            ["reports"] = [typeof(UserCreated), typeof(PostCreated), typeof(UserBlocked), typeof(ReportAssessed)],
            ["moderation"] = [typeof(PostCreated), typeof(ReportSubmitted)],
        };

    public static Type[] PublishedBy(string service) => service switch
    {
        "accounts" => [typeof(UserCreated), typeof(UserBlocked)],
        "posts" => [typeof(PostCreated)],
        "reports" => [typeof(ReportSubmitted), typeof(UserReportThresholdReached)],
        "moderation" => [typeof(ReportAssessed)],
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    public static string Queue(string service, string prefix) => $"{prefix}flagwise.{service}.events";
}
