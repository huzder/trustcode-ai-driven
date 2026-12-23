using DataAccessLayer.UnitOfWork;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.Controllers;
using WebApi.Enrollments;

namespace WebApi.Tests;

// решение: Тестовые POST и PATCH заменяют соседние HTTP-операции до их реализации; они вызывают те же обработчики, что будут использовать маршруты API.
[ApiController]
[Authorize]
[EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
[Route("enrollments")]
public sealed class MembershipWriteTestController(ISender sender, MembershipWriteGate gate) : BaseApiController
{
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateBody body, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct)
    {
        await gate.EnterAsync(ct);
        var result = await sender.Send(new CreateEnrollment(CurrentUserId, body.ClassId, body.Seats, key), ct);
        return Reply(result, 201);
    }

    [HttpPatch("{id}/seats")]
    public async Task<IActionResult> Change(long id, [FromBody] ChangeBody body, CancellationToken ct)
    {
        await gate.EnterAsync(ct);
        var result = await sender.Send(new ChangeEnrollmentSeats(CurrentUserId, id, body.Seats), ct);
        return Reply(result, 200);
    }

    private IActionResult Reply(EnrollmentWriteResult result, int success)
    {
        if (result.Receipt is { } receipt)
        {
            return StatusCode(success, receipt);
        }

        var status = result.Reason switch
        {
            "invalid-seats" => 400,
            "class-not-found" or "enrollment-not-found" => 404,
            _ => 409
        };
        return Problem(statusCode: status, title: "Enrollment operation rejected",
            extensions: new Dictionary<string, object?> { ["reason"] = result.Reason });
    }

    public sealed record CreateBody(long ClassId, int Seats);
    public sealed record ChangeBody(int Seats);
}

public sealed class MembershipWriteGate(bool enabled)
{
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;

    public Task EnterAsync(CancellationToken ct)
    {
        if (!enabled)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Increment(ref _arrivals) == 2)
        {
            _ready.TrySetResult(true);
        }

        return _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
    }
}
