using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.Repositories;

public sealed record ScheduleItem(long Id, string Title, DateTime StartsAt, int DurationMinutes, int Capacity, long RoomId)
{
    public long FreeSeats { get; init; }
    public long MySeats { get; init; }
}

public sealed record LoadItem(DateOnly Date, long RoomId, int ClassCount, long Capacity, long OccupiedSeats)
{
    public long BookedSeats => OccupiedSeats;
}

public sealed record ScheduleRoom(long Id, string Name);

public sealed record SchedulePageItem(long ClassId, string Title, DateTime StartsAt, int DurationMinutes,
    ScheduleRoom Room, int Capacity, int FreeSeats, int MySeats);

public static class ClassReadQueries
{
    public static Task<List<SchedulePageItem>> GetSchedulePageAsync(this IUnitOfWork unitOfWork,
        DateTime fromUtc, DateTime toUtc, long? roomId, long userId, int scanPosition, int take, CancellationToken ct)
    {
        var active = unitOfWork.Enrollment.Query().Where(x => x.Status == "active");
        // решение: Позиция относится к актуальной выборке; равные времена упорядочиваем по идентификатору.
        return InPeriod(unitOfWork.Class, fromUtc, toUtc, roomId)
            .OrderBy(x => x.StartsAt).ThenBy(x => x.Id)
            .Skip(scanPosition).Take(take)
            .Select(x => new SchedulePageItem(x.Id, x.Title, x.StartsAt, x.DurationMinutes,
                new ScheduleRoom(x.RoomId, x.Room.Name), x.Capacity,
                (int)Math.Max(0L, (long)x.Capacity -
                    (active.Where(e => e.ClassId == x.Id).Sum(e => (long?)e.Seats) ?? 0L)),
                (int)(active.Where(e => e.ClassId == x.Id && e.UserId == userId).Sum(e => (long?)e.Seats) ?? 0L)))
            .ToListAsync(ct);
    }
    public static Task<List<ScheduleItem>> GetScheduleAsync(this IClassRepository repository,
        DateTime fromUtc, DateTime toUtc, long? roomId, CancellationToken ct) =>
        InPeriod(repository, fromUtc, toUtc, roomId).OrderBy(x => x.StartsAt).ThenBy(x => x.Id)
            .Select(x => new ScheduleItem(x.Id, x.Title, x.StartsAt, x.DurationMinutes, x.Capacity, x.RoomId))
            .ToListAsync(ct);

    public static Task<List<ScheduleItem>> GetScheduleAsync(this IUnitOfWork unitOfWork,
        DateTime fromUtc, DateTime toUtc, long? roomId, long? userId, CancellationToken ct)
    {
        var active = unitOfWork.Enrollment.Query().Where(x => x.Status == "active");
        return InPeriod(unitOfWork.Class, fromUtc, toUtc, roomId).OrderBy(x => x.StartsAt).ThenBy(x => x.Id)
            .Select(x => new ScheduleItem(x.Id, x.Title, x.StartsAt, x.DurationMinutes, x.Capacity, x.RoomId)
            {
                FreeSeats = Math.Max(0L, (long)x.Capacity -
                    (active.Where(e => e.ClassId == x.Id).Sum(e => (long?)e.Seats) ?? 0L)),
                MySeats = userId == null ? 0L :
                    (active.Where(e => e.ClassId == x.Id && e.UserId == userId).Sum(e => (long?)e.Seats) ?? 0L)
            })
            .ToListAsync(ct);
    }

    public static async Task<List<LoadItem>> GetLoadAsync(this IUnitOfWork unitOfWork, DateTime fromUtc,
        DateTime? exclusiveEndUtc, long? roomId, CancellationToken ct)
    {
        var classes = InPeriod(unitOfWork.Class, fromUtc, exclusiveEndUtc, roomId);
        var totals = from scheduled in classes
                     group scheduled by new { Day = scheduled.StartsAt.Date, scheduled.RoomId } into days
                     select new { days.Key.Day, days.Key.RoomId, ClassCount = days.Count(), Capacity = days.Sum(x => (long)x.Capacity) };
        var booked = from scheduled in classes
                     join booking in unitOfWork.Enrollment.Query().Where(x => x.Status == "active")
                         on scheduled.Id equals booking.ClassId
                     group booking by new { Day = scheduled.StartsAt.Date, scheduled.RoomId } into days
                     select new { days.Key.Day, days.Key.RoomId, Seats = days.Sum(x => (long?)x.Seats) };

        var rows = await (from total in totals
                          join bookings in booked on new { total.Day, total.RoomId }
                              equals new { bookings.Day, bookings.RoomId } into byRoomAndDay
                          from occupied in byRoomAndDay.DefaultIfEmpty()
                          orderby total.Day, total.RoomId
                          select new { total.Day, total.RoomId, total.ClassCount, total.Capacity, OccupiedSeats = occupied!.Seats ?? 0L })
            .ToListAsync(ct);

        return rows.Select(x => new LoadItem(DateOnly.FromDateTime(x.Day), x.RoomId, x.ClassCount, x.Capacity, x.OccupiedSeats))
            .ToList();
    }

    private static IQueryable<Class> InPeriod(IClassRepository repository, DateTime fromUtc,
        DateTime? exclusiveEndUtc, long? roomId)
    {
        var classes = repository.Query().AsNoTracking().Where(x => !x.IsCancelled && x.StartsAt >= fromUtc);
        if (exclusiveEndUtc is { } end)
        {
            classes = classes.Where(x => x.StartsAt < end);
        }

        if (roomId is { } filterRoomId)
        {
            classes = classes.Where(x => x.RoomId == filterRoomId);
        }

        return classes;
    }
}
