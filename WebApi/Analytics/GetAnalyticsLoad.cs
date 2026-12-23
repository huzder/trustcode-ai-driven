using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Analytics;

public sealed record AnalyticsLoadRoom(long Id, string Name);

public sealed record AnalyticsLoadItem(DateOnly Date, AnalyticsLoadRoom Room,
    int ClassesCount, int TotalCapacity, int BookedSeats);

public sealed record AnalyticsLoadResponse(IReadOnlyList<AnalyticsLoadItem> Items);

public sealed record GetAnalyticsLoad(DateOnly From, DateOnly To, long? RoomId) : IRequest<AnalyticsLoadResponse>;

public sealed class GetAnalyticsLoadHandler(IUnitOfWork unitOfWork)
    : IRequestHandler<GetAnalyticsLoad, AnalyticsLoadResponse>
{
    public async Task<AnalyticsLoadResponse> Handle(GetAnalyticsLoad request, CancellationToken cancellationToken)
    {
        var totals = await unitOfWork.Class.GetRoomLoadAsync(request.From, request.To, request.RoomId, cancellationToken);
        var items = totals.Select(row => new AnalyticsLoadItem(row.Date, new AnalyticsLoadRoom(row.RoomId, row.RoomName),
            checked((int)row.ClassesCount), checked((int)row.TotalCapacity), checked((int)row.BookedSeats))).ToArray();
        return new AnalyticsLoadResponse(items);
    }
}
