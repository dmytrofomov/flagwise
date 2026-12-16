using System.Text.Json.Serialization;

namespace BuildingBlocks.Contracts;

public record UserCreated(Guid UserId);

public record PostCreated(Guid PostId, Guid AuthorId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Content = null);

/// <summary>Only pending reports cross this boundary. Reporter identity and reason stay in Reports.</summary>
public record AssessmentRequest(Guid ReportId, Guid ReportedUserId, Guid PostId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TraceParent = null);

public record AssessmentsRequested(AssessmentRequest[] Requests)
{
    public const int MaxRequests = 100;
}

public record ReportAssessed(Guid ReportId, Guid ReportedUserId, string Verdict, string? RuleId,
    string Explanation, string Assessor, string RulesVersion);

/// <summary>Verdicts that Moderation committed together.</summary>
public record ReportsAssessed(ReportAssessed[] Verdicts)
{
    public const int MaxVerdicts = 100;

    public static IEnumerable<ReportsAssessed> From(IEnumerable<ReportAssessed> verdicts) =>
        verdicts.Chunk(MaxVerdicts).Select(chunk => new ReportsAssessed(chunk));
}

// Reports may repeat this request until it observes the block. Accounts answers each repeat with the block.
public record UserReportThresholdReached(Guid UserId, int DistinctReporters)
{
    /// <summary>Accounts handles thresholds in batches, where the envelope's own trace is lost.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceParent { get; init; }
}

// Can repeat, always with the original time in whole microseconds.
public record UserBlocked(Guid UserId, DateTime BlockedAtUtc);

/// <summary>Blocks that Accounts committed together.</summary>
public record UsersBlocked(UserBlocked[] Users)
{
    public const int MaxUsers = 100;

    public static IEnumerable<UsersBlocked> From(IEnumerable<UserBlocked> users) =>
        users.Chunk(MaxUsers).Select(chunk => new UsersBlocked(chunk));
}
