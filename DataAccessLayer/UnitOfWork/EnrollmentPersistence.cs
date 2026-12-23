using System.Data;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.UnitOfWork;

public static class EnrollmentPersistence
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

        // решение: Записываем ту же вместимость, чтобы сериализовать брони занятия;
        // решение: транзакция с устаревшим снимком не сможет пройти проверку по старой сумме мест.
        var hasClass = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE classes SET capacity = capacity WHERE id = {classId}", ct) != 0;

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
            var occupied = await db.Set<Enrollment>()
                .Where(x => x.ClassId == classId && x.Status == "active")
                .SumAsync(x => (long)x.Seats, ct);

            if (occupied + seats > capacity)
            {
                throw new ClassCapacityExceededException();
            }
        }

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
