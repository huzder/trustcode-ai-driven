using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.Analytics;
using WebApi.Enrollments;

namespace WebApi.Controllers;

[ApiController]
// решение: Сохраняем порядок конвейера: проверка роли, общая квота, затем проверка параметров.
[Authorize(Roles = "admin")]
// решение: Берём существующее фиксированное окно, чтобы все маршруты делили одну квоту пользователя.
[EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
[Route("analytics/load")]
public sealed class AnalyticsLoadController(ISender sender) : BaseApiController
{
    [HttpGet]
    public async Task<ActionResult<AnalyticsLoadResponse>> Get([FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? roomId, CancellationToken ct)
    {
        if (!TryDate(from, out var start) || !TryDate(to, out var end) || start > end)
        {
            return Problem(statusCode: 400, title: "An inclusive from/to range in YYYY-MM-DD format is required");
        }

        long? room = null;
        if (Request.Query.ContainsKey(nameof(roomId)))
        {
            if (!long.TryParse(roomId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                return Problem(statusCode: 400, title: "Invalid roomId");
            }

            room = id;
        }

        try
        {
            return Ok(await sender.Send(new GetAnalyticsLoad(start, end, room), ct));
        }
        catch (OverflowException)
        {
            // решение: Возвращаем ошибку целиком, чтобы не выдавать усечённые или частичные итоги.
            return Problem(statusCode: 500, title: "Analytics totals exceed the supported range");
        }
    }

    private static bool TryDate(string? text, out DateOnly date)
    {
        date = default;
        return text is { Length: 10 } &&
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
