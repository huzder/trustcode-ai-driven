using System.Data;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.UnitOfWork;

public sealed record BookingCancellationReceipt(long Id, string Status, int Seats, int RefundedVisits);

public sealed record BookingCancellationResult(BookingCancellationReceipt? Receipt, string? Reason);

public static partial class EnrollmentPersistence
{
    // решение: Отмена клубом — операция хранения, не HTTP-маршрут; она меняет только признак занятия.
    public static Task<bool> CancelClassAsync(this IUnitOfWork unitOfWork, long classId, CancellationToken ct = default) =>
        unitOfWork.Class.MarkCancelledAsync(classId, ct);

    public static async Task<BookingCancellationResult> CancelBookingAsync(this IUnitOfWork unitOfWork,
        long id, long userId, DateTimeOffset requestTime, CancellationToken ct = default)
    {
        await using var transaction = await unitOfWork.DbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var classId = await unitOfWork.Enrollment.FindOwnedClassIdAsync(id, userId, ct);
        if (classId is null || !await unitOfWork.LockWaitlistPublicationAsync(classId.Value, ct) ||
            !await unitOfWork.Class.LockForBookingAsync(classId.Value, ct))
        {
            return new(null, "enrollment-not-found");
        }

        var booking = await unitOfWork.Enrollment.ReadOwnedBookingAsync(id, userId, ct);
        if (booking is null)
        {
            return new(null, "enrollment-not-found");
        }

        if (booking.Status == "cancelled")
        {
            return new(new BookingCancellationReceipt(id, booking.Status, booking.Seats, booking.ReadCancellationRefund()), null);
        }

        var scheduled = await unitOfWork.Class.ReadForBookingAsync(classId.Value, ct);
        var now = requestTime.UtcDateTime;
        if (!scheduled.IsCancelled && scheduled.HasStarted(now))
        {
            return new(null, "class-started");
        }

        var startsAt = new DateTimeOffset(DateTime.SpecifyKind(scheduled.StartsAt, DateTimeKind.Utc));
        var refunded = scheduled.IsCancelled || startsAt - requestTime >= TimeSpan.FromHours(2) ? booking.Seats : 0;
        // решение: Отменённое клубом занятие оставляет существующую очередь нетронутой.
        var candidates = scheduled.IsCancelled
            ? new List<Enrollment>()
            : await FindPromotionCandidatesAsync(unitOfWork, scheduled, booking.Seats, ct);

        var userIds = candidates.Select(x => x.UserId);
        if (refunded > 0)
        {
            userIds = userIds.Append(userId);
        }

        var passes = new Dictionary<long, Pass>();
        // решение: После занятия блокируем абонементы в общем порядке, чтобы распределения на разных занятиях не заблокировали друг друга.
        foreach (var candidateUserId in userIds.Distinct().OrderBy(x => x))
        {
            if (await unitOfWork.Pass.TryLockVisitBalanceAsync(candidateUserId, ct) is { } pass)
            {
                passes.Add(candidateUserId, pass);
            }
        }

        var changedPasses = new HashSet<long>();
        if (refunded > 0)
        {
            var ownerPass = passes[userId];
            ownerPass.RemainingVisits = checked(ownerPass.RemainingVisits + refunded);
            changedPasses.Add(userId);
        }

        var newBookings = new List<Enrollment>();
        try
        {
            await unitOfWork.Enrollment.MarkBookingCancelledAsync(id, now, refunded, ct);
            foreach (var candidate in candidates)
            {
                if (!passes.TryGetValue(candidate.UserId, out var pass) || DebitConflict(pass, candidate.Seats, requestTime) is not null)
                {
                    break;
                }

                // решение: Ожидание сохраняет свой id и терминальное состояние; обычная бронь получает отдельный id.
                var promoted = new Enrollment
                {
                    UserId = candidate.UserId, ClassId = candidate.ClassId, Seats = candidate.Seats,
                    Status = "active", CreatedAt = now
                };
                newBookings.Add(promoted);
                await unitOfWork.Enrollment.CreateAsync(promoted, ct);
                await unitOfWork.Enrollment.SetWaitlistTerminalStatusAsync(candidate.Id, "waitlist-promoted", ct);
                pass.RemainingVisits -= candidate.Seats;
                changedPasses.Add(candidate.UserId);
            }

            if (newBookings.Count > 0)
            {
                await unitOfWork.SaveChangesAsync(ct);
            }

            foreach (var changedUserId in changedPasses)
            {
                await unitOfWork.Pass.SetVisitBalanceAsync(passes[changedUserId], ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            foreach (var promoted in newBookings)
            {
                unitOfWork.DbContext.Entry(promoted).State = EntityState.Detached;
            }

            throw;
        }
        return new(new BookingCancellationReceipt(id, "cancelled", booking.Seats, refunded), null);
    }

    private static async Task<List<Enrollment>> FindPromotionCandidatesAsync(IUnitOfWork unitOfWork,
        Class scheduled, int releasedSeats, CancellationToken ct)
    {
        var occupied = await unitOfWork.Enrollment.CountOccupiedSeatsAsync(scheduled.Id, ct);
        var available = scheduled.Capacity - occupied + releasedSeats;
        if (available <= 0)
        {
            return [];
        }

        var head = await unitOfWork.Enrollment.ReadWaitlistHeadAsync(scheduled.Id, (int)Math.Min(available, int.MaxValue), ct);
        var count = 0;
        while (count < head.Count && head[count].Seats <= available)
        {
            available -= head[count].Seats;
            count++;
        }

        head.RemoveRange(count, head.Count - count);
        return head;
    }
}
