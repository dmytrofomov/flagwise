using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Moderation.Api;

public sealed class AssessmentConfiguration(IOptions<ModelOptions> options)
{
    public string Id { get; } = Fingerprint(options.Value);

    private static string Fingerprint(ModelOptions model)
    {
        bool offline = string.IsNullOrWhiteSpace(model.BaseUrl);
        var settings = new
        {
            Rules = ForumRules.Version,
            Assessor = offline ? OfflineAssessor.Name : model.Model,
            Endpoint = offline ? null : model.BaseUrl?.TrimEnd('/'),
            Prompt = offline ? null : LlmAssessor.SystemInstructions,
            Policy = "direct-verdict-v1",
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings))));
    }
}
