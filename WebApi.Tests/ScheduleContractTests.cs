using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Classes;
using WebApi.Enrollments;

namespace WebApi.Tests;

public sealed partial class MembershipTests
{
    private const string ScheduleFixedNow = "2026-12-14T12:00:10Z";
    private static readonly DateTime ScheduleRange = new(2096, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task ScheduleEncryptedContinuation()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<ScheduleContinuationTokens>();
        var start = ScheduleRange.AddDays(3);
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var classes = await SeedScheduleClassesAsync(db, room.Id, start, 4, 10);
        var ids = classes.Select(x => x.Id).ToArray();
        var before = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id);

        var path = SchedulePath(start, start.AddHours(1)) + $"&roomId={room.Id}&limit=2";
        var first = await ReadSchedulePageAsync(f.Client, path);
        AssertScheduleIds(first, ids[..2]);
        var token = ScheduleToken(first);
        Assert.AreEqual(new ScheduleCursor(start, start.AddHours(1), room.Id, 2, 2), tokens.Read(token));

        try
        {
            using var document = JsonDocument.Parse(token);
            Assert.Fail("The encrypted continuation token must not be readable as JSON.");
        }
        catch (JsonException)
        {
        }

        for (var i = 0; i < 2; i++)
        {
            var next = await ReadSchedulePageAsync(f.Client, WithScheduleToken(path, token));
            AssertScheduleIds(next, ids[2..]);
            Assert.AreEqual(JsonValueKind.Null, next.GetProperty("continuationToken").ValueKind);
        }

        Assert.AreEqual(before, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id));
    }

    [TestMethod]
    public async Task ScheduleEquivalentParametersContinue()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var start = ScheduleRange.AddDays(1);
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var classes = await SeedScheduleClassesAsync(db, room.Id, start, 21, 2);
        var first = await ReadSchedulePageAsync(f.Client, SchedulePath(start, start.AddHours(1)));
        AssertScheduleIds(first, classes.Take(20).Select(x => x.Id).ToArray());

        const string equivalent = "/schedule?from=2096-12-15T12:00:00%2B03:00&to=2096-12-15T10:00:00&limit=20";
        var next = await ReadSchedulePageAsync(f.Client, WithScheduleToken(equivalent, ScheduleToken(first)));
        AssertScheduleIds(next, classes[20].Id);
        Assert.AreEqual(JsonValueKind.Null, next.GetProperty("continuationToken").ValueKind);
    }

    [TestMethod]
    public async Task ScheduleFreeSeatsFloor()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var start = ScheduleRange.AddDays(2);
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var scheduled = NewReadClass(room.Id, start, 3);
        db.Classes.Add(scheduled);
        await db.SaveChangesAsync();
        db.Enrollments.AddRange(ReadFixtureBooking(scheduled.Id, f.OtherUser.Id, 4, "active"),
            ReadFixtureBooking(scheduled.Id, f.UserId, 2, "cancelled"));
        await db.SaveChangesAsync();
        var ids = new[] { scheduled.Id };
        var before = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id);

        var page = await ReadSchedulePageAsync(f.Client, SchedulePath(start, start.AddHours(1)));
        AssertScheduleIds(page, ids);
        AssertScheduleSeats(page.GetProperty("items")[0], free: 0, mine: 0);
        Assert.AreEqual(before, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id));
    }

    [TestMethod]
    public async Task SchedulePageSizeBoundaries()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var start = ScheduleRange.AddDays(4);
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var classes = await SeedScheduleClassesAsync(db, room.Id, start, 120, 1);
        var path = SchedulePath(start, start.AddHours(2));
        foreach (var (suffix, count) in new[] { ("", 20), ("&limit=1", 1), ("&limit=100", 100) })
        {
            var page = await ReadSchedulePageAsync(f.Client, path + suffix);
            AssertScheduleIds(page, classes.Take(count).Select(x => x.Id).ToArray());
            _ = ScheduleToken(page);
        }
    }

    [TestMethod]
    public async Task ScheduleRateLimitSharedPerUser()
    {
        var start = new DateTime(2026, 12, 14, 13, 0, 0, DateTimeKind.Utc);
        using var f = await CreateScheduleFixtureAsync(startsAt: start);
        var bookingId = await f.SeedAsync(0, 2);
        using var other = f.Authenticate(f.OtherUser);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var scheduled = await db.Classes.AsNoTracking().SingleAsync(x => x.Id == f.ClassIds[0]);
        var ids = new[] { scheduled.Id };
        var before = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id);
        var path = SchedulePath(start, start.AddMinutes(1)) + $"&roomId={scheduled.RoomId}";

        for (var i = 0; i < 30; i++)
        {
            var page = await ReadSchedulePageAsync(f.Client, path);
            var item = page.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("classId").GetInt64() == scheduled.Id);
            AssertScheduleSeats(item, scheduled.Capacity - 2, 2);
            using var card = await f.Client.GetAsync($"/enrollments/{bookingId}");
            AssertBooking(await ReadAsync(card, HttpStatusCode.OK), "active", 2);
        }

        using var limited = await f.Client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var otherPage = await ReadSchedulePageAsync(other, path);
        var otherItem = otherPage.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("classId").GetInt64() == scheduled.Id);
        AssertScheduleSeats(otherItem, scheduled.Capacity - 2, 0);
        Assert.AreEqual(before, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id));
    }

    [TestMethod]
    public async Task ScheduleReflectsCompletedWaitlistPromotion()
    {
        var start = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        using var f = await CreateScheduleFixtureAsync("2026-12-14T10:30:00Z", capacity: 4, startsAt: start);
        var bookingId = await f.SeedAsync(0, 2);
        await f.SeedAsync(0, 2, own: false);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var scheduled = await db.Classes.AsNoTracking().SingleAsync(x => x.Id == f.ClassIds[0]);
        var waiter = new User
        {
            Email = $"schedule-waiter-{Guid.NewGuid():N}@example.com", PasswordHash = "not-used", Role = "user", CreatedAt = CreatedAt
        };
        db.Users.Add(waiter);
        var ownerPass = await db.Passes.SingleAsync(x => x.UserId == f.UserId);
        ownerPass.ValidUntil = ValidUntil.AddDays(100);
        await db.SaveChangesAsync();
        db.Passes.Add(new Pass { UserId = waiter.Id, RemainingVisits = 6, ValidUntil = ownerPass.ValidUntil });
        await db.SaveChangesAsync();
        using var waiterClient = f.Authenticate(waiter);
        using var join = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = JsonContent.Create(new { classId = scheduled.Id, seats = 2 })
        };
        join.Headers.Add("Idempotency-Key", "schedule-promotion");
        using var joined = await waiterClient.SendAsync(join);
        var receipt = await ReadAsync(joined, HttpStatusCode.Created);
        Assert.AreEqual(1, receipt.GetProperty("position").GetInt32());
        var entryId = receipt.GetProperty("id").GetInt64();

        var path = SchedulePath(start, start.AddMinutes(1)) + $"&roomId={scheduled.RoomId}";
        var ids = new[] { scheduled.Id };
        var queued = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id, waiter.Id);
        await AssertScheduleClassSeatsAsync(f.Client, path, scheduled.Id, free: 0, mine: 2);
        await AssertScheduleClassSeatsAsync(waiterClient, path, scheduled.Id, free: 0, mine: 0);
        Assert.AreEqual(queued, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id, waiter.Id));

        await AssertCancellationAsync(f.Client, bookingId, 0);
        var committed = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id, waiter.Id);
        await AssertScheduleClassSeatsAsync(f.Client, path, scheduled.Id, free: 0, mine: 0);
        await AssertScheduleClassSeatsAsync(waiterClient, path, scheduled.Id, free: 0, mine: 2);
        Assert.AreEqual(committed, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id, waiter.Id));
        var rows = await db.Enrollments.AsNoTracking().Where(x => x.ClassId == scheduled.Id).ToListAsync();
        Assert.AreEqual("cancelled", rows.Single(x => x.Id == bookingId).Status);
        Assert.AreEqual("waitlist-promoted", rows.Single(x => x.Id == entryId).Status);
        var promoted = rows.Single(x => x.UserId == waiter.Id && x.Status == "active");
        Assert.AreEqual(2, promoted.Seats);
        Assert.AreNotEqual(entryId, promoted.Id);
        Assert.AreEqual(4, rows.Where(x => x.Status == "active").Sum(x => x.Seats));
        Assert.AreEqual(5, await db.Passes.Where(x => x.UserId == f.UserId).Select(x => x.RemainingVisits).SingleAsync());
        Assert.AreEqual(4, await db.Passes.Where(x => x.UserId == waiter.Id).Select(x => x.RemainingVisits).SingleAsync());
    }

    [TestMethod]
    public async Task ScheduleRejectsInvalidQuery()
    {
        using var f = await CreateScheduleFixtureAsync();
        await f.SeedAsync(0, 2);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        db.Enrollments.Add(ReadFixtureBooking(f.ClassIds[0], f.OtherUser.Id, 1, "waitlist"));
        await db.SaveChangesAsync();
        var ids = new[] { f.ClassIds[0] };
        var before = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id);
        const string from = "from=2026-12-14T09:00:00Z";
        const string to = "to=2026-12-14T10:00:00Z";
        const string valid = from + "&" + to;
        string[] queries =
        [
            to, from, $"from=not-a-date&{to}", $"{from}&to=not-a-date",
            $"{from}&to=2026-12-14T12:00:00%2B03:00", $"{from}&to=2026-12-14T08:59:59Z",
            valid + "&roomId=abc", valid + "&limit=abc", valid + "&limit=0", valid + "&limit=101",
            valid + "&continuationToken=not-a-token", valid + "&continuationToken=", valid + "&roomId=", valid + "&limit="
        ];
        foreach (var query in queries)
        {
            using var response = await f.Client.GetAsync($"/schedule?{query}");
            var problem = await ReadAsync(response, HttpStatusCode.BadRequest);
            Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType, query);
            Assert.AreEqual(400, problem.GetProperty("status").GetInt32(), query);
            Assert.IsFalse(problem.TryGetProperty("items", out _), query);
        }

        Assert.AreEqual(before, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id));
    }

    [TestMethod]
    public async Task ScheduleRequiresValidJwt()
    {
        using var f = await CreateScheduleFixtureAsync();
        await f.SeedAsync(0, 2);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var scheduled = await db.Classes.AsNoTracking().SingleAsync(x => x.Id == f.ClassIds[0]);
        var ids = new[] { scheduled.Id };
        var before = await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id);
        var path = SchedulePath(scheduled.StartsAt, scheduled.StartsAt.AddMinutes(1));
        using var client = f.Factory.CreateClient();
        using var anonymous = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");
        using var invalid = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.AreEqual(before, await ScheduleStateAsync(db, ids, f.UserId, f.OtherUser.Id));
        Assert.AreEqual(2, await db.Enrollments.Where(x => x.ClassId == scheduled.Id && x.Status == "active").SumAsync(x => x.Seats));
        Assert.AreEqual(5, await db.Passes.Where(x => x.UserId == f.UserId).Select(x => x.RemainingVisits).SingleAsync());
    }

    [TestMethod]
    public async Task ScheduleRoomFilter()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var start = ScheduleRange.AddDays(5);
        var rooms = await CreateReadRoomsAsync(db, 2);
        var first = NewReadClass(rooms[0].Id, start, 8);
        var second = NewReadClass(rooms[1].Id, start.AddMinutes(10), 8);
        db.Classes.AddRange(first, second);
        await db.SaveChangesAsync();
        var path = SchedulePath(start, start.AddHours(1));

        var page = await ReadSchedulePageAsync(f.Client, path + $"&roomId={rooms[0].Id}");
        AssertScheduleIds(page, first.Id);
        var empty = await ReadSchedulePageAsync(f.Client, path + "&roomId=-1");
        AssertScheduleIds(empty);
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("continuationToken").ValueKind);
    }

    [TestMethod]
    public async Task ScheduleStaleParametersRestart()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<ScheduleContinuationTokens>();
        var start = ScheduleRange.AddDays(6);
        var end = start.AddHours(1);
        var rooms = await CreateReadRoomsAsync(db, 2);
        var first = await SeedScheduleClassesAsync(db, rooms[0].Id, start, 4, 10);
        var second = await SeedScheduleClassesAsync(db, rooms[1].Id, start.AddMinutes(5), 2, 10);
        var firstPage = await ReadSchedulePageAsync(f.Client, SchedulePath(start, end) + $"&roomId={rooms[0].Id}&limit=1");
        AssertScheduleIds(firstPage, first[0].Id);
        var original = ScheduleToken(firstPage);
        Assert.AreEqual(new ScheduleCursor(start, end, rooms[0].Id, 1, 1), tokens.Read(original));

        var changes = new (ScheduleCursor Cursor, long[] Ids)[]
        {
            (new(start.AddMinutes(10), end, rooms[0].Id, 1, 1), [first[1].Id]),
            (new(start, start.AddMinutes(30), rooms[0].Id, 1, 1), [first[0].Id]),
            (new(start, end, rooms[1].Id, 1, 1), [second[0].Id]),
            (new(start, end, rooms[0].Id, 2, 2), [first[0].Id, first[1].Id])
        };
        foreach (var (cursor, ids) in changes)
        {
            var path = SchedulePath(cursor.From, cursor.To) + $"&roomId={cursor.RoomId}&limit={cursor.Limit}";
            var page = await ReadSchedulePageAsync(f.Client, WithScheduleToken(path, original));
            AssertScheduleIds(page, ids);
            Assert.AreEqual(cursor, tokens.Read(ScheduleToken(page)));
        }
    }

    [TestMethod]
    public async Task ScheduleUtcRangeAndSeatTotals()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var room = new Room { Name = "Север" };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var earlier = NewReadClass(room.Id, ScheduleRange.AddSeconds(-1), 8);
        var yoga = NewReadClass(room.Id, ScheduleRange, 10);
        yoga.Title = "Йога";
        yoga.DurationMinutes = 30;
        var cancelled = NewReadClass(room.Id, ScheduleRange.AddMinutes(20), 8);
        cancelled.IsCancelled = true;
        var later = NewReadClass(room.Id, ScheduleRange.AddMinutes(40), 8);
        var atEnd = NewReadClass(room.Id, ScheduleRange.AddHours(1), 8);
        db.Classes.AddRange(later, atEnd, cancelled, yoga, earlier);
        await db.SaveChangesAsync();
        db.Enrollments.AddRange(ReadFixtureBooking(yoga.Id, f.UserId, 2, "active"),
            ReadFixtureBooking(yoga.Id, f.UserId, 3, "active"), ReadFixtureBooking(yoga.Id, f.UserId, 4, "cancelled"),
            ReadFixtureBooking(yoga.Id, f.OtherUser.Id, 1, "active"));
        await db.SaveChangesAsync();
        Assert.AreEqual("user", await db.Users.Where(x => x.Id == f.UserId).Select(x => x.Role).SingleAsync());

        const string path = "/schedule?from=2096-12-14T12:00:00%2B03:00&to=2096-12-14T10:00:00";
        var page = await ReadSchedulePageAsync(f.Client, path);
        AssertScheduleIds(page, yoga.Id, later.Id);
        Assert.AreEqual(JsonValueKind.Null, page.GetProperty("continuationToken").ValueKind);
        var item = page.GetProperty("items")[0];
        Assert.AreEqual("Йога", item.GetProperty("title").GetString());
        var startsAt = item.GetProperty("startsAt").GetDateTimeOffset();
        Assert.AreEqual(TimeSpan.Zero, startsAt.Offset);
        Assert.AreEqual(ScheduleRange, startsAt.UtcDateTime);
        Assert.AreEqual(30, item.GetProperty("durationMinutes").GetInt32());
        Assert.AreEqual(room.Id, item.GetProperty("room").GetProperty("id").GetInt64());
        Assert.AreEqual("Север", item.GetProperty("room").GetProperty("name").GetString());
        Assert.AreEqual(10, item.GetProperty("capacity").GetInt32());
        AssertScheduleSeats(item, free: 4, mine: 5);
        AssertScheduleSeats(page.GetProperty("items")[1], free: later.Capacity, mine: 0);
    }

    [TestMethod]
    public async Task ScheduleUsesCurrentSelectionForContinuation()
    {
        using var f = await CreateScheduleFixtureAsync();
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var start = ScheduleRange.AddDays(7);
        var room = (await CreateReadRoomsAsync(db, 1))[0];
        var classes = (await SeedScheduleClassesAsync(db, room.Id, start, 3, 0)).OrderBy(x => x.Id).ToArray();
        var path = SchedulePath(start, start.AddHours(1)) + $"&roomId={room.Id}&limit=1";
        var first = await ReadSchedulePageAsync(f.Client, path);
        AssertScheduleIds(first, classes[0].Id);
        var continuation = WithScheduleToken(path, ScheduleToken(first));
        Assert.IsTrue(await ClubCancelAsync(f, classes[0].Id));
        var afterCancellation = await ReadSchedulePageAsync(f.Client, continuation);
        AssertScheduleIds(afterCancellation, classes[2].Id);
        Assert.AreEqual(JsonValueKind.Null, afterCancellation.GetProperty("continuationToken").ValueKind);
        Assert.IsTrue(await ClubCancelAsync(f, classes[1].Id));
        var empty = await ReadSchedulePageAsync(f.Client, continuation);
        AssertScheduleIds(empty);
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("continuationToken").ValueKind);
    }

    private static Task<Fixture> CreateScheduleFixtureAsync(string now = ScheduleFixedNow, int capacity = 8, DateTime? startsAt = null) =>
        Fixture.CreateAsync(now, 5, capacity: capacity,
            classStartsAt: startsAt ?? new DateTime(2026, 12, 14, 9, 30, 0, DateTimeKind.Utc),
            configureServices: services => services.AddSingleton<TimeProvider>(new CancellationClock(EnrollmentRequestTime.Parse(now))));

    private static async Task<Class[]> SeedScheduleClassesAsync(ClubDbContext db, long roomId, DateTime start, int count, int stepMinutes)
    {
        var classes = Enumerable.Range(0, count).Select(i => NewReadClass(roomId, start.AddMinutes(i * stepMinutes), 8)).ToArray();
        db.Classes.AddRange(classes);
        await db.SaveChangesAsync();
        return classes;
    }

    private static string SchedulePath(DateTime start, DateTime end) => string.Create(CultureInfo.InvariantCulture,
        $"/schedule?from={start:yyyy-MM-dd'T'HH:mm:ss'Z'}&to={end:yyyy-MM-dd'T'HH:mm:ss'Z'}");

    private static string WithScheduleToken(string path, string token) => path + "&continuationToken=" + Uri.EscapeDataString(token);

    private static string ScheduleToken(JsonElement page)
    {
        var token = page.GetProperty("continuationToken");
        Assert.AreEqual(JsonValueKind.String, token.ValueKind);
        var value = token.GetString();
        Assert.IsFalse(string.IsNullOrEmpty(value));
        return value!;
    }

    private static async Task<JsonElement> ReadSchedulePageAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var page = await ReadAsync(response, HttpStatusCode.OK);
        AssertFields(page, "items", "continuationToken");
        foreach (var item in page.GetProperty("items").EnumerateArray())
        {
            AssertFields(item, "classId", "title", "startsAt", "durationMinutes", "room", "capacity", "freeSeats", "mySeats");
            AssertFields(item.GetProperty("room"), "id", "name");
        }

        return page;
    }

    private static void AssertScheduleIds(JsonElement page, params long[] ids) =>
        CollectionAssert.AreEqual(ids, page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("classId").GetInt64()).ToArray());

    private static void AssertScheduleSeats(JsonElement item, int free, int mine)
    {
        Assert.AreEqual(free, item.GetProperty("freeSeats").GetInt32());
        Assert.AreEqual(mine, item.GetProperty("mySeats").GetInt32());
    }

    private static async Task AssertScheduleClassSeatsAsync(HttpClient client, string path, long classId, int free, int mine)
    {
        var page = await ReadSchedulePageAsync(client, path);
        var item = page.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("classId").GetInt64() == classId);
        AssertScheduleSeats(item, free, mine);
    }

    private static async Task<string> ScheduleStateAsync(ClubDbContext db, long[] classIds, params long[] userIds)
    {
        var classes = await db.Classes.IgnoreQueryFilters().Where(x => classIds.Contains(x.Id)).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.RoomId, x.Title, x.StartsAt, x.DurationMinutes, x.Capacity, x.IsCancelled }).ToListAsync();
        var enrollments = await db.Enrollments.Where(x => classIds.Contains(x.ClassId)).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.ClassId, x.UserId, x.Status, x.Seats, x.CreatedAt, x.CancelledAt }).ToListAsync();
        var passes = await db.Passes.Where(x => userIds.Contains(x.UserId)).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.UserId, x.RemainingVisits, x.ValidUntil }).ToListAsync();
        return JsonSerializer.Serialize(new { classes, enrollments, passes });
    }
}
