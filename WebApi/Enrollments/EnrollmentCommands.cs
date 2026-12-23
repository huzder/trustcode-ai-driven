using System.Globalization;
using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Enrollments;

public static class EnrollmentRequestTime
{
    public static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

public sealed record CreateEnrollment(long UserId, long ClassId, int Seats, string IdempotencyKey)
    : IRequest<EnrollmentWriteResult>;

public sealed record CancelEnrollment(long UserId, long EnrollmentId) : IRequest<BookingCancellationResult>;

public sealed class CancelEnrollmentHandler(IUnitOfWork unitOfWork, TimeProvider clock)
    : IRequestHandler<CancelEnrollment, BookingCancellationResult>
{
    public Task<BookingCancellationResult> Handle(CancelEnrollment request, CancellationToken ct) =>
        unitOfWork.CancelBookingAsync(request.EnrollmentId, request.UserId, clock.GetUtcNow(), ct);
}

public sealed record ChangeEnrollmentSeats(long UserId, long EnrollmentId, int Seats)
    : IRequest<EnrollmentWriteResult>;

public sealed class CreateEnrollmentHandler(IUnitOfWork unitOfWork, EnrollmentIdempotency idempotency, TimeProvider clock)
    : IRequestHandler<CreateEnrollment, EnrollmentWriteResult>
{
    public Task<EnrollmentWriteResult> Handle(CreateEnrollment request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return idempotency.ExecuteAsync<EnrollmentWriteResult, EnrollmentWriteReceipt>(
            EnrollmentIdempotency.EnrollmentEndpoint, request.UserId, request.IdempotencyKey,
            request.ClassId, request.Seats,
            token => unitOfWork.CreateWithMembershipAsync(request.ClassId, request.UserId, request.Seats, now, token),
            result => result.Receipt, (receipt, reason) => new EnrollmentWriteResult(receipt, reason), ct);
    }
}

public sealed class ChangeEnrollmentSeatsHandler(IUnitOfWork unitOfWork, TimeProvider clock)
    : IRequestHandler<ChangeEnrollmentSeats, EnrollmentWriteResult>
{
    public Task<EnrollmentWriteResult> Handle(ChangeEnrollmentSeats request, CancellationToken ct) =>
        unitOfWork.ChangeSeatsWithMembershipAsync(request.EnrollmentId, request.UserId, request.Seats,
            clock.GetUtcNow(), ct);
}
