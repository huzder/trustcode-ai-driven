using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.Enrollments;

namespace WebApi.Controllers;

[ApiController]
[Authorize]
[EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
[Route("enrollments/waitlist")]
public sealed class WaitlistController(ISender sender) : EnrollmentOperationController
{
    [HttpPost]
    public Task<IActionResult> Join(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] EnrollmentWritesController.ClassSeatsBody? body,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct) =>
        WithIdempotencyAsync(key, async validKey =>
        {
            if (body is null)
            {
                return Problem(statusCode: 400, title: "A waitlist request body is required");
            }

            var publication = await sender.Send(new BeginWaitlistPublication(body.ClassId), ct);
            if (publication is not null)
            {
                // решение: Позиция первого 201 защищена до завершения выдачи ответа сервером, а не до доставки клиенту.
                Response.RegisterForDisposeAsync(publication);
            }

            var result = await sender.Send(new JoinWaitlist(CurrentUserId, body.ClassId, body.Seats, validKey), ct);
            return result.Receipt is { } receipt ? StatusCode(201, receipt) : Rejected(result.Reason);
        });

    [HttpPost("{id}/cancel")]
    public async Task<IActionResult> Leave(long id, CancellationToken ct)
    {
        var receipt = await sender.Send(new LeaveWaitlist(CurrentUserId, id), ct);
        return receipt is null ? Rejected("enrollment-not-found") : Ok(receipt);
    }
}
