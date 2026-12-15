using BuildingBlocks.Contracts;

namespace BuildingBlocks.Messaging;

public static class ForumTopology
{
    public static IReadOnlyDictionary<string, Type[]> Subscriptions { get; } =
        new Dictionary<string, Type[]>
        {
            ["accounts"] = [typeof(UserReportThresholdReached)],
            ["posts"] = [typeof(UserCreated), typeof(UserBlocked), typeof(UsersBlocked)],
            ["reports"] = [typeof(UserCreated), typeof(PostCreated), typeof(UserBlocked), typeof(UsersBlocked), typeof(ReportAssessed),
                typeof(ReportsAssessed)],
            ["moderation"] = [typeof(PostCreated), typeof(ReportSubmitted), typeof(ReportsSubmitted)],
        };

    public static Type[] PublishedBy(string service) => service switch
    {
        "accounts" => [typeof(UserCreated), typeof(UsersBlocked)],
        "posts" => [typeof(PostCreated)],
        "reports" => [typeof(ReportsSubmitted), typeof(ReportSubmitted), typeof(UserReportThresholdReached)],
        "moderation" => [typeof(ReportsAssessed)],
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    public static string Queue(string service, string prefix) => $"{prefix}flagwise.{service}.events";
}
