using System.ComponentModel.DataAnnotations;

namespace Reports.Api;

public class ReportingOptions
{
    public bool RequireModeration { get; set; }
    [Range(1, int.MaxValue)]
    public int BlockThreshold { get; set; } = 5;

    /// <summary>Maximum waiting requests per read or write queue, in addition to active batches.</summary>
    [Range(1, int.MaxValue)]
    public int QueueCapacity { get; set; } = 1024;

    [Range(1, 64)]
    public int ReadWorkers { get; set; } = 2;

    [Range(1, 64)]
    public int WriteWorkers { get; set; } = 4;

    [Range(1, int.MaxValue)]
    public int MaxReasonLength { get; set; } = 500;

    /// <summary>How long a report may stay pending, or a reached threshold unanswered, before it is re-announced.</summary>
    [Range(1, int.MaxValue)]
    public int RedriveAfterSeconds { get; set; } = 60;

    [Range(1, 4294967)]
    public int RedriveIntervalSeconds { get; set; } = 15;
}
