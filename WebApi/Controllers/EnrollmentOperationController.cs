using Microsoft.AspNetCore.Mvc;
using StackExchange.Redis;

namespace WebApi.Controllers;

public abstract class EnrollmentOperationController : BaseApiController
{
    protected async Task<IActionResult> WithIdempotencyAsync(string? key, Func<string, Task<IActionResult>> operation)
    {
        // решение: Пустой или пробельный ключ вступления считаем отсутствующим, как при обычной записи.
        if (string.IsNullOrWhiteSpace(key))
        {
            return Problem(statusCode: 400, title: "Idempotency-Key is required");
        }

        try
        {
            return await operation(key);
        }
        catch (RedisException)
        {
            return Rejected("idempotency-unavailable");
        }
    }

    protected IActionResult Rejected(string? reason) => Problem(statusCode: reason switch
    {
        "invalid-seats" => 400,
        "class-not-found" or "enrollment-not-found" => 404,
        "idempotency-unavailable" => 503,
        _ => 409
    }, title: "Enrollment operation rejected", extensions: new Dictionary<string, object?> { ["reason"] = reason });
}
