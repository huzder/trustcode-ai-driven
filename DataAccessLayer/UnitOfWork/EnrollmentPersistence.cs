using System.Data;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DataAccessLayer.UnitOfWork;

public static partial class EnrollmentPersistence
{
    public static async Task<Enrollment?> TryCreateEnrollmentAsync(
        this IUnitOfWork unitOfWork,
        long classId,
        long userId,
        long passId,
        int seats,
        DateTime createdAt,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seats);

        var db = unitOfWork.DbContext;
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;

        var hasClass = await unitOfWork.Class.LockForBookingAsync(classId, ct);

        var pass = await unitOfWork.Pass.FindForEnrollmentAsync(passId, userId, seats, ct);
        if (pass is null || pass.UserId != userId || pass.RemainingVisits < seats)
        {
            return null;
        }

        if (hasClass)
        {
            var capacity = await db.Set<Class>().IgnoreQueryFilters()
                .Where(x => x.Id == classId)
                .Select(x => x.Capacity)
                .SingleAsync(ct);
            var occupied = await unitOfWork.Enrollment.CountOccupiedSeatsAsync(classId, ct);

            if (occupied + seats > capacity)
            {
                throw new ClassCapacityExceededException();
            }
        }

        return await SaveNewEnrollmentAsync(unitOfWork, pass, classId, userId, seats, createdAt, transaction, ct);
    }

    private static async Task<Enrollment> SaveNewEnrollmentAsync(
        IUnitOfWork unitOfWork,
        Pass pass,
        long classId,
        long userId,
        int seats,
        DateTime createdAt,
        IDbContextTransaction? transaction,
        CancellationToken ct)
    {
        var enrollment = new Enrollment
        {
            ClassId = classId,
            UserId = userId,
            Seats = seats,
            Status = "active",
            CreatedAt = createdAt
        };

        var balance = unitOfWork.DbContext.Entry(pass).Property(x => x.RemainingVisits);
        var previousVisits = balance.CurrentValue;
        var originalVisits = balance.OriginalValue;
        var wasModified = balance.IsModified;

        try
        {
            await unitOfWork.Enrollment.CreateAsync(enrollment, ct);
            balance.CurrentValue = previousVisits - seats;
            await unitOfWork.SaveChangesAsync(ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }

            return enrollment;
        }
        catch
        {
            unitOfWork.DbContext.Entry(enrollment).State = EntityState.Detached;
            balance.OriginalValue = originalVisits;
            balance.CurrentValue = previousVisits;
            balance.IsModified = wasModified;
            throw;
        }
    }
}
