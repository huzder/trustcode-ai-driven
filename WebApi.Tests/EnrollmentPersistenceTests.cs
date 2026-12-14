using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public class EnrollmentPersistenceTests
{
    private static readonly DateTime CreatedAt = new(2030, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task PersistsThreeSeatsAndDebitsThreeVisits()
    {
        using var factory = new ApiApplicationFactory();
        var fixture = await PrepareAsync(factory.Services);

        long enrollmentId;
        using (var scope = factory.Services.CreateScope())
        {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var enrollment = await unitOfWork.TryCreateEnrollmentAsync(
                fixture.ClassId, fixture.ClientId, fixture.PassId, 3, CreatedAt);
            Assert.IsNotNull(enrollment);
            enrollmentId = enrollment!.Id;
        }

        var state = await ReadStateAsync(factory.Services, fixture);
        Assert.IsNotNull(state.ClientEnrollment);
        Assert.AreEqual(enrollmentId, state.ClientEnrollment!.Id);
        Assert.AreEqual(3, state.ClientEnrollment.Seats);
        Assert.AreEqual(CreatedAt, state.ClientEnrollment.CreatedAt);
        Assert.AreEqual(7, state.OccupiedSeats);
        Assert.AreEqual(4, state.RemainingVisits);
    }

    [TestMethod]
    public async Task FailedDebitLeavesStateUnchanged()
    {
        using var factory = new ApiApplicationFactory();
        var fixture = await PrepareAsync(factory.Services);

        using (var scope = factory.Services.CreateScope())
        {
            var options = new DbContextOptionsBuilder<ClubDbContext>(
                    scope.ServiceProvider.GetRequiredService<DbContextOptions<ClubDbContext>>())
                .AddInterceptors(new RejectPreparedDebit())
                .Options;
            await using var db = new ClubDbContext(options);
            IUnitOfWork unitOfWork = new UnitOfWork(db);

            await Assert.ThrowsExceptionAsync<DbUpdateConcurrencyException>(async () =>
            {
                await unitOfWork.TryCreateEnrollmentAsync(
                    fixture.ClassId, fixture.ClientId, fixture.PassId, 3, CreatedAt);
            });
        }

        var state = await ReadStateAsync(factory.Services, fixture);
        Assert.IsNull(state.ClientEnrollment);
        Assert.AreEqual(4, state.OccupiedSeats);
        Assert.AreEqual(7, state.RemainingVisits);
    }

    private static async Task<Fixture> PrepareAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var roomId = await db.Rooms.OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
        var otherUserId = await db.Users.OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();

        var client = new User
        {
            Email = $"enrollment-{Guid.NewGuid():N}@example.com",
            PasswordHash = "not-used-for-login",
            Role = "user",
            CreatedAt = CreatedAt.AddDays(-2)
        };
        var scheduledClass = new Class
        {
            RoomId = roomId,
            Title = "Enrollment persistence test",
            StartsAt = CreatedAt.AddDays(1),
            DurationMinutes = 60,
            Capacity = 10
        };
        db.AddRange(client, scheduledClass);
        await db.SaveChangesAsync();

        var pass = new Pass
        {
            UserId = client.Id,
            RemainingVisits = 7,
            ValidUntil = DateOnly.FromDateTime(CreatedAt.AddDays(30))
        };
        db.AddRange(pass, new Enrollment
        {
            ClassId = scheduledClass.Id,
            UserId = otherUserId,
            Seats = 4,
            Status = "active",
            CreatedAt = CreatedAt.AddDays(-1)
        });
        await db.SaveChangesAsync();

        return new Fixture(scheduledClass.Id, client.Id, pass.Id);
    }

    private static async Task<SavedState> ReadStateAsync(IServiceProvider services, Fixture fixture)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var enrollments = db.Enrollments.AsNoTracking().Where(x => x.ClassId == fixture.ClassId);
        var clientEnrollment = await enrollments.SingleOrDefaultAsync(x => x.UserId == fixture.ClientId);
        var occupiedSeats = await enrollments.Where(x => x.Status == "active").SumAsync(x => x.Seats);
        var remainingVisits = await db.Passes.Where(x => x.Id == fixture.PassId)
            .Select(x => x.RemainingVisits).SingleAsync();
        return new SavedState(clientEnrollment, occupiedSeats, remainingVisits);
    }

    private sealed class RejectPreparedDebit : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            var enrollment = tracker.Entries<Enrollment>().Single();
            Assert.AreEqual(EntityState.Added, enrollment.State);
            Assert.AreEqual(3, enrollment.Entity.Seats);

            var balance = tracker.Entries<Pass>().Single().Property(x => x.RemainingVisits);
            Assert.AreEqual(7, balance.OriginalValue);
            Assert.AreEqual(4, balance.CurrentValue);
            balance.OriginalValue = 8;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed record Fixture(long ClassId, long ClientId, long PassId);

    private sealed record SavedState(Enrollment? ClientEnrollment, int OccupiedSeats, int RemainingVisits);
}
