using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using WebApi.Auth;
using WebApi.Enrollments;

namespace WebApi.Tests;

public sealed partial class MembershipTests
{
    private const string AnalyticsDayPath = "/analytics/load?from=2026-09-22&to=2026-09-22";
    private const string AnalyticsRoomPath = AnalyticsDayPath + "&roomId=2";
    private const string AnalyticsNow = "2026-09-22T10:00:00Z";

    [TestMethod]
    public async Task AnalyticsAggregatesByUtcDateAndRoom()
    {
        await using var f = await AnalyticsFixture.CreateAsync();
        await using var db = f.CreateContext();
        var admin = await AddAnalyticsUserAsync(db, "admin");
        var first = await AddAnalyticsUserAsync(db);
        var second = await AddAnalyticsUserAsync(db);
        var large = await AddAnalyticsClassAsync(db, 10, "2026-09-23T02:59:59+03:00", 8);
        var nextDay = await AddAnalyticsClassAsync(db, 2, "2026-09-23T00:00:00", 7);
        var cancelled = await AddAnalyticsClassAsync(db, 2, "2026-09-22T13:00:00Z", 100, cancelled: true);
        await AddAnalyticsClassAsync(db, 7, "2026-09-22T11:00:00Z", 30, cancelled: true);
        await AddAnalyticsClassAsync(db, 2, "2026-09-24T00:00:00Z", 50);
        await AddAnalyticsClassAsync(db, 2, "2026-09-21T23:59:59Z", 80);
        await AddAnalyticsClassAsync(db, 2, "2026-09-22T12:00:00Z", 6);
        var midnight = await AddAnalyticsClassAsync(db, 2, "2026-09-21T21:00:00-03:00", 10);
        await AddAnalyticsBookingAsync(db, large, first, 1);
        await AddAnalyticsBookingAsync(db, cancelled, first, 5);
        await AddAnalyticsBookingAsync(db, midnight, first, 2);
        await AddAnalyticsBookingAsync(db, midnight, second, 3);
        await AddAnalyticsBookingAsync(db, midnight, first, 4, "cancelled");

        using var client = f.Authenticate(admin);
        var items = await ReadAnalyticsAsync(client, "/analytics/load?from=2026-09-22&to=2026-09-23");
        Assert.AreEqual(3, items.Length);
        AssertAnalyticsItem(items[0], "2026-09-22", 2, "Малый", 2, 16, 5);
        AssertAnalyticsItem(items[1], "2026-09-22", 10, "Большой", 1, 8, 1);
        AssertAnalyticsItem(items[2], "2026-09-23", nextDay.RoomId, "Малый", 1, 7, 0);
    }

    [TestMethod]
    public async Task AnalyticsRequiresAdminJwt()
    {
        await using var f = await AnalyticsFixture.CreateAsync();
        await using var db = f.CreateContext();
        var (owner, scheduled, before) = await SeedAnalyticsBaselineAsync(db);
        var admin = await AddAnalyticsUserAsync(db, "admin");
        using var anonymous = f.Factory.CreateClient();
        using var member = f.Authenticate(owner);
        using var administrator = f.Authenticate(admin);
        var jwt = administrator.DefaultRequestHeaders.Authorization!.Parameter!.Split('.');
        jwt[2] = (jwt[2][0] == 'A' ? "B" : "A") + jwt[2][1..];
        using var badSignature = f.Factory.CreateClient();
        badSignature.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", string.Join('.', jwt));

        foreach (var (client, expected) in new[]
        {
            (anonymous, HttpStatusCode.Unauthorized), (badSignature, HttpStatusCode.Unauthorized),
            (member, HttpStatusCode.Forbidden)
        })
        {
            using var response = await client.GetAsync(AnalyticsDayPath);
            Assert.AreEqual(expected, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("\"items\"", StringComparison.Ordinal));
            Assert.AreEqual(before, await ScheduleStateAsync(db, [scheduled.Id], owner.Id));
        }

        var item = (await ReadAnalyticsAsync(administrator, AnalyticsDayPath)).Single();
        AssertAnalyticsItem(item, "2026-09-22", 2, "Малый", 1, 10, 3);
    }

    [TestMethod]
    public async Task AnalyticsReflectsLateCancellationAndImmediatePromotion()
    {
        await using var f = await AnalyticsFixture.CreateAsync("2026-09-22T10:01:00Z");
        await using var db = f.CreateContext();
        var scheduled = await AddAnalyticsClassAsync(db, 2, "2026-09-22T12:00:00Z", 4);
        var owner = await AddAnalyticsUserAsync(db, visits: 5);
        var waiter = await AddAnalyticsUserAsync(db, visits: 6);
        var other = await AddAnalyticsUserAsync(db);
        var admin = await AddAnalyticsUserAsync(db, "admin");
        var toCancel = await AddAnalyticsBookingAsync(db, scheduled, owner, 2);
        var untouched = await AddAnalyticsBookingAsync(db, scheduled, other, 2);
        using var ownerClient = f.Authenticate(owner);
        using var waiterClient = f.Authenticate(waiter);
        using var adminClient = f.Authenticate(admin);
        using var join = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = JsonContent.Create(new { classId = scheduled.Id, seats = 2 })
        };
        join.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var joined = await waiterClient.SendAsync(join);
        var queued = await ReadAsync(joined, HttpStatusCode.Created);
        Assert.AreEqual(1, queued.GetProperty("position").GetInt32());
        var queueId = queued.GetProperty("id").GetInt64();
        var schedulePath = SchedulePath(scheduled.StartsAt, scheduled.StartsAt.AddMinutes(1)) + "&roomId=2";

        AssertAnalyticsItem((await ReadAnalyticsAsync(adminClient, AnalyticsRoomPath)).Single(),
            "2026-09-22", 2, "Малый", 1, 4, 4);
        await AssertScheduleClassSeatsAsync(ownerClient, schedulePath, scheduled.Id, free: 0, mine: 2);
        await AssertScheduleClassSeatsAsync(waiterClient, schedulePath, scheduled.Id, free: 0, mine: 0);
        Assert.AreEqual(5, await ReadAnalyticsVisitsAsync(db, owner.Id));
        Assert.AreEqual(6, await ReadAnalyticsVisitsAsync(db, waiter.Id));
        Assert.IsFalse(await db.Enrollments.AnyAsync(x => x.ClassId == scheduled.Id && x.UserId == waiter.Id && x.Status == "active"));

        await AssertCancellationAsync(ownerClient, toCancel.Id, 0);

        AssertAnalyticsItem((await ReadAnalyticsAsync(adminClient, AnalyticsRoomPath)).Single(),
            "2026-09-22", 2, "Малый", 1, 4, 4);
        await AssertScheduleClassSeatsAsync(ownerClient, schedulePath, scheduled.Id, free: 0, mine: 0);
        await AssertScheduleClassSeatsAsync(waiterClient, schedulePath, scheduled.Id, free: 0, mine: 2);
        var rows = await db.Enrollments.AsNoTracking().Where(x => x.ClassId == scheduled.Id).ToListAsync();
        var cancelled = rows.Single(x => x.UserId == owner.Id);
        Assert.AreEqual(toCancel.Id, cancelled.Id);
        Assert.AreEqual("cancelled", cancelled.Status);
        Assert.AreEqual(2, cancelled.Seats);
        var promoted = rows.Single(x => x.UserId == waiter.Id && x.Status == "active");
        Assert.AreEqual(2, promoted.Seats);
        Assert.AreNotEqual(queueId, promoted.Id);
        Assert.AreEqual("waitlist-promoted", rows.Single(x => x.Id == queueId).Status);
        var unchanged = rows.Single(x => x.UserId == other.Id);
        Assert.AreEqual(untouched.Id, unchanged.Id);
        Assert.AreEqual("active", unchanged.Status);
        Assert.AreEqual(2, unchanged.Seats);
        Assert.AreEqual(untouched.CreatedAt, unchanged.CreatedAt);
        Assert.IsNull(unchanged.CancelledAt);
        Assert.AreEqual(5, await ReadAnalyticsVisitsAsync(db, owner.Id));
        Assert.AreEqual(4, await ReadAnalyticsVisitsAsync(db, waiter.Id));
    }

    [TestMethod]
    public async Task AnalyticsRejectsInvalidQueriesWithoutWrites()
    {
        await using var f = await AnalyticsFixture.CreateAsync();
        await using var db = f.CreateContext();
        var (owner, scheduled, before) = await SeedAnalyticsBaselineAsync(db);
        using var client = f.Authenticate(await AddAnalyticsUserAsync(db, "admin"));
        const string from = "from=2026-09-22";
        const string to = "to=2026-09-22";
        string[] paths =
        [
            $"/analytics/load?{to}", $"/analytics/load?{from}",
            $"/analytics/load?from=2026-09-22T00:00:00Z&{to}",
            $"/analytics/load?{from}&to=2026-09-22T23:59:59Z",
            $"/analytics/load?from=2026-02-30&{to}", $"/analytics/load?{from}&to=22-09-2026",
            $"/analytics/load?from=2026-09-23&{to}", $"/analytics/load?from=2026-9-22&{to}",
            AnalyticsDayPath + "&roomId=abc", AnalyticsDayPath + "&roomId=9223372036854775808",
            AnalyticsDayPath + "&roomId="
        ];

        foreach (var path in paths)
        {
            using var response = await client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType, path);
            Assert.AreEqual(400, problem.GetProperty("status").GetInt32(), path);
            Assert.IsFalse(problem.TryGetProperty("items", out _), path);
            Assert.AreEqual(before, await ScheduleStateAsync(db, [scheduled.Id], owner.Id), path);
        }
    }

    [TestMethod]
    public async Task AnalyticsSharesRateLimitAtConcurrentBoundary()
    {
        await using var f = await AnalyticsFixture.CreateAsync(AnalyticsNow);
        await using var db = f.CreateContext();
        var (owner, scheduled, before) = await SeedAnalyticsBaselineAsync(db);
        using var first = f.Authenticate(await AddAnalyticsUserAsync(db, "admin"));
        using var second = f.Authenticate(await AddAnalyticsUserAsync(db, "admin"));
        var schedulePath = SchedulePath(scheduled.StartsAt, scheduled.StartsAt.AddMinutes(1)) + "&roomId=2";
        for (var i = 0; i < 30; i++)
        {
            await AssertScheduleClassSeatsAsync(first, schedulePath, scheduled.Id, free: 7, mine: 0);
        }

        for (var i = 0; i < 29; i++)
        {
            var item = (await ReadAnalyticsAsync(first, AnalyticsRoomPath)).Single();
            AssertAnalyticsItem(item, "2026-09-22", 2, "Малый", 1, 10, 3);
        }

        var responses = await Task.WhenAll(first.GetAsync(AnalyticsRoomPath), first.GetAsync(AnalyticsRoomPath));
        using var one = responses[0];
        using var two = responses[1];
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.TooManyRequests },
            new[] { one.StatusCode, two.StatusCode });
        var allowed = one.StatusCode == HttpStatusCode.OK ? one : two;
        AssertAnalyticsItem((await ReadAnalyticsItemsAsync(allowed)).Single(), "2026-09-22", 2, "Малый", 1, 10, 3);
        using var limited = await first.GetAsync(AnalyticsRoomPath);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        AssertAnalyticsItem((await ReadAnalyticsAsync(second, AnalyticsRoomPath)).Single(),
            "2026-09-22", 2, "Малый", 1, 10, 3);
        Assert.AreEqual(before, await ScheduleStateAsync(db, [scheduled.Id], owner.Id));
    }

    [TestMethod]
    public async Task AnalyticsFiltersOneDayAndRoom()
    {
        await using var f = await AnalyticsFixture.CreateAsync();
        await using var db = f.CreateContext();
        var owner = await AddAnalyticsUserAsync(db, visits: 8);
        var scheduled = await AddAnalyticsClassAsync(db, 2, "2026-09-22T00:00:00Z", 10);
        var nextDay = await AddAnalyticsClassAsync(db, 2, "2026-09-23T00:00:00Z", 7);
        var otherRoom = await AddAnalyticsClassAsync(db, 10, "2026-09-22T00:00:00Z", 15);
        await AddAnalyticsBookingAsync(db, scheduled, owner, 2);
        long[] classIds = [scheduled.Id, nextDay.Id, otherRoom.Id];
        var before = await ScheduleStateAsync(db, classIds, owner.Id);
        using var client = f.Authenticate(await AddAnalyticsUserAsync(db, "admin"));

        for (var i = 0; i < 2; i++)
        {
            var item = (await ReadAnalyticsAsync(client, AnalyticsRoomPath)).Single();
            AssertAnalyticsItem(item, "2026-09-22", 2, "Малый", 1, 10, 2);
        }

        Assert.AreEqual(0, (await ReadAnalyticsAsync(client, AnalyticsDayPath + "&roomId=999")).Length);
        Assert.AreEqual(before, await ScheduleStateAsync(db, classIds, owner.Id));
    }

    [TestMethod]
    public async Task AnalyticsFailsRatherThanTruncatingOverflowingTotals()
    {
        await using var f = await AnalyticsFixture.CreateAsync();
        await using var db = f.CreateContext();
        await AddAnalyticsClassAsync(db, 2, "2026-09-22T12:00:00Z", int.MaxValue);
        await AddAnalyticsClassAsync(db, 2, "2026-09-22T13:00:00Z", 1);
        using var client = f.Authenticate(await AddAnalyticsUserAsync(db, "admin"));
        using var response = await client.GetAsync(AnalyticsRoomPath);
        var problem = await ReadAsync(response, HttpStatusCode.InternalServerError);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(500, problem.GetProperty("status").GetInt32());
        Assert.IsFalse(problem.TryGetProperty("items", out _));
    }

    private static async Task<(User Owner, Class Scheduled, string Before)> SeedAnalyticsBaselineAsync(ClubDbContext db)
    {
        var owner = await AddAnalyticsUserAsync(db, visits: 8);
        var scheduled = await AddAnalyticsClassAsync(db, 2, "2026-09-22T12:00:00Z", 10);
        await AddAnalyticsBookingAsync(db, scheduled, owner, 3);
        Assert.AreEqual(3, await db.Enrollments.Where(x => x.ClassId == scheduled.Id && x.Status == "active").SumAsync(x => x.Seats));
        Assert.AreEqual(8, await ReadAnalyticsVisitsAsync(db, owner.Id));
        return (owner, scheduled, await ScheduleStateAsync(db, [scheduled.Id], owner.Id));
    }

    private static async Task<User> AddAnalyticsUserAsync(ClubDbContext db, string role = "user", int? visits = null)
    {
        var user = new User
        {
            Email = $"load-{Guid.NewGuid():N}@example.com", Role = role, PasswordHash = "not-used", CreatedAt = CreatedAt
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        if (visits is { } remaining)
        {
            db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = remaining, ValidUntil = new DateOnly(2026, 9, 30) });
            await db.SaveChangesAsync();
        }

        return user;
    }

    private static async Task<Class> AddAnalyticsClassAsync(ClubDbContext db, long roomId, string startsAt,
        int capacity, bool cancelled = false)
    {
        var scheduled = new Class
        {
            RoomId = roomId, StartsAt = EnrollmentRequestTime.Parse(startsAt).UtcDateTime, Capacity = capacity,
            DurationMinutes = 60, Title = "Analytics class", IsCancelled = cancelled
        };
        db.Classes.Add(scheduled);
        await db.SaveChangesAsync();
        return scheduled;
    }

    private static async Task<Enrollment> AddAnalyticsBookingAsync(ClubDbContext db, Class scheduled, User user,
        int seats, string status = "active")
    {
        var enrollment = new Enrollment
        {
            ClassId = scheduled.Id, UserId = user.Id, Seats = seats, Status = status,
            CreatedAt = CreatedAt, CancelledAt = status == "cancelled" ? CreatedAt.AddHours(1) : null
        };
        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync();
        return enrollment;
    }

    private static Task<int> ReadAnalyticsVisitsAsync(ClubDbContext db, long userId) =>
        db.Passes.Where(x => x.UserId == userId).Select(x => x.RemainingVisits).SingleAsync();

    private static async Task<JsonElement[]> ReadAnalyticsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return await ReadAnalyticsItemsAsync(response);
    }

    private static async Task<JsonElement[]> ReadAnalyticsItemsAsync(HttpResponseMessage response)
    {
        var body = await ReadAsync(response, HttpStatusCode.OK);
        AssertFields(body, "items");
        return body.GetProperty("items").EnumerateArray().ToArray();
    }

    private static void AssertAnalyticsItem(JsonElement item, string date, long roomId, string roomName,
        int classesCount, int totalCapacity, int bookedSeats)
    {
        AssertFields(item, "date", "room", "classesCount", "totalCapacity", "bookedSeats");
        Assert.AreEqual(date, item.GetProperty("date").GetString());
        var room = item.GetProperty("room");
        AssertFields(room, "id", "name");
        Assert.AreEqual(roomId, room.GetProperty("id").GetInt64());
        Assert.AreEqual(roomName, room.GetProperty("name").GetString());
        Assert.AreEqual(classesCount, item.GetProperty("classesCount").GetInt32());
        Assert.AreEqual(totalCapacity, item.GetProperty("totalCapacity").GetInt32());
        Assert.AreEqual(bookedSeats, item.GetProperty("bookedSeats").GetInt32());
    }

    private sealed class AnalyticsFixture : IAsyncDisposable
    {
        private readonly string _connectionString = new NpgsqlConnectionStringBuilder(TestDatabase.PostgresConnectionString)
        {
            Database = $"club_load_{Guid.NewGuid():N}"
        }.ConnectionString;

        private AnalyticsFixture(string now) => Factory = new AnalyticsFactory(_connectionString, EnrollmentRequestTime.Parse(now));

        public ApiApplicationFactory Factory { get; }

        public static async Task<AnalyticsFixture> CreateAsync(string now = AnalyticsNow)
        {
            var fixture = new AnalyticsFixture(now);
            try
            {
                using var startup = fixture.Factory.CreateClient();
                await using var db = fixture.CreateContext();
                await db.Enrollments.ExecuteDeleteAsync();
                await db.Classes.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Rooms.ExecuteDeleteAsync();
                db.Rooms.AddRange(new Room { Id = 2, Name = "Малый" }, new Room { Id = 10, Name = "Большой" },
                    new Room { Id = 7, Name = "Резервный" });
                await db.SaveChangesAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public ClubDbContext CreateContext() => new(new DbContextOptionsBuilder<ClubDbContext>()
            .UseNpgsql(_connectionString).Options);

        public HttpClient Authenticate(User user)
        {
            var client = Factory.CreateClient();
            var token = Factory.Services.GetRequiredService<AccessTokenService>().Create(user);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await using var db = CreateContext();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class AnalyticsFactory(string connectionString, DateTimeOffset now) : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }));
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new FixedTime(now)));
        }
    }
}
