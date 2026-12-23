using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Enrollments;

namespace WebApi.Tests;

public sealed partial class MembershipTests
{
    private const string BeforeCancellationStart = "2026-09-22T09:00:00Z";
    private static readonly DateTime CancellationStart = new(2026, 9, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ReadDay = new(2096, 9, 22, 0, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task ClubCancellationPreservesBookingAndDebit()
    {
        var clock = new CancellationClock(EnrollmentRequestTime.Parse(BeforeCancellationStart));
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 3, classStartsAt: CancellationStart,
            configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var id = await f.SeedAsync(0, 2);
        var alreadyCancelled = await f.SeedAsync(0, 1, "cancelled", own: false);
        using var other = f.Authenticate(f.OtherUser);
        Assert.IsFalse((await f.CardAsync(id)).GetProperty("class").GetProperty("isCancelled").GetBoolean());
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        Assert.IsFalse(await ClubCancelAsync(f, -1));

        var card = await f.CardAsync(id);
        AssertBooking(card, "active", 2);
        AssertCancelledClass(card, f.ClassIds[0]);
        AssertPass(card, 3, "2026-09-22");
        AssertFields(card, "id", "status", "seats", "createdAt", "class", "pass");
        AssertFields(card.GetProperty("class"), "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        await f.AssertStateAsync(0, 2, 3, 2);

        clock.UtcNow = EnrollmentRequestTime.Parse("2026-09-22T13:00:00Z");
        var later = await f.CardAsync(id);
        AssertBooking(later, "active", 2);
        AssertCancelledClass(later, f.ClassIds[0]);
        AssertPass(later, 3, "2026-09-22");
        await f.AssertStateAsync(0, 2, 3, 2);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var savedCancellation = await db.Enrollments.AsNoTracking().SingleAsync(x => x.Id == alreadyCancelled);
        Assert.AreEqual("cancelled", savedCancellation.Status);
        Assert.AreEqual(1, savedCancellation.Seats);
        Assert.AreEqual((DateTime?)CreatedAt.AddHours(1), savedCancellation.CancelledAt);
        using var foreign = await other.GetAsync($"/enrollments/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [TestMethod]
    [DataRow("2026-09-22T10:00:00Z")]
    [DataRow("2026-09-22T11:59:59Z")]
    [DataRow("2026-09-22T12:00:00Z")]
    [DataRow("2026-09-22T12:00:01Z")]
    public async Task CancelledClassRefundsBeforeAtAndAfterStart(string now)
    {
        using var f = await Fixture.CreateAsync(now, 3, classStartsAt: CancellationStart);
        var id = await f.SeedAsync(0, 2);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        AssertBooking(await f.CardAsync(id), "active", 2);

        await AssertCancellationAsync(f.Client, id, 2);
        await f.AssertStateAsync(0, 0, 5, 2, "cancelled");
        var card = await f.CardAsync(id);
        AssertBooking(card, "cancelled", 2);
        AssertCancelledClass(card, f.ClassIds[0]);
        AssertPass(card, 5, "2026-09-22");
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var booking = await db.Enrollments.AsNoTracking().SingleAsync(x => x.Id == id);
        // решение: Проверяем миллисекунду запроса, внутри которой хранится метка суммы возврата.
        var expected = EnrollmentRequestTime.Parse(now).UtcDateTime;
        Assert.AreEqual((long?)(expected.Ticks / TimeSpan.TicksPerMillisecond),
            booking.CancelledAt?.Ticks / TimeSpan.TicksPerMillisecond);

        await AssertCancellationAsync(f.Client, id, 2);
        await f.AssertStateAsync(0, 0, 5, 2, "cancelled");
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task CancelledClassRefusesSeatChangesIncludingNoOp(int seats)
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 3, classStartsAt: CancellationStart);
        var id = await f.SeedAsync(0, 2);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        using var response = await f.ChangeAsync(id, seats);
        await AssertConflictAsync(response, "class-cancelled");
        await f.AssertStateAsync(0, 2, 3, 2);
    }

    [TestMethod]
    public async Task CancelledClassRejectsNewBooking()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5, capacity: 8, classStartsAt: CancellationStart);
        await f.SeedAsync(0, 2, own: false);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        using var response = await f.CreateAsync(0, 1, "new-42");
        await AssertConflictAsync(response, "class-cancelled");
        await f.AssertStateAsync(0, 2, 5, null);
        await AssertClassRowCountAsync(f, 1);
    }

    [TestMethod]
    public async Task CancelledClassRejectsNewWaitlistEntry()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5, capacity: 2, classStartsAt: CancellationStart);
        await f.SeedAsync(0, 2, own: false);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        using var response = await JoinCancellationWaitlistAsync(f.Client, f.ClassIds[0], "wait-42");
        await AssertConflictAsync(response, "class-cancelled");
        await f.AssertStateAsync(0, 2, 5, null);
        await AssertClassRowCountAsync(f, 1);
    }

    [TestMethod]
    public async Task SuccessfulBookingReplayDoesNotBookAgain()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5, classStartsAt: CancellationStart);
        using var first = await f.CreateAsync(0, 2, "book-42");
        var receipt = await ReadAsync(first, HttpStatusCode.Created);
        var id = receipt.GetProperty("id").GetInt64();
        await f.AssertStateAsync(0, 2, 3, 2);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        using var replay = await f.CreateAsync(0, 2, "book-42");
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var changedBody = await f.CreateAsync(0, 1, "book-42");
        await AssertConflictAsync(changedBody, "idempotency-body-mismatch");
        await f.AssertStateAsync(0, 2, 3, 2);
        await AssertClassRowCountAsync(f, 1);
        var card = await f.CardAsync(id);
        AssertCancelledClass(card, f.ClassIds[0]);
        AssertPass(card, 3, "2026-09-22");
    }

    [TestMethod]
    public async Task FreeingSeatsAfterClubCancellationDoesNotPromote()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 3, capacity: 2, classStartsAt: CancellationStart);
        var bookingId = await f.SeedAsync(0, 2);
        var (waiterId, entryId) = await JoinAsNewWaiterAsync(f);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        await AssertCancellationAsync(f.Client, bookingId, 2);
        await f.AssertStateAsync(0, 0, 5, 2, "cancelled");
        await AssertWaiterAsync(f, waiterId, entryId, "waitlist", 4);
        await AssertClassRowCountAsync(f, 2);
    }

    [TestMethod]
    [DataRow("2026-09-22T10:00:00Z", 2)]
    [DataRow("2026-09-22T10:00:01Z", 0)]
    public async Task OrdinaryRefundKeepsTwoHourBoundary(string now, int refund)
    {
        using var f = await Fixture.CreateAsync(now, 3, classStartsAt: CancellationStart);
        var id = await f.SeedAsync(0, 2);
        await AssertCancellationAsync(f.Client, id, refund);
        await f.AssertStateAsync(0, 0, 3 + refund, 2, "cancelled");
        var card = await f.CardAsync(id);
        AssertBooking(card, "cancelled", 2);
        Assert.IsFalse(card.GetProperty("class").GetProperty("isCancelled").GetBoolean());
        AssertPass(card, 3 + refund, "2026-09-22");
    }

    [TestMethod]
    public async Task OrdinaryCancellationPromotesInTheSameOperation()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 3, capacity: 2, classStartsAt: CancellationStart);
        var bookingId = await f.SeedAsync(0, 2);
        var (waiterId, entryId) = await JoinAsNewWaiterAsync(f);
        await AssertCancellationAsync(f.Client, bookingId, 2);
        await f.AssertStateAsync(0, 1, 5, 2, "cancelled");
        await AssertWaiterAsync(f, waiterId, entryId, "waitlist-promoted", 3);
    }

    [TestMethod]
    public async Task BookingAndClubCancellationSerializeOnTheClass()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5, classStartsAt: CancellationStart);
        var booking = f.CreateAsync(0, 2, "race-club-cancel");
        var club = ClubCancelAsync(f, f.ClassIds[0]);
        await Task.WhenAll(booking, club);
        Assert.IsTrue(await club);
        using var result = await booking;
        if (result.StatusCode == HttpStatusCode.Created)
        {
            var receipt = await ReadAsync(result, HttpStatusCode.Created);
            var card = await f.CardAsync(receipt.GetProperty("id").GetInt64());
            AssertCancelledClass(card, f.ClassIds[0]);
            await f.AssertStateAsync(0, 2, 3, 2);
        }
        else
        {
            await AssertConflictAsync(result, "class-cancelled");
            await f.AssertStateAsync(0, 0, 5, null);
        }

        using var later = await f.CreateAsync(0, 1, "after-club-cancel");
        await AssertConflictAsync(later, "class-cancelled");
    }

    [TestMethod]
    public async Task ScheduleHidesCancelledClassButKeepsOrder()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var scheduleDay = ReadDay.AddDays(2);
        var late = NewReadClass(room.Id, scheduleDay.AddHours(12), 8);
        var middle = NewReadClass(room.Id, scheduleDay.AddHours(11), 8);
        var early = NewReadClass(room.Id, scheduleDay.AddHours(10), 8);
        db.Classes.AddRange(late, middle, early);
        await db.SaveChangesAsync();
        Assert.IsTrue(await ClubCancelAsync(f, middle.Id));

        const string path = "/classes?from=2096-09-24T10:00:00Z&to=2096-09-24T13:00:00Z";
        using var response = await f.Client.GetAsync($"{path}&roomId={room.Id}");
        var items = (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("items");
        CollectionAssert.AreEqual(new[] { early.Id, late.Id }, items.EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).ToArray());
        using var empty = await f.Client.GetAsync($"{path}&roomId=-1");
        Assert.AreEqual(0, (await ReadAsync(empty, HttpStatusCode.OK)).GetProperty("items").GetArrayLength());
        using var anonymous = f.Factory.CreateClient();
        using var unauthorized = await anonymous.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [TestMethod]
    public async Task AnalyticsExcludesCancelledClassesBeforeAggregation()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 5);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var rooms = await CreateReadRoomsAsync(db, 3);
        var supported = NewReadClass(rooms[1].Id, ReadDay.AddHours(10), 8);
        var cancelled = NewReadClass(rooms[1].Id, ReadDay.AddHours(11), 10);
        var emptyAfterCancellation = NewReadClass(rooms[2].Id, ReadDay.AddHours(12), 10);
        var earlyRoom = NewReadClass(rooms[0].Id, ReadDay.AddHours(14), 6);
        var nextDay = NewReadClass(rooms[1].Id, ReadDay.AddDays(1), 5);
        var outside = NewReadClass(rooms[1].Id, ReadDay.AddDays(2), 20);
        db.Classes.AddRange(outside, nextDay, emptyAfterCancellation, cancelled, supported, earlyRoom);
        await db.SaveChangesAsync();
        db.Enrollments.AddRange(ReadFixtureBooking(supported.Id, f.UserId, 2, "active"),
            ReadFixtureBooking(supported.Id, f.OtherUser.Id, 3, "cancelled"),
            ReadFixtureBooking(cancelled.Id, f.UserId, 4, "active"));
        await db.SaveChangesAsync();
        Assert.IsTrue(await ClubCancelAsync(f, cancelled.Id));
        Assert.IsTrue(await ClubCancelAsync(f, emptyAfterCancellation.Id));

        var admin = await db.Users.AsNoTracking().FirstAsync(x => x.Role == "admin");
        using var adminClient = f.Authenticate(admin);
        const string path = "/analytics/load?from=2096-09-22&to=2096-09-23";
        using var response = await adminClient.GetAsync(path);
        var items = (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("items").EnumerateArray().ToArray();
        var keys = items.Select(x => (x.GetProperty("date").GetString(), x.GetProperty("roomId").GetInt64())).ToArray();
        CollectionAssert.AreEqual(new[] { ("2096-09-22", rooms[0].Id), ("2096-09-22", rooms[1].Id), ("2096-09-23", rooms[1].Id) }, keys);
        Assert.AreEqual(1, items[1].GetProperty("classCount").GetInt32());
        Assert.AreEqual(8L, items[1].GetProperty("capacity").GetInt64());
        Assert.AreEqual(2L, items[1].GetProperty("occupiedSeats").GetInt64());
        Assert.AreEqual(0L, items[0].GetProperty("occupiedSeats").GetInt64());
        using var empty = await adminClient.GetAsync($"{path}&roomId=-1");
        Assert.AreEqual(0, (await ReadAsync(empty, HttpStatusCode.OK)).GetProperty("items").GetArrayLength());
        using var invalid = await adminClient.GetAsync("/analytics/load?from=2096-09-22T00:00:00Z&to=2096-09-23");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var forbidden = await f.Client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var anonymous = f.Factory.CreateClient();
        using var unauthorized = await anonymous.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [TestMethod]
    public async Task ScheduleAndCancellationShareTheEnrollmentRateLimit()
    {
        using var f = await Fixture.CreateAsync(BeforeCancellationStart, 3, classStartsAt: CancellationStart);
        var id = await f.SeedAsync(0, 2);
        Assert.IsTrue(await ClubCancelAsync(f, f.ClassIds[0]));
        const string path = "/classes?from=2096-09-22T10:00:00Z&to=2096-09-22T13:00:00Z&roomId=-1";
        for (var i = 0; i < 59; i++)
        {
            using var response = await f.Client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        AssertBooking(await f.CardAsync(id), "active", 2);
        using var limited = await f.Client.PostAsync($"/enrollments/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        await f.AssertStateAsync(0, 2, 3, 2);
    }

    private static async Task<bool> ClubCancelAsync(Fixture f, long classId)
    {
        // решение: Фикстура вызывает операцию клуба напрямую вместо неописанного административного маршрута.
        using var scope = f.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CancelClassAsync(classId);
    }

    private static void AssertCancelledClass(JsonElement card, long classId)
    {
        var scheduled = card.GetProperty("class");
        Assert.AreEqual(classId, scheduled.GetProperty("id").GetInt64());
        Assert.IsTrue(scheduled.GetProperty("isCancelled").GetBoolean());
    }

    private static async Task AssertCancellationAsync(HttpClient client, long id, int refund)
    {
        using var response = await client.PostAsync($"/enrollments/{id}/cancel", null);
        var receipt = await ReadAsync(response, HttpStatusCode.OK);
        AssertFields(receipt, "id", "status", "refundedVisits");
        Assert.AreEqual(id, receipt.GetProperty("id").GetInt64());
        Assert.AreEqual("cancelled", receipt.GetProperty("status").GetString());
        Assert.AreEqual(refund, receipt.GetProperty("refundedVisits").GetInt32());
    }

    private static async Task AssertClassRowCountAsync(Fixture f, int count)
    {
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        Assert.AreEqual(count, await db.Enrollments.CountAsync(x => x.ClassId == f.ClassIds[0]));
    }

    private static async Task<HttpResponseMessage> JoinCancellationWaitlistAsync(HttpClient client, long classId, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = JsonContent.Create(new { classId, seats = 1 })
        };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<(long UserId, long EntryId)> JoinAsNewWaiterAsync(Fixture f)
    {
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var waiter = new User
        {
            Email = $"waiter-{Guid.NewGuid():N}@example.com", PasswordHash = "not-used", Role = "user", CreatedAt = CreatedAt
        };
        db.Users.Add(waiter);
        await db.SaveChangesAsync();
        db.Passes.Add(new Pass { UserId = waiter.Id, RemainingVisits = 4, ValidUntil = ValidUntil });
        await db.SaveChangesAsync();
        using var client = f.Authenticate(waiter);
        using var response = await JoinCancellationWaitlistAsync(client, f.ClassIds[0], "first-waiter");
        var receipt = await ReadAsync(response, HttpStatusCode.Created);
        AssertFields(receipt, "id", "classId", "seats", "position", "createdAt");
        Assert.AreEqual(1, receipt.GetProperty("position").GetInt32());
        return (waiter.Id, receipt.GetProperty("id").GetInt64());
    }

    private static async Task AssertWaiterAsync(Fixture f, long waiterId, long entryId, string status, int visits)
    {
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var rows = await db.Enrollments.AsNoTracking()
            .Where(x => x.ClassId == f.ClassIds[0] && x.UserId == waiterId).ToListAsync();
        var entry = rows.Single(x => x.Id == entryId);
        Assert.AreEqual(status, entry.Status);
        Assert.AreEqual(1, entry.Seats);
        if (status == "waitlist-promoted")
        {
            Assert.AreEqual(2, rows.Count);
            var booking = rows.Single(x => x.Status == "active");
            Assert.AreNotEqual(entryId, booking.Id);
            Assert.AreEqual(entry.Seats, booking.Seats);
        }
        else
        {
            Assert.AreEqual(1, rows.Count);
        }

        var pass = await db.Passes.AsNoTracking().SingleAsync(x => x.UserId == waiterId);
        Assert.AreEqual(visits, pass.RemainingVisits);
    }

    private static async Task<Room[]> CreateReadRoomsAsync(ClubDbContext db, int count)
    {
        var rooms = Enumerable.Range(0, count).Select(_ => new Room { Name = $"read-{Guid.NewGuid():N}" }).ToArray();
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        return rooms.OrderBy(x => x.Id).ToArray();
    }

    private static Class NewReadClass(long roomId, DateTime startsAt, int capacity) => new()
    {
        RoomId = roomId, StartsAt = startsAt, Capacity = capacity, Title = "Load fixture", DurationMinutes = 60
    };

    private static Enrollment ReadFixtureBooking(long classId, long userId, int seats, string status) => new()
    {
        ClassId = classId, UserId = userId, Seats = seats, Status = status, CreatedAt = ReadDay.AddDays(-1),
        CancelledAt = status == "cancelled" ? ReadDay.AddHours(-1) : null
    };

    private sealed class CancellationClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now.ToUniversalTime();

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
