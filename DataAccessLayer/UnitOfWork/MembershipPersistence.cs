using System.Data;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.UnitOfWork;

public sealed record EnrollmentWriteReceipt(long Id, long ClassId, string Status, int Seats, DateTime CreatedAt);

public sealed record EnrollmentWriteResult(EnrollmentWriteReceipt? Receipt, string? Reason)
{
    internal static EnrollmentWriteResult Rejected(string reason) => new(null, reason);

    internal static EnrollmentWriteResult Saved(Enrollment enrollment) => new(
        new EnrollmentWriteReceipt(enrollment.Id, enrollment.ClassId, enrollment.Status,
            enrollment.Seats, enrollment.CreatedAt), null);
}

public static partial class EnrollmentPersistence
{
    public static async Task<EnrollmentWriteResult> CreateWithMembershipAsync(
        this IUnitOfWork unitOfWork, long classId, long userId, int seats,
        DateTimeOffset requestTime, CancellationToken ct = default)
    {
        if (seats <= 0)
        {
            return EnrollmentWriteResult.Rejected("invalid-seats");
        }

        var db = unitOfWork.DbContext;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (!await unitOfWork.Class.LockForBookingAsync(classId, ct))
        {
            return EnrollmentWriteResult.Rejected("class-not-found");
        }

        var scheduled = await unitOfWork.Class.ReadForBookingAsync(classId, ct);
        var blocked = ClassConflict(scheduled, requestTime);
        if (blocked is not null)
        {
            return EnrollmentWriteResult.Rejected(blocked);
        }

        var occupied = await unitOfWork.Enrollment.CountOccupiedSeatsAsync(classId, ct);
        if (occupied + seats > scheduled.Capacity)
        {
            return EnrollmentWriteResult.Rejected("capacity-exceeded");
        }

        var pass = await unitOfWork.Pass.LockForBookingAsync(userId, ct);
        await db.Entry(pass).ReloadAsync(ct);
        var rejection = DebitConflict(pass, seats, requestTime);
        if (rejection is not null)
        {
            return EnrollmentWriteResult.Rejected(rejection);
        }

        var enrollment = await SaveNewEnrollmentAsync(unitOfWork, pass, classId, userId,
            seats, requestTime.UtcDateTime, transaction, ct);
        return EnrollmentWriteResult.Saved(enrollment);
    }

    public static async Task<EnrollmentWriteResult> ChangeSeatsWithMembershipAsync(
        this IUnitOfWork unitOfWork, long enrollmentId, long userId, int requestedSeats,
        DateTimeOffset requestTime, CancellationToken ct = default)
    {
        if (requestedSeats <= 0)
        {
            return EnrollmentWriteResult.Rejected("invalid-seats");
        }

        var db = unitOfWork.DbContext;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var classId = await unitOfWork.Enrollment.FindOwnedClassIdAsync(enrollmentId, userId, ct);
        if (classId is null || !await unitOfWork.Class.LockForBookingAsync(classId.Value, ct))
        {
            return EnrollmentWriteResult.Rejected("enrollment-not-found");
        }

        var enrollment = await unitOfWork.Enrollment.FindOwnedForChangeAsync(enrollmentId, userId, ct);
        if (enrollment is null)
        {
            return EnrollmentWriteResult.Rejected("enrollment-not-found");
        }

        await db.Entry(enrollment).ReloadAsync(ct);
        if (db.Entry(enrollment).State == EntityState.Detached || enrollment.Status is not ("active" or "cancelled"))
        {
            return EnrollmentWriteResult.Rejected("enrollment-not-found");
        }

        // решение: Для уже отменённой брони сохраняем приоритет её собственного состояния.
        if (enrollment.Status == "cancelled")
        {
            return EnrollmentWriteResult.Rejected("enrollment-cancelled");
        }

        var scheduled = await unitOfWork.Class.ReadForBookingAsync(classId.Value, ct);
        var blocked = ClassConflict(scheduled, requestTime);
        if (blocked is not null)
        {
            return EnrollmentWriteResult.Rejected(blocked);
        }

        var delta = requestedSeats - enrollment.Seats;
        if (delta == 0)
        {
            return EnrollmentWriteResult.Saved(enrollment);
        }

        if (delta > 0)
        {
            var occupied = await unitOfWork.Enrollment.CountOccupiedSeatsAsync(classId.Value, ct);
            if (occupied + delta > scheduled.Capacity)
            {
                return EnrollmentWriteResult.Rejected("capacity-exceeded");
            }
        }

        var pass = await unitOfWork.Pass.LockForBookingAsync(userId, ct);
        await db.Entry(pass).ReloadAsync(ct);
        if (delta > 0 && DebitConflict(pass, delta, requestTime) is { } rejection)
        {
            return EnrollmentWriteResult.Rejected(rejection);
        }

        var oldSeats = enrollment.Seats;
        var oldVisits = pass.RemainingVisits;
        try
        {
            enrollment.Seats = requestedSeats;
            pass.RemainingVisits = checked(oldVisits - delta);
            await unitOfWork.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return EnrollmentWriteResult.Saved(enrollment);
        }
        catch
        {
            enrollment.Seats = oldSeats;
            pass.RemainingVisits = oldVisits;
            db.Entry(enrollment).State = EntityState.Unchanged;
            db.Entry(pass).State = EntityState.Unchanged;
            throw;
        }
    }

    // решение: Если одновременно применимы обе причины, отмена занятия важнее наступления времени начала.
    private static string? ClassConflict(Class scheduled, DateTimeOffset requestTime) =>
        scheduled.IsCancelled ? "class-cancelled" : scheduled.HasStarted(requestTime.UtcDateTime) ? "class-started" : null;

    private static string? DebitConflict(Pass pass, int requiredVisits, DateTimeOffset requestTime)
    {
        // решение: При двух одновременных причинах отказа сначала сообщаем об истечении срока.
        if (DateOnly.FromDateTime(requestTime.UtcDateTime) > pass.ValidUntil)
        {
            return "pass-expired";
        }

        return pass.RemainingVisits < requiredVisits ? "pass-exhausted" : null;
    }
}
