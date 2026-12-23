using DataAccessLayer.Repositories;
using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Enrollments;

public sealed record GetEnrollmentCard(long Id, long UserId) : IRequest<EnrollmentCard?>;

public sealed class GetEnrollmentCardHandler(IUnitOfWork unitOfWork)
    : IRequestHandler<GetEnrollmentCard, EnrollmentCard?>
{
    public Task<EnrollmentCard?> Handle(GetEnrollmentCard request, CancellationToken ct)
    {
        // решение: Читаем карточку одним запросом без кэша, чтобы изменения общего остатка были видны во всех карточках.
        return unitOfWork.GetEnrollmentCardAsync(request.Id, request.UserId, ct);
    }
}
