using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.EntityFrameworkCore;

namespace DataAccessLayer.Repositories;

public sealed record EnrollmentCard(long Id, string Status, int Seats, DateTime CreatedAt,
    EnrollmentCardClass Class, EnrollmentCardPass Pass);

public sealed record EnrollmentCardClass(long Id, string Title, DateTime StartsAt,
    int DurationMinutes, bool IsCancelled, EnrollmentCardRoom Room);

public sealed record EnrollmentCardRoom(long Id, string Name);

public sealed record EnrollmentCardPass(int RemainingVisits, DateOnly ValidUntil);

public sealed record EnrollmentCardVersion(string Status, int Seats, bool IsClassCancelled,
    int RemainingVisits, DateOnly ValidUntil);

public static class MembershipQueries
{
    public static Task<EnrollmentCard?> GetEnrollmentCardAsync(
        this IUnitOfWork unitOfWork, long id, long userId, CancellationToken ct = default)
    {
        var cards =
            from enrollment in unitOfWork.Enrollment.Query().AsNoTracking()
            where enrollment.Id == id && enrollment.UserId == userId &&
                (enrollment.Status == "active" || enrollment.Status == "cancelled")
            join scheduled in unitOfWork.Class.Query().IgnoreQueryFilters() on enrollment.ClassId equals scheduled.Id
            join pass in unitOfWork.Pass.Query() on enrollment.UserId equals pass.UserId
            select new EnrollmentCard(enrollment.Id, enrollment.Status, enrollment.Seats, enrollment.CreatedAt,
                new EnrollmentCardClass(scheduled.Id, scheduled.Title, scheduled.StartsAt,
                    scheduled.DurationMinutes, scheduled.IsCancelled,
                    new EnrollmentCardRoom(scheduled.Room.Id, scheduled.Room.Name)),
                new EnrollmentCardPass(pass.RemainingVisits, pass.ValidUntil));

        return cards.SingleOrDefaultAsync(ct);
    }

    public static Task<EnrollmentCardVersion?> GetEnrollmentCardVersionAsync(
        this IUnitOfWork unitOfWork, long id, long userId, CancellationToken ct = default)
    {
        var versions =
            from enrollment in unitOfWork.Enrollment.Query().AsNoTracking()
            where enrollment.Id == id && enrollment.UserId == userId &&
                (enrollment.Status == "active" || enrollment.Status == "cancelled")
            join scheduled in unitOfWork.Class.Query().IgnoreQueryFilters() on enrollment.ClassId equals scheduled.Id
            join pass in unitOfWork.Pass.Query() on enrollment.UserId equals pass.UserId
            select new EnrollmentCardVersion(enrollment.Status, enrollment.Seats, scheduled.IsCancelled,
                pass.RemainingVisits, pass.ValidUntil);

        return versions.SingleOrDefaultAsync(ct);
    }

    internal static async Task<bool> LockForBookingAsync(
        this IClassRepository repository, long classId, CancellationToken ct)
    {
        // решение: EF выполняет запись прежней вместимости, чтобы сериализовать изменение мест и проверку вместимости.
        return await repository.Query().IgnoreQueryFilters().Where(x => x.Id == classId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Capacity, x => x.Capacity), ct) != 0;
    }

    internal static Task<Class> ReadForBookingAsync(
        this IClassRepository repository, long classId, CancellationToken ct) =>
        repository.Query().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == classId, ct);

    internal static Task<long> CountOccupiedSeatsAsync(
        this IEnrollmentRepository repository, long classId, CancellationToken ct) =>
        repository.Query().Where(x => x.ClassId == classId && x.Status == "active")
            .SumAsync(x => (long)x.Seats, ct);

    internal static Task<long?> FindOwnedClassIdAsync(
        this IEnrollmentRepository repository, long enrollmentId, long userId, CancellationToken ct) =>
        repository.Query().Where(x => x.Id == enrollmentId && x.UserId == userId)
            .Select(x => (long?)x.ClassId).SingleOrDefaultAsync(ct);

    internal static Task<Enrollment?> FindOwnedForChangeAsync(
        this IEnrollmentRepository repository, long enrollmentId, long userId, CancellationToken ct) =>
        repository.Query().AsTracking().SingleOrDefaultAsync(x => x.Id == enrollmentId && x.UserId == userId, ct);

    internal static async Task<Pass> LockForBookingAsync(
        this IPassRepository repository, long userId, CancellationToken ct)
    {
        var query = repository.Query().Where(x => x.UserId == userId);
        // решение: Блокируем общий абонемент после занятия и читаем остаток отдельным запросом под блокировкой.
        await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RemainingVisits, x => x.RemainingVisits), ct);
        return await query.AsTracking().SingleAsync(ct);
    }
}
