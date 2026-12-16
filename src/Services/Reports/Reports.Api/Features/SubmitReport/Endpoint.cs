using BuildingBlocks.Messaging;
using BuildingBlocks.Web;
using Microsoft.Extensions.Options;

namespace Reports.Api;

public record CreateReportRequest(Guid PostId, string? Reason);

internal static class SubmitReport
{
    public static async Task<IResult> HandleAsync(
        CreateReportRequest request, HttpContext http, ReportService reports, IOptions<ReportingOptions> options, CancellationToken ct)
    {
        using var activity = ForumTelemetry.Source.StartActivity("report.submit");
        if (!http.TryGetUserId(out var reporterId))
        {
            return Results.Unauthorized();
        }

        SubmitReportResult result;
        try
        {
            result = await reports.SubmitAsync(reporterId, request.PostId, request.Reason, ct);
        }
        catch (SubmissionUnavailableException)
        {
            http.Response.Headers.RetryAfter = "1";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return result.Status switch
        {
            SubmitReportStatus.ReporterUnknown => Results.Unauthorized(),
            SubmitReportStatus.Created =>
                Results.Created($"/reports/{result.Report!.Id}", ReportResponse.From(result.Report, options.Value.RequireModeration)),
            SubmitReportStatus.Duplicate =>
                Results.Conflict(new { error = "you have already reported this user", existingReportId = result.ExistingReportId }),
            SubmitReportStatus.InvalidReason =>
                Results.BadRequest(new { error = $"reason is required (max {options.Value.MaxReasonLength} characters)" }),
            SubmitReportStatus.PostNotFound =>
                Results.NotFound(new { error = "post not found" }),
            SubmitReportStatus.SelfReport =>
                Results.BadRequest(new { error = "you cannot report yourself" }),
            SubmitReportStatus.ReporterBlocked =>
                Results.Json(new { error = "account is blocked" }, statusCode: StatusCodes.Status403Forbidden),
            _ => Results.StatusCode(StatusCodes.Status500InternalServerError),
        };
    }
}
