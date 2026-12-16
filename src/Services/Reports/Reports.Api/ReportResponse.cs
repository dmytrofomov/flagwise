namespace Reports.Api;

public record ReportResponse(Guid Id, Guid ReporterId, Guid ReportedUserId, Guid PostId, string Reason, DateTime CreatedAtUtc)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RuleId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Explanation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Assessor { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RulesVersion { get; init; }
    public static ReportResponse From(Report r, bool moderated = false) =>
        new(r.Id, r.ReporterId, r.ReportedUserId, r.PostId, r.Reason, r.CreatedAtUtc)
        {
            Status = moderated ? r.Status : null,
            RuleId = moderated ? r.RuleId : null,
            Explanation = moderated ? r.Explanation : null,
            Assessor = moderated ? r.Assessor : null,
            RulesVersion = moderated ? r.RulesVersion : null
        };
}
