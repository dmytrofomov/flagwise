namespace Moderation.Api;

/// <summary>Checks URL structure for R1 and R2. R3 requires semantic assessment.</summary>
public sealed class OfflineAssessor : IPostAssessor
{
    public const string Name = "offline-structural-v1";

    public Task<Assessment> AssessAsync(string content, CancellationToken ct)
    {
        var links = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => Uri.TryCreate(word, UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => uri is { Scheme: "http" or "https" })
            .Select(uri => uri!)
            .ToArray();

        Assessment result;
        if (links.Any(uri => uri.UserInfo.Contains(':')))
        {
            result = new(Verdicts.Valid, "R2", "A URL exposes a username and password.", Name);
        }
        else if (links.GroupBy(uri => uri.AbsoluteUri).Any(group => group.Count() >= 3))
        {
            result = new(Verdicts.Valid, "R1", "The same external link occurs at least three times.", Name);
        }
        else
        {
            result = new(Verdicts.Rejected, null,
                "No R1 or R2 violation found. Offline mode does not evaluate R3.", Name);
        }

        return Task.FromResult(result);
    }
}
