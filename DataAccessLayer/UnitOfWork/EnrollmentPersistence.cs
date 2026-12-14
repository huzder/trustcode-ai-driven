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

        var pass = await unitOfWork.Pass.FindForEnrollmentAsync(passId, userId, seats, ct);
        if (pass is null || pass.UserId != userId || pass.RemainingVisits < seats)
        {
            return null;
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
