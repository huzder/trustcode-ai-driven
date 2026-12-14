using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.Repositories;

internal static class EnrollmentPassQueries
{
    internal static Task<Pass?> FindForEnrollmentAsync(
        this IPassRepository repository,
        long passId,
        long userId,
        int seats,
        CancellationToken ct)
    {
        return repository.Query().AsTracking().FirstOrDefaultAsync(
            pass => pass.Id == passId && pass.UserId == userId && pass.RemainingVisits >= seats,
            ct);
    }
}
