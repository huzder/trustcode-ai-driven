using DataAccessLayer.Repositories;
using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Classes;

public sealed record ReadSchedule(DateTime FromUtc, DateTime ToUtc, long? RoomId) : IRequest<List<ScheduleItem>>
{
    public long? UserId { get; init; }
}

public sealed record ReadLoad(DateOnly From, DateOnly To, long? RoomId) : IRequest<List<LoadItem>>;

public sealed class ClassReadHandler(IUnitOfWork unitOfWork) : IRequestHandler<ReadSchedule, List<ScheduleItem>>,
    IRequestHandler<ReadLoad, List<LoadItem>>
{
    public Task<List<ScheduleItem>> Handle(ReadSchedule request, CancellationToken ct) =>
        unitOfWork.GetScheduleAsync(request.FromUtc, request.ToUtc, request.RoomId, request.UserId, ct);

    public Task<List<LoadItem>> Handle(ReadLoad request, CancellationToken ct)
    {
        // решение: Включаем дату to целиком, не вычисляя следующий день для максимальной даты.
        DateTime? end = request.To == DateOnly.MaxValue ? null : AtUtcMidnight(request.To.AddDays(1));
        return unitOfWork.GetLoadAsync(AtUtcMidnight(request.From), end, request.RoomId, ct);
    }

    private static DateTime AtUtcMidnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
