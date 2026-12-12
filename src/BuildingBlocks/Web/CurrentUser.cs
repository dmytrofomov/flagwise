using Microsoft.AspNetCore.Http;

namespace BuildingBlocks.Web;

/// <summary>Reads a caller-supplied ID for local use. The header provides no authentication.</summary>
public static class CurrentUser
{
    public const string HeaderName = "X-User-Id";

    public static bool TryGetUserId(this HttpContext http, out Guid userId) =>
        Guid.TryParse(http.Request.Headers[HeaderName], out userId) && userId != Guid.Empty;
}
