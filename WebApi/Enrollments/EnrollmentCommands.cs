using System.Globalization;
using System.Text.Json;
using DataAccessLayer.UnitOfWork;
using MediatR;
using StackExchange.Redis;

namespace WebApi.Enrollments;

public static class EnrollmentRequestTime
{
    public static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

public sealed record CreateEnrollment(long UserId, long ClassId, int Seats, string IdempotencyKey)
    : IRequest<EnrollmentWriteResult>;

public sealed record ChangeEnrollmentSeats(long UserId, long EnrollmentId, int Seats)
    : IRequest<EnrollmentWriteResult>;

public sealed class CreateEnrollmentHandler(IUnitOfWork unitOfWork, IConnectionMultiplexer redis, TimeProvider clock)
    : IRequestHandler<CreateEnrollment, EnrollmentWriteResult>
{
    public async Task<EnrollmentWriteResult> Handle(CreateEnrollment request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var key = FormattableString.Invariant($"idempotency:POST:/enrollments:{request.UserId}:{request.IdempotencyKey}");
        var cache = redis.GetDatabase();
        var pending = new CreationReplay(request.ClassId, request.Seats, null);

        // решение: Резервируем ключ без TTL. При неопределённом результате записи не снимаем резерв, чтобы повтор не списал посещения ещё раз.
        if (!await cache.StringSetAsync(key, JsonSerializer.Serialize(pending), when: When.NotExists))
        {
            var saved = await cache.StringGetAsync(key);
            if (saved.IsNull)
            {
                return new EnrollmentWriteResult(null, "idempotency-in-progress");
            }

            var replay = JsonSerializer.Deserialize<CreationReplay>(saved.ToString())!;
            if (replay.ClassId != request.ClassId || replay.Seats != request.Seats)
            {
                return new EnrollmentWriteResult(null, "idempotency-body-mismatch");
            }

            return replay.Receipt is { } receipt
                ? new EnrollmentWriteResult(receipt, null)
                : new EnrollmentWriteResult(null, "idempotency-in-progress");
        }

        var result = await unitOfWork.CreateWithMembershipAsync(request.ClassId, request.UserId, request.Seats, now, ct);
        if (result.Receipt is { } created)
        {
            await cache.StringSetAsync(key, JsonSerializer.Serialize(pending with { Receipt = created }));
        }
        else
        {
            await cache.KeyDeleteAsync(key);
        }

        return result;
    }

    private sealed record CreationReplay(long ClassId, int Seats, EnrollmentWriteReceipt? Receipt);
}

public sealed class ChangeEnrollmentSeatsHandler(IUnitOfWork unitOfWork, TimeProvider clock)
    : IRequestHandler<ChangeEnrollmentSeats, EnrollmentWriteResult>
{
    public Task<EnrollmentWriteResult> Handle(ChangeEnrollmentSeats request, CancellationToken ct) =>
        unitOfWork.ChangeSeatsWithMembershipAsync(request.EnrollmentId, request.UserId, request.Seats,
            clock.GetUtcNow(), ct);
}
