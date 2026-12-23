using DataAccessLayer.Repositories;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.Enrollments;

namespace WebApi.Controllers;

[ApiController]
[Authorize]
[EnableRateLimiting(EnrollmentRateLimit.PolicyName)]
[Route("enrollments")]
public sealed class EnrollmentCardsController(ISender sender) : BaseApiController
{
    [HttpGet("{id}")]
    public async Task<ActionResult<EnrollmentCard>> Get(long id, CancellationToken ct)
    {
        var card = await sender.Send(new GetEnrollmentCard(id, CurrentUserId), ct);
        if (card is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Enrollment not found");
        }

        return Ok(card);
    }
}
