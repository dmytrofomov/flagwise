namespace Moderation.Core;

public record Assessment(string Verdict, string? RuleId, string Explanation, string Assessor)
{
    public static Assessment FromModel(string? verdict, string? rule, string? explanation, string? model)
    {
        const int MaxExplanationLength = 500;
        var ruleIsConsistent = verdict == Verdicts.Valid ? ForumRules.All.Any(r => r.Id == rule) : rule is null;
        if (verdict is not (Verdicts.Valid or Verdicts.Rejected)
            || string.IsNullOrWhiteSpace(explanation)
            || explanation.Length > MaxExplanationLength
            || !ruleIsConsistent)
        {
            throw new FormatException();
        }

        return new Assessment(verdict, rule, explanation, "llm:" + model);
    }
}

public interface IPostAssessor
{
    Task<Assessment> AssessAsync(string content, CancellationToken ct);
}

public static class Verdicts
{
    public const string Valid = "valid";
    public const string Rejected = "rejected";
}
