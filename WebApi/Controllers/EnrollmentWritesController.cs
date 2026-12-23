using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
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
[Route("enrollments")]
public sealed partial class EnrollmentsController(ISender sender) : EnrollmentOperationController
{
    private readonly ISender _sender = sender;
    [HttpPost]
    public Task<IActionResult> Create(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow), Required] ClassSeatsBody body,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct) =>
        WithIdempotencyAsync(key, async validKey =>
        {
            // решение: Для создания сохраняем модель запроса и квитанцию действующего обработчика.
            var result = await _sender.Send(new CreateEnrollment(CurrentUserId, body.ClassId, body.Seats, validKey), ct);
            return result.Receipt is { } receipt ? StatusCode(201, receipt) : Rejected(result.Reason);
        });

    // решение: Соседний контракт закрепляет POST без необходимости вводить новое тело или заголовок.
    [HttpPost("{id}/cancel")]
    public async Task<IActionResult> Cancel(long id, CancellationToken ct)
    {
        var result = await _sender.Send(new CancelEnrollment(CurrentUserId, id), ct);
        return result.Receipt is { } receipt
            ? Ok(new { receipt.Id, receipt.Status, receipt.RefundedVisits })
            : Rejected(result.Reason);
    }

    [HttpPost("{id}/seats")]
    public async Task<IActionResult> Change(long id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow), Required] SeatsBody body, CancellationToken ct)
    {
        var userId = CurrentUserId;
        var result = await _sender.Send(new ChangeEnrollmentSeats(userId, id, body.Seats), ct);
        if (result.Receipt is null)
        {
            return Rejected(result.Reason);
        }

        var card = await _sender.Send(new GetEnrollmentCard(id, userId), ct);
        return card is not null ? Ok(card) : Rejected("enrollment-not-found");
    }

    public class SeatsBody
    {
        [Range(1, int.MaxValue)]
        [JsonNumberHandling(JsonNumberHandling.Strict)]
        public required int Seats { get; init; }
    }

    public sealed class ClassSeatsBody : SeatsBody
    {
        [JsonNumberHandling(JsonNumberHandling.Strict)]
        public required long ClassId { get; init; }
    }
}
