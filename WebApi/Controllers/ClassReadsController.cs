using System.Globalization;
using System.Security.Claims;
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
public sealed class ClassReadsController(ISender sender) : BaseApiController
{
    // решение: Для расписания используем коллекцию /classes и полуоткрытый интервал; время без смещения означает UTC.
    [HttpGet("classes")]
    [HttpGet("schedule")]
    public async Task<IActionResult> Schedule([FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] long? roomId, CancellationToken ct)
    {
        if (!TryMoment(from, out var start) || !TryMoment(to, out var end) || start >= end)
        {
            return Problem(statusCode: 400, title: "An increasing from/to schedule interval is required");
        }

        var subject = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        var request = new ReadSchedule(start.UtcDateTime, end.UtcDateTime, roomId)
        {
            UserId = long.TryParse(subject, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null
        };
        var items = await sender.Send(request, ct);
        return Ok(new { items });
    }

    // решение: Для агрегатов обязательны обе даты; результат ограничен ключом группы и запрошенными показателями.
    [HttpGet("analytics/load")]
    [Authorize(Roles = AdminRole)]
    public async Task<IActionResult> Load([FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] long? roomId, CancellationToken ct)
    {
        if (!TryDay(from, out var start) || !TryDay(to, out var end) || start > end)
        {
            return Problem(statusCode: 400, title: "An ordered from/to date range in YYYY-MM-DD format is required");
        }

        var items = await sender.Send(new ReadLoad(start, end, roomId), ct);
        return Ok(new { items });
    }

    private static bool TryMoment(string? input, out DateTimeOffset value)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
        return DateTimeOffset.TryParseExact(input, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }

    private static bool TryDay(string? input, out DateOnly value) =>
        DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
}
