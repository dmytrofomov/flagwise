namespace Moderation.Core;

public record ForumRule(string Id, string Title, string Description);

public static class ForumRules
{
    public const string Version = "1";
    public static IReadOnlyList<ForumRule> All { get; } = Array.AsReadOnly(new[]
    {
        new ForumRule("R1", "No link flooding", "Do not repeat the same external link three or more times in a post."),
        new ForumRule("R2", "No exposed credentials", "Do not publish URLs containing a username and password."),
        new ForumRule("R3", "No direct threats", "Do not threaten physical harm against another person.")
    });
}
