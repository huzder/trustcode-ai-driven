using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Enrollments;

public sealed record JoinWaitlist(long UserId, long ClassId, int Seats, string IdempotencyKey)
    : IRequest<WaitlistWriteResult>;

public sealed class JoinWaitlistHandler(IUnitOfWork unitOfWork, EnrollmentIdempotency idempotency, TimeProvider clock)
    : IRequestHandler<JoinWaitlist, WaitlistWriteResult>
{
    public Task<WaitlistWriteResult> Handle(JoinWaitlist request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return idempotency.ExecuteAsync<WaitlistWriteResult, WaitlistReceipt>(
            EnrollmentIdempotency.WaitlistEndpoint, request.UserId, request.IdempotencyKey,
            request.ClassId, request.Seats,
            token => unitOfWork.JoinWaitlistAsync(request.ClassId, request.UserId, request.Seats, now, token),
            result => result.Receipt, (receipt, reason) => new WaitlistWriteResult(receipt, reason), ct);
    }
}
