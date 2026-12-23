using Common.Database.Repositories.Generic;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.Repositories;

public class ClassRepository : GenericRepository<Class>, IClassRepository
{
    public ClassRepository(DbSet<Class> dbSet)
        : base(dbSet)
    {
    }

    public async Task<Class?> GetWithEnrollmentsAsync(long id, CancellationToken ct = default)
    {
        return await _dbSet
            .Include(x => x.Enrollments)
            .FirstOrDefaultAsync(x => x.Id == id && !x.IsCancelled, ct);
    }

    public async Task<IReadOnlyList<RoomLoadTotals>> GetRoomLoadAsync(DateOnly from, DateOnly to, long? roomId,
        CancellationToken ct = default)
    {
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var classes = _dbSet.AsNoTracking().Where(x => !x.IsCancelled && x.StartsAt >= start);
        if (to < DateOnly.MaxValue)
        {
            var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            classes = classes.Where(x => x.StartsAt < end);
        }

        if (roomId is { } id)
        {
            classes = classes.Where(x => x.RoomId == id);
        }

        var perClass = classes.Select(x => new
        {
            Date = DateOnly.FromDateTime(x.StartsAt),
            x.RoomId,
            RoomName = x.Room.Name,
            x.Capacity,
            BookedSeats = x.Enrollments.Where(e => e.Status == "active").Sum(e => (long?)e.Seats) ?? 0L
        });

        return await perClass
            .GroupBy(x => new { x.Date, x.RoomId, x.RoomName })
            .OrderBy(group => group.Key.Date)
            .ThenBy(group => group.Key.RoomId)
            .Select(group => new RoomLoadTotals(group.Key.Date, group.Key.RoomId, group.Key.RoomName,
                group.LongCount(), group.Sum(x => (long)x.Capacity), group.Sum(x => x.BookedSeats)))
            .ToListAsync(ct);
    }
}
