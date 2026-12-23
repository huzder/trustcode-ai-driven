using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public class GroupClassTests
{
    internal static readonly DateTime Now = new(2026, 12, 14, 14, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task CountsActiveSeatsAndRejectsOverbookingWithoutChangingState()
    {
        using var factory = new CapacityApplicationFactory();
        using var client = factory.CreateClient();

        var exactFit = await PrepareAsync(factory.Services);
        var overCapacity = await PrepareAsync(factory.Services);

        await AssertAttemptAsync(factory.Services, client, exactFit, 1, HttpStatusCode.Created);
        await AssertAttemptAsync(factory.Services, client, overCapacity, 2, HttpStatusCode.Conflict);
    }

    [TestMethod]
    public void StartBoundaryIsInclusiveAndUsesUtc()
    {
        var scheduledClass = new Class { StartsAt = ReadIsoMoment("2026-12-14T18:00:00+03:00") };

        Assert.IsFalse(scheduledClass.HasStarted(ReadIsoMoment("2026-12-14T14:59:59Z")));
        Assert.IsTrue(scheduledClass.HasStarted(ReadIsoMoment("2026-12-14T15:00:00")));
        Assert.IsTrue(scheduledClass.HasStarted(ReadIsoMoment("2026-12-14T15:00:01Z")));
    }

    private static DateTime ReadIsoMoment(string value) => JsonSerializer.Deserialize<DateTime>($"\"{value}\"");

    private static async Task AssertAttemptAsync(
        IServiceProvider services, HttpClient client, Fixture fixture, int seats, HttpStatusCode expectedStatus)
    {
        using var response = await client.PostAsJsonAsync(
            $"/_test/group-classes/{fixture.ClassId}/enrollments",
            new GroupClassBookingFixtureRequest(fixture.ClientId, fixture.PassId, seats));
        Assert.AreEqual(expectedStatus, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var scheduledClass = await db.Classes.AsNoTracking().SingleAsync(x => x.Id == fixture.ClassId);
        Assert.AreEqual(fixture.RoomId, scheduledClass.RoomId);
        Assert.AreEqual(Now.AddHours(1), scheduledClass.StartsAt);
        Assert.AreEqual(DateTimeKind.Utc, scheduledClass.StartsAt.Kind);
        Assert.AreEqual(45, scheduledClass.DurationMinutes);
        Assert.AreEqual(4, scheduledClass.Capacity);

        var saved = await db.Enrollments.AsNoTracking().Where(x => x.ClassId == fixture.ClassId)
            .OrderBy(x => x.Id).ToArrayAsync();
        CollectionAssert.AreEqual(fixture.OriginalBookings,
            saved.Where(x => x.UserId != fixture.ClientId).Select(BookingSnapshot.From).ToArray());
        var occupied = saved.Where(x => x.Status == "active").Sum(x => x.Seats);
        var balance = await db.Passes.Where(x => x.Id == fixture.PassId).Select(x => x.RemainingVisits).SingleAsync();
        var booking = saved.SingleOrDefault(x => x.UserId == fixture.ClientId);

        if (expectedStatus == HttpStatusCode.Conflict)
        {
            Assert.AreEqual("capacity-exceeded", body.RootElement.GetProperty("reason").GetString());
            Assert.IsNull(booking);
            Assert.AreEqual(3, occupied);
            Assert.AreEqual(5, balance);
        }
        else
        {
            Assert.IsNotNull(booking);
            Assert.AreEqual(booking!.Id, body.RootElement.GetProperty("id").GetInt64());
            Assert.AreEqual(1, booking.Seats);
            Assert.AreEqual("active", booking.Status);
            Assert.AreEqual(Now, booking.CreatedAt);
            Assert.AreEqual(4, occupied);
            Assert.AreEqual(4, balance);
        }
    }

    private static async Task<Fixture> PrepareAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var room = new Room { Name = $"Capacity test {Guid.NewGuid():N}" };
        var scheduledClass = new Class
        {
            Room = room,
            Title = "Capacity test",
            StartsAt = Now.AddHours(1),
            DurationMinutes = 45,
            Capacity = 4
        };
        var client = new User
        {
            Email = $"capacity-{Guid.NewGuid():N}@example.com",
            PasswordHash = "not-used-for-login",
            Role = "user",
            CreatedAt = Now.AddDays(-2)
        };
        var existingUsers = await db.Users.OrderBy(x => x.Id).Select(x => x.Id).Take(2).ToArrayAsync();
        db.AddRange(scheduledClass, client);
        await db.SaveChangesAsync();

        var pass = new Pass { UserId = client.Id, RemainingVisits = 5, ValidUntil = new DateOnly(2099, 12, 31) };
        var original = existingUsers.Select((userId, index) => new Enrollment
        {
            UserId = userId,
            ClassId = scheduledClass.Id,
            Seats = 2 - index,
            Status = "active",
            CreatedAt = Now.AddDays(-1)
        }).ToArray();
        db.Passes.Add(pass);
        db.Enrollments.AddRange(original);
        await db.SaveChangesAsync();

        return new Fixture(room.Id, scheduledClass.Id, client.Id, pass.Id,
            original.OrderBy(x => x.Id).Select(BookingSnapshot.From).ToArray());
    }

    private sealed record Fixture(long RoomId, long ClassId, long ClientId, long PassId, BookingSnapshot[] OriginalBookings);

    private sealed record BookingSnapshot(long Id, long UserId, int Seats, string Status, DateTime CreatedAt, DateTime? CancelledAt)
    {
        public static BookingSnapshot From(Enrollment enrollment) => new(
            enrollment.Id, enrollment.UserId, enrollment.Seats, enrollment.Status, enrollment.CreatedAt, enrollment.CancelledAt);
    }

    private sealed class CapacityApplicationFactory : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices((_, services) =>
            {
                services.AddControllers().AddApplicationPart(typeof(GroupClassBookingFixtureController).Assembly);
            });
        }
    }
}

public sealed record GroupClassBookingFixtureRequest(long UserId, long PassId, int Seats);

// решение: Тестовый контроллер заменяет ещё не заданный HTTP-маршрут бронирования, чтобы проверить 409 без публикации нового API.
[ApiController]
[Route("_test/group-classes/{classId:long}/enrollments")]
public sealed class GroupClassBookingFixtureController(IUnitOfWork unitOfWork) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(long classId, GroupClassBookingFixtureRequest request, CancellationToken ct)
    {
        try
        {
            var booking = await unitOfWork.TryCreateEnrollmentAsync(
                classId, request.UserId, request.PassId, request.Seats, GroupClassTests.Now, ct)
                ?? throw new InvalidOperationException("Expected a valid fixture pass.");
            return StatusCode(StatusCodes.Status201Created, new { id = booking.Id });
        }
        catch (ClassCapacityExceededException exception)
        {
            return Conflict(new { reason = exception.Reason });
        }
    }
}
