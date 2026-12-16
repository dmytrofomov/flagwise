namespace Reports.Core;

public static class ReportStatus
{
    public const string Pending = "pending";
    public const string Valid = "valid";
    public const string Rejected = "rejected";
}

public class Report
{
    public Guid Id { get; set; }
    public Guid ReporterId { get; set; }
    public Guid ReportedUserId { get; set; }
    public Guid PostId { get; set; }
    public required string Reason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string Status { get; set; } = ReportStatus.Valid;

    /// <summary>Last time an assessment was requested again for this pending report.</summary>
    public DateTime? LastSubmittedAtUtc { get; set; }
    public string? RuleId { get; set; }
    public string? Explanation { get; set; }
    public string? Assessor { get; set; }
    public string? RulesVersion { get; set; }
}
