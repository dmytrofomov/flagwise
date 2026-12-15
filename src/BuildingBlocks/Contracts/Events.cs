namespace BuildingBlocks.Contracts;

public record UserCreated(Guid UserId);

public record PostCreated(Guid PostId, Guid AuthorId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Content = null);

public record ReportSubmitted(Guid ReportId, Guid ReporterId, Guid ReportedUserId, Guid PostId, string Reason,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireModeration = false)
{
    /// <summary>The submitting trace. Moderation handles reports in batches, where the envelope's own trace is lost.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceParent { get; init; }
}

/// <summary>Reports that were stored together. The reconciler still announces a stale report alone.</summary>
public record ReportsSubmitted(ReportSubmitted[] Reports)
{
    public const int MaxReports = 100;
}

public record ReportAssessed(Guid ReportId, Guid ReportedUserId, string Verdict, string? RuleId,
    string Explanation, string Assessor, string RulesVersion);

/// <summary>
/// Verdicts that Moderation committed together. Reports still accepts a single <see cref="ReportAssessed"/>, which
/// older Moderation instances publish and queues may still hold during a rollout.
/// </summary>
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
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceParent { get; init; }
}

// Can repeat, always with the original time in whole microseconds.
public record UserBlocked(Guid UserId, DateTime BlockedAtUtc);

/// <summary>Blocks that Accounts committed together. Posts and Reports still accept a single <see cref="UserBlocked"/>.</summary>
public record UsersBlocked(UserBlocked[] Users)
{
    public const int MaxUsers = 100;

    public static IEnumerable<UsersBlocked> From(IEnumerable<UserBlocked> users) =>
        users.Chunk(MaxUsers).Select(chunk => new UsersBlocked(chunk));
}
