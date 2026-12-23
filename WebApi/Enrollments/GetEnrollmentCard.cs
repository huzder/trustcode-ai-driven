using Common.Caching;
using DataAccessLayer.Repositories;
using DataAccessLayer.UnitOfWork;
using MediatR;
using StackExchange.Redis;

namespace WebApi.Enrollments;

public sealed record GetEnrollmentCard(long Id, long UserId) : IRequest<EnrollmentCard?>;

public sealed class GetEnrollmentCardHandler(IUnitOfWork unitOfWork, ICacheService cache)
    : IRequestHandler<GetEnrollmentCard, EnrollmentCard?>
{
    public async Task<EnrollmentCard?> Handle(GetEnrollmentCard request, CancellationToken ct)
    {
        // решение: Берём версию и проверяем владельца по БД. Изменение версии коммитится вместе с данными, без отдельной записи в Redis.
        var version = await unitOfWork.GetEnrollmentCardVersionAsync(request.Id, request.UserId, ct);
        if (version is null)
        {
            return null;
        }

        try
        {
            var cached = await cache.GetAsync<EnrollmentCard>(Key(request, version), ct);
            if (cached is not null)
            {
                return cached;
            }
        }
        catch (RedisException)
        {
            // решение: При сбое Redis возвращаем сохранённую карточку из PostgreSQL.
            return await unitOfWork.GetEnrollmentCardAsync(request.Id, request.UserId, ct);
        }

        var card = await unitOfWork.GetEnrollmentCardAsync(request.Id, request.UserId, ct);
        if (card is not null)
        {
            // решение: Публикуем под версией самого снимка, а не предварительного чтения; поздняя запись не восстанавливает старую версию.
            var snapshot = new EnrollmentCardVersion(card.Status, card.Seats, card.Class.IsCancelled,
                card.Pass.RemainingVisits, card.Pass.ValidUntil);
            try
            {
                await cache.SetAsync(Key(request, snapshot), card, ct: ct);
            }
            catch (RedisException)
            {
                return card;
            }
        }

        return card;
    }

    private static string Key(GetEnrollmentCard request, EnrollmentCardVersion version) =>
        FormattableString.Invariant($"enrollment-card:v1:{request.UserId}:{request.Id}:{version.Status}:{version.Seats}:{version.IsClassCancelled}:{version.RemainingVisits}:{version.ValidUntil.DayNumber}");
}
