using System.Data;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.UnitOfWork;

public sealed record WaitlistReceipt(long Id, long ClassId, int Seats, int Position, DateTime CreatedAt);

public sealed partial record WaitlistWriteResult(WaitlistReceipt? Receipt, string? Reason);

public sealed record WaitlistLeaveReceipt(long Id, string Status);

public static partial class EnrollmentPersistence
{
    public static async Task<bool> LockWaitlistPublicationAsync(this IUnitOfWork unitOfWork, long classId,
        CancellationToken ct = default)
    {
        // решение: Строка зала служит барьером выдачи позиции без миграции; порядок блокировок: зал, занятие, абонементы.
        if (unitOfWork.DbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Waitlist publication requires a transaction.");
        }

        var scheduled = unitOfWork.Class.Query().IgnoreQueryFilters().Where(x => x.Id == classId);
        return await unitOfWork.Room.Query().Where(room => scheduled.Any(x => x.RoomId == room.Id))
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Name, x => x.Name), ct) != 0;
    }

    public static async Task<WaitlistLeaveReceipt?> LeaveWaitlistAsync(this IUnitOfWork unitOfWork,
        long id, long userId, CancellationToken ct = default)
    {
        await using var transaction = await unitOfWork.DbContext.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var classId = await unitOfWork.Enrollment.FindOwnedClassIdAsync(id, userId, ct);
        if (classId is null || !await unitOfWork.LockWaitlistPublicationAsync(classId.Value, ct) ||
            !await unitOfWork.Class.LockForBookingAsync(classId.Value, ct))
        {
            return null;
        }

        var status = await unitOfWork.Enrollment.ReadOwnedWaitlistStatusAsync(id, userId, ct);
        if (status is null)
        {
            return null;
        }

        if (status == "waitlist")
        {
            await unitOfWork.Enrollment.SetWaitlistTerminalStatusAsync(id, "waitlist-left", ct);
            await transaction.CommitAsync(ct);
        }

        return new WaitlistLeaveReceipt(id, "cancelled");
    }

    public static async Task<WaitlistWriteResult> JoinWaitlistAsync(this IUnitOfWork unitOfWork,
        long classId, long userId, int seats, DateTimeOffset now, CancellationToken ct = default)
    {
        if (seats < 1)
        {
            return new(null, "invalid-seats");
        }

        await using var transaction = await unitOfWork.DbContext.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (!await unitOfWork.Class.LockForBookingAsync(classId, ct))
        {
            return new(null, "class-not-found");
        }

        var scheduled = await unitOfWork.Class.ReadForBookingAsync(classId, ct);
        if (ClassConflict(scheduled, now) is { } conflict)
        {
            return new(null, conflict);
        }

        // решение: После отмены и начала проверяем своё ожидание раньше наличия мест.
        if (await unitOfWork.Enrollment.HasWaitingAsync(classId, userId, ct))
        {
            return new(null, "already-waiting");
        }

        var occupied = await unitOfWork.Enrollment.CountOccupiedSeatsAsync(classId, ct);
        if (Math.Max(0L, scheduled.Capacity - occupied) >= seats)
        {
            return new(null, "seats-available");
        }

        var entry = new Enrollment
        {
            ClassId = classId, UserId = userId, Seats = seats, Status = "waitlist", CreatedAt = now.UtcDateTime
        };
        await unitOfWork.Enrollment.CreateAsync(entry, ct);
        await unitOfWork.SaveChangesAsync(ct);
        var position = checked(1 + await unitOfWork.Enrollment.CountWaitingAheadAsync(entry, ct));
        await transaction.CommitAsync(ct);
        return new(new WaitlistReceipt(entry.Id, entry.ClassId, entry.Seats, position, entry.CreatedAt), null);
    }
}
