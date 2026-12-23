using DataAccessLayer.Repositories;
using DataAccessLayer.UnitOfWork;
using MediatR;

namespace WebApi.Classes;

public sealed record SchedulePage(IReadOnlyList<SchedulePageItem> Items, string? ContinuationToken);

public sealed record GetSchedulePage(long UserId, ScheduleCursor Cursor) : IRequest<SchedulePage>;

public sealed class GetSchedulePageHandler(IUnitOfWork unitOfWork, ScheduleContinuationTokens tokens)
    : IRequestHandler<GetSchedulePage, SchedulePage>
{
    public async Task<SchedulePage> Handle(GetSchedulePage request, CancellationToken ct)
    {
        var cursor = request.Cursor;
        var items = await unitOfWork.GetSchedulePageAsync(cursor.From, cursor.To, cursor.RoomId, request.UserId,
            cursor.ScanPosition, cursor.Limit + 1, ct);
        if (items.Count <= cursor.Limit)
        {
            // решение: Конец выборки обозначаем null, в том числе на пустой странице продолжения.
            return new SchedulePage(items, null);
        }

        items.RemoveAt(cursor.Limit);
        return new SchedulePage(items, tokens.Write(cursor with { ScanPosition = cursor.ScanPosition + items.Count }));
    }
}
