namespace Reports.Api;

public class ReportingOptions
{
    public bool RequireModeration { get; set; }
    public int BlockThreshold { get; set; } = 5;

    public int MaxReasonLength { get; set; } = 500;

    /// <summary>How long a report may stay pending, or a reached threshold unanswered, before it is re-announced.</summary>
    public int RedriveAfterSeconds { get; set; } = 60;

    public int RedriveIntervalSeconds { get; set; } = 15;
}
