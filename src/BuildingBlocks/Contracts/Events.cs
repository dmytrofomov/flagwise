namespace BuildingBlocks.Contracts;

public record UserCreated(Guid UserId);

public record PostCreated(Guid PostId, Guid AuthorId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Content = null);

public record ReportSubmitted(Guid ReportId, Guid ReporterId, Guid ReportedUserId, Guid PostId, string Reason,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireModeration = false);

public record ReportAssessed(Guid ReportId, Guid ReportedUserId, string Verdict, string? RuleId,
    string Explanation, string Assessor, string RulesVersion);

// Reports may repeat this request until it observes the block. Accounts answers each repeat with UserBlocked.
public record UserReportThresholdReached(Guid UserId, int DistinctReporters);

// Can repeat, always with the original time in whole microseconds.
public record UserBlocked(Guid UserId, DateTime BlockedAtUtc);
