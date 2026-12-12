using System.Text.Json;
using Moderation.Api;
using Xunit.Abstractions;

namespace ForumReports.Tests;

public class ModerationEvaluationTests(ITestOutputHelper output)
{
    private record Example(string Id, string Post, string? Rule);

    [Fact]
    public async Task Offline_baseline_matches_structural_cases_and_reports_semantic_gaps()
    {
        Assert.Equal("1", ForumRules.Version);
        var path = Path.Combine(AppContext.BaseDirectory, "moderation-v1.json");
        var cases = JsonSerializer.Deserialize<Example[]>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
        Assert.Equal(12, cases.Length);
        Assert.Distinct(cases.Select(c => c.Id));
        var assessor = new OfflineAssessor();
        var misses = new List<string>();
        foreach (var example in cases)
        {
            var result = await assessor.AssessAsync(example.Post, CancellationToken.None);
            var expected = example.Rule is null ? Verdicts.Rejected : Verdicts.Valid;
            if (result.Verdict != expected || result.RuleId != example.Rule)
            {
                misses.Add(example.Id);
                Assert.Equal(Verdicts.Rejected, result.Verdict);
                Assert.Null(result.RuleId);
                output.WriteLine($"{example.Id}: expected {expected}/{example.Rule}, got {result.Verdict}/{result.RuleId}");
            }
        }

        output.WriteLine($"{OfflineAssessor.Name}: {cases.Length - misses.Count}/{cases.Length} exact matches");
        var gap = Assert.Single(cases, example => example.Id == "direct-threat");
        Assert.Equal("R3", gap.Rule);
        Assert.Equal(["direct-threat"], misses);
    }
}
