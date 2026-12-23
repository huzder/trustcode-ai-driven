using DataAccessLayer.Repositories;
using Microsoft.AspNetCore.Mvc;
using WebApi.Enrollments;

namespace WebApi.Controllers;

public sealed partial class EnrollmentsController
{
    [HttpGet("{id}")]
    public async Task<ActionResult<EnrollmentCard>> Get(long id, CancellationToken ct)
    {
        var card = await _sender.Send(new GetEnrollmentCard(id, CurrentUserId), ct);
        if (card is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Enrollment not found");
        }

        return Ok(card);
    }
}
