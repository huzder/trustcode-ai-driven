using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.Repositories;

internal static class ClassCancellationQueries
{
    internal static async Task<bool> MarkCancelledAsync(this IClassRepository repository, long classId,
        CancellationToken ct)
    {
        // решение: UPDATE берёт ту же блокировку строки, что и операции бронирования; повтор не меняет состояние.
        return await repository.Query().IgnoreQueryFilters().Where(x => x.Id == classId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.IsCancelled, true), ct) != 0;
    }

    internal static Task<Enrollment?> ReadOwnedBookingAsync(this IEnrollmentRepository repository,
        long id, long userId, CancellationToken ct) => repository.Query().AsNoTracking()
        .SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId &&
            (x.Status == "active" || x.Status == "cancelled"), ct);

    private const long FullRefundStamp = 9_970;
    private const long NoRefundStamp = 9_980;

    // решение: Без миграции резервируем две микросекундные метки внутри миллисекунды cancelled_at.
    // решение: Места отменённой брони неизменны; строка без метки полного возврата воспроизводит нулевой возврат.
    internal static int ReadCancellationRefund(this Enrollment booking) =>
        booking.CancelledAt is { } cancelledAt && cancelledAt.Ticks % TimeSpan.TicksPerMillisecond == FullRefundStamp
            ? booking.Seats
            : 0;

    internal static Task<int> MarkBookingCancelledAsync(this IEnrollmentRepository repository,
        long id, DateTime now, int refundedVisits, CancellationToken ct)
    {
        var stamp = refundedVisits == 0 ? NoRefundStamp : FullRefundStamp;
        var cancelledAt = now.AddTicks(stamp - now.Ticks % TimeSpan.TicksPerMillisecond);
        return repository.Query().Where(x => x.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, "cancelled")
                .SetProperty(x => x.CancelledAt, (DateTime?)cancelledAt), ct);
    }

    internal static Task<List<Enrollment>> ReadWaitlistHeadAsync(this IEnrollmentRepository repository,
        long classId, int limit, CancellationToken ct) => repository.Query().AsNoTracking()
        .Where(x => x.ClassId == classId && x.Status == "waitlist")
        .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(limit).ToListAsync(ct);

    internal static Task<bool> HasWaitingAsync(this IEnrollmentRepository repository, long classId, long userId,
        CancellationToken ct) => repository.Query().AnyAsync(x =>
            x.ClassId == classId && x.UserId == userId && x.Status == "waitlist", ct);

    internal static Task<int> CountWaitingAheadAsync(this IEnrollmentRepository repository, Enrollment entry,
        CancellationToken ct) => repository.Query().CountAsync(x => x.ClassId == entry.ClassId &&
            x.Status == "waitlist" && (x.CreatedAt < entry.CreatedAt ||
                (x.CreatedAt == entry.CreatedAt && x.Id < entry.Id)), ct);

    internal static Task<string?> ReadOwnedWaitlistStatusAsync(this IEnrollmentRepository repository, long id,
        long userId, CancellationToken ct) => repository.Query().Where(x => x.Id == id && x.UserId == userId &&
            (x.Status == "waitlist" || x.Status == "waitlist-left" || x.Status == "waitlist-promoted"))
        .Select(x => x.Status).SingleOrDefaultAsync(ct);

    internal static Task<int> SetWaitlistTerminalStatusAsync(this IEnrollmentRepository repository, long id,
        string status, CancellationToken ct) => repository.Query().Where(x => x.Id == id && x.Status == "waitlist")
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, status), ct);

    internal static async Task<Pass?> TryLockVisitBalanceAsync(this IPassRepository repository, long userId,
        CancellationToken ct)
    {
        var query = repository.Query().Where(x => x.UserId == userId);
        if (await query.ExecuteUpdateAsync(update => update.SetProperty(x => x.RemainingVisits, x => x.RemainingVisits), ct) == 0)
        {
            return null;
        }

        return await query.AsNoTracking().SingleAsync(ct);
    }

    internal static Task<int> SetVisitBalanceAsync(this IPassRepository repository, Pass pass, CancellationToken ct) =>
        repository.Query().Where(x => x.Id == pass.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.RemainingVisits, pass.RemainingVisits), ct);
}
