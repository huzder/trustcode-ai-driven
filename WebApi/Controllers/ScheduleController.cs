using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.Classes;
using WebApi.Enrollments;

namespace WebApi.Controllers;

[ApiController]
[Authorize]
[EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
[Route("schedule")]
public sealed class ScheduleController(ISender sender, ScheduleContinuationTokens tokens) : BaseApiController
{
    private static readonly string[] MomentFormats =
        ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    [HttpGet]
    public async Task<ActionResult<SchedulePage>> Get([FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] long? roomId, [FromQuery] int? limit, [FromQuery] string? continuationToken, CancellationToken ct)
    {
        if (!TryMoment(from, out var start) || !TryMoment(to, out var end) || start >= end)
        {
            return Problem(statusCode: 400, title: "An increasing from/to schedule interval is required");
        }

        if (roomId is null && Request.Query.ContainsKey(nameof(roomId)))
        {
            return Problem(statusCode: 400, title: "Invalid roomId");
        }

        if (limit is < 1 or > 100 || (limit is null && Request.Query.ContainsKey(nameof(limit))))
        {
            return Problem(statusCode: 400, title: "Limit must be between 1 and 100");
        }

        var cursor = new ScheduleCursor(start.UtcDateTime, end.UtcDateTime, roomId, limit ?? 20, 0);
        if (Request.Query.ContainsKey(nameof(continuationToken)))
        {
            if (string.IsNullOrWhiteSpace(continuationToken) || tokens.Read(continuationToken) is not { } previous)
            {
                return Problem(statusCode: 400, title: "Invalid continuation token");
            }

            if ((previous with { ScanPosition = 0 }) == cursor)
            {
                cursor = cursor with { ScanPosition = previous.ScanPosition };
            }
        }

        return Ok(await sender.Send(new GetSchedulePage(CurrentUserId, cursor), ct));
    }

    private static bool TryMoment(string? input, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(input, MomentFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
}
