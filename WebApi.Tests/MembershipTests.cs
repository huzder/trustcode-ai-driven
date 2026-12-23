using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Auth;
using WebApi.Enrollments;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class MembershipTests
{
    private const string Daytime = "2026-09-22T10:00:00Z";
    private const string Midnight = "2026-09-23T00:00:00Z";
    private static readonly DateTime CreatedAt = new(2026, 9, 21, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime StartsAt = new(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly ValidUntil = new(2026, 9, 22);

    [TestMethod]
    public async Task AllCardsShowSharedVisitBalance()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5, validUntil: new DateOnly(2026, 9, 30), cancelSecondClass: true);
        var active = await f.SeedAsync(0, 1);
        var cancelled = await f.SeedAsync(1, 2, status: "cancelled");
        AssertPass(await f.CardAsync(active), 5, "2026-09-30");
        AssertPass(await f.CardAsync(cancelled), 5, "2026-09-30");

        using var created = await f.CreateAsync(2, 2, "shared-cards");
        var newId = (await ReadAsync(created, HttpStatusCode.Created)).GetProperty("id").GetInt64();
        var oldActive = await f.CardAsync(active);
        var oldCancelled = await f.CardAsync(cancelled);
        var newCard = await f.CardAsync(newId);
        foreach (var card in new[] { oldActive, oldCancelled, newCard })
        {
            AssertPass(card, 3, "2026-09-30");
        }

        AssertBooking(oldActive, "active", 1);
        AssertBooking(oldCancelled, "cancelled", 2);
        AssertBooking(newCard, "active", 2);
        var cancelledClass = oldCancelled.GetProperty("class");
        Assert.IsTrue(cancelledClass.GetProperty("isCancelled").GetBoolean());
        Assert.AreEqual(f.ClassIds[1], cancelledClass.GetProperty("id").GetInt64());
        Assert.AreEqual("Membership class 1", cancelledClass.GetProperty("title").GetString());
        Assert.AreEqual("2026-09-24T10:00:00Z", cancelledClass.GetProperty("startsAt").GetString());
        Assert.AreEqual(60, cancelledClass.GetProperty("durationMinutes").GetInt32());
        var room = cancelledClass.GetProperty("room");
        Assert.AreEqual(f.Room.Id, room.GetProperty("id").GetInt64());
        Assert.AreEqual(f.Room.Name, room.GetProperty("name").GetString());
        Assert.AreEqual("2026-09-21T10:00:00Z", oldCancelled.GetProperty("createdAt").GetString());
        AssertFields(oldCancelled, "id", "status", "seats", "createdAt", "class", "pass");
        AssertFields(cancelledClass, "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        AssertFields(room, "id", "name");
        AssertFields(oldCancelled.GetProperty("pass"), "remainingVisits", "validUntil");
    }

    [TestMethod]
    public async Task ConcurrentCreateAndIncreaseShareLastVisit()
    {
        using var f = await Fixture.CreateAsync(Daytime, 1, synchronizeWrites: true);
        var existing = await f.SeedAsync(1, 1);
        var create = f.CreateAsync(0, 1, "last-visit-race");
        var increase = f.ChangeAsync(existing, 2);
        await Task.WhenAll(create, increase);
        using var created = await create;
        using var increased = await increase;

        if (created.StatusCode == HttpStatusCode.Created)
        {
            await AssertConflictAsync(increased, "pass-exhausted");
            await f.AssertStateAsync(0, occupied: 1, visits: 0, ownSeats: 1);
            await f.AssertStateAsync(1, occupied: 1, visits: 0, ownSeats: 1);
        }
        else
        {
            await AssertConflictAsync(created, "pass-exhausted");
            Assert.AreEqual(HttpStatusCode.OK, increased.StatusCode);
            await f.AssertStateAsync(0, occupied: 0, visits: 0, ownSeats: null);
            await f.AssertStateAsync(1, occupied: 2, visits: 0, ownSeats: 2);
        }
    }

    [TestMethod]
    public async Task CreateRequiresOneVisitPerSeat()
    {
        using var f = await Fixture.CreateAsync(Daytime, 1, capacity: 2);
        using var response = await f.CreateAsync(0, 2, "two-seats");
        await AssertConflictAsync(response, "pass-exhausted");
        await f.AssertStateAsync(0, occupied: 0, visits: 1, ownSeats: null);
    }

    [TestMethod]
    public async Task DecreaseCreditsExpiredExhaustedPass()
    {
        using var f = await Fixture.CreateAsync("2026-09-23T10:00:00Z", 0);
        var id = await f.SeedAsync(0, 3);
        using var response = await f.ChangeAsync(id, 1);
        AssertBooking(await ReadAsync(response, HttpStatusCode.OK), "active", 1);
        await f.AssertStateAsync(0, occupied: 1, visits: 2, ownSeats: 1);
        AssertPass(await f.CardAsync(id), 2, "2026-09-22");
    }

    [TestMethod]
    [DataRow("active")]
    [DataRow("cancelled")]
    public async Task EqualSeatsChecksStatesWithoutDebit(string initialStatus)
    {
        using var f = await Fixture.CreateAsync("2026-09-23T10:00:00Z", 0);
        var id = await f.SeedAsync(0, 2, status: initialStatus);
        using var response = await f.ChangeAsync(id, 2);
        if (initialStatus == "active")
        {
            AssertBooking(await ReadAsync(response, HttpStatusCode.OK), "active", 2);
        }
        else
        {
            await AssertConflictAsync(response, "enrollment-cancelled");
        }

        await f.AssertStateAsync(0, occupied: initialStatus == "active" ? 2 : 0,
            visits: 0, ownSeats: 2, status: initialStatus);
    }

    [TestMethod]
    public async Task ExpiresAtNextUtcMidnight()
    {
        using var f = await Fixture.CreateAsync(Midnight, 3);
        await f.SeedAsync(0, 1, own: false);
        using var response = await f.CreateAsync(0, 1, "expired");
        await AssertConflictAsync(response, "pass-expired");
        await f.AssertStateAsync(0, occupied: 1, visits: 3, ownSeats: null);
    }

    [TestMethod]
    public async Task IncreaseDebitsOnlyTheDifference()
    {
        using var f = await Fixture.CreateAsync(Daytime, 2, capacity: 5);
        var id = await f.SeedAsync(0, 3);
        using var response = await f.ChangeAsync(id, 5);
        AssertBooking(await ReadAsync(response, HttpStatusCode.OK), "active", 5);
        await f.AssertStateAsync(0, occupied: 5, visits: 0, ownSeats: 5);
    }

    [TestMethod]
    public async Task IncreaseRejectsExpiredPass()
    {
        using var f = await Fixture.CreateAsync(Midnight, 4, capacity: 5);
        var id = await f.SeedAsync(0, 2);
        using var response = await f.ChangeAsync(id, 3);
        await AssertConflictAsync(response, "pass-expired");
        await f.AssertStateAsync(0, occupied: 2, visits: 4, ownSeats: 2);
    }

    [TestMethod]
    [DataRow("2026-09-23T01:30:00+03:00", true)]
    [DataRow("2026-09-23T00:00:00", false)]
    public async Task NormalizeRequestTimeBeforeDateCheck(string moment, bool allowed)
    {
        using var f = await Fixture.CreateAsync(moment, 1);
        using var response = await f.CreateAsync(0, 1, "normalized-time");
        if (allowed)
        {
            var receipt = await ReadAsync(response, HttpStatusCode.Created);
            Assert.AreEqual("2026-09-22T22:30:00Z", receipt.GetProperty("createdAt").GetString());
            await f.AssertStateAsync(0, occupied: 1, visits: 0, ownSeats: 1);
        }
        else
        {
            await AssertConflictAsync(response, "pass-expired");
            await f.AssertStateAsync(0, occupied: 0, visits: 1, ownSeats: null);
        }
    }

    [TestMethod]
    public async Task ReplayDoesNotDebitTwice()
    {
        using var f = await Fixture.CreateAsync(Daytime, 1, capacity: 2);
        using var first = await f.CreateAsync(0, 1, "last-visit");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        await f.AssertStateAsync(0, occupied: 1, visits: 0, ownSeats: 1);

        using var replay = await f.CreateAsync(0, 1, "last-visit");
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var changed = await f.CreateAsync(1, 1, "last-visit");
        await AssertConflictAsync(changed, "idempotency-body-mismatch");
        await f.AssertStateAsync(0, occupied: 1, visits: 0, ownSeats: 1);
        await f.AssertStateAsync(1, occupied: 0, visits: 0, ownSeats: null);
    }

    [TestMethod]
    public async Task ValidThroughLastUtcDay()
    {
        using var f = await Fixture.CreateAsync("2026-09-22T23:59:59Z", 3);
        await f.SeedAsync(0, 1, own: false);
        using var response = await f.CreateAsync(0, 3, "valid-last-second");
        var receipt = await ReadAsync(response, HttpStatusCode.Created);
        AssertBooking(receipt, "active", 3);
        await f.AssertStateAsync(0, occupied: 4, visits: 0, ownSeats: 3);
        var card = await f.CardAsync(receipt.GetProperty("id").GetInt64());
        AssertPass(card, 0, "2026-09-22");
        AssertBooking(card, "active", 3);
        Assert.AreEqual("2026-09-24T10:00:00Z", card.GetProperty("class").GetProperty("startsAt").GetString());
    }

    [TestMethod]
    public async Task ExpirationWinsWhenBothDebitConditionsFail()
    {
        using var f = await Fixture.CreateAsync(Midnight, 0);
        using var response = await f.CreateAsync(0, 1, "both-conditions");
        await AssertConflictAsync(response, "pass-expired");
        await f.AssertStateAsync(0, occupied: 0, visits: 0, ownSeats: null);
    }

    [TestMethod]
    public async Task CardRequiresJwtAndDoesNotExposeOtherUsersBookings()
    {
        using var f = await Fixture.CreateAsync(Daytime, 2);
        var id = await f.SeedAsync(0, 1, own: false);
        using var anonymous = f.Factory.CreateClient();
        using var missingToken = await anonymous.GetAsync($"/enrollments/{id}");
        Assert.AreEqual(HttpStatusCode.Unauthorized, missingToken.StatusCode);
        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid");
        using var invalidToken = await anonymous.GetAsync($"/enrollments/{id}");
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalidToken.StatusCode);
        using var invalidId = await f.Client.GetAsync("/enrollments/not-a-number");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidId.StatusCode);
        using var foreign = await f.Client.GetAsync($"/enrollments/{id}?userId={f.OtherUser.Id}");
        using var missing = await f.Client.GetAsync("/enrollments/-1");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [TestMethod]
    public async Task CardsAndOtherPolicyConsumersShareUserRateLimit()
    {
        using var f = await Fixture.CreateAsync(Daytime, 2);
        using var create = await f.CreateAsync(0, 1, "rate-limit");
        var id = (await ReadAsync(create, HttpStatusCode.Created)).GetProperty("id").GetInt64();
        for (var i = 0; i < 59; i++)
        {
            using var card = await f.Client.GetAsync($"/enrollments/{id}");
            Assert.AreEqual(HttpStatusCode.OK, card.StatusCode);
        }

        using var limited = await f.Client.GetAsync($"/enrollments/{id}");
        await ReadAsync(limited, HttpStatusCode.TooManyRequests);
        using var otherClient = f.Authenticate(f.OtherUser);
        using var other = await otherClient.GetAsync($"/enrollments/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
    }

    private static void AssertFields(JsonElement json, params string[] names) =>
        CollectionAssert.AreEquivalent(names, json.EnumerateObject().Select(x => x.Name).ToArray());

    private static void AssertBooking(JsonElement json, string status, int seats)
    {
        Assert.AreEqual(status, json.GetProperty("status").GetString());
        Assert.AreEqual(seats, json.GetProperty("seats").GetInt32());
    }

    private static void AssertPass(JsonElement card, int remaining, string validUntil)
    {
        var pass = card.GetProperty("pass");
        Assert.AreEqual(remaining, pass.GetProperty("remainingVisits").GetInt32());
        Assert.AreEqual(validUntil, pass.GetProperty("validUntil").GetString());
    }

    private static async Task AssertConflictAsync(HttpResponseMessage response, string reason)
    {
        var problem = await ReadAsync(response, HttpStatusCode.Conflict);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(409, problem.GetProperty("status").GetInt32());
        Assert.AreEqual(reason, problem.GetProperty("reason").GetString());
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.AreEqual(status, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly long _userId;
        private readonly DateOnly _validUntil;

        private Fixture(MembershipFactory factory, User user, User otherUser, Room room, long[] classIds, DateOnly validUntil)
        {
            Factory = factory;
            _userId = user.Id;
            _validUntil = validUntil;
            OtherUser = otherUser;
            Room = room;
            ClassIds = classIds;
            Client = Authenticate(user);
        }

        public ApiApplicationFactory Factory { get; }
        public HttpClient Client { get; }
        public User OtherUser { get; }
        public long UserId => _userId;
        public Room Room { get; }
        public long[] ClassIds { get; }

        public static async Task<Fixture> CreateAsync(string time, int visits, int capacity = 4,
            DateOnly? validUntil = null, bool cancelSecondClass = false, bool synchronizeWrites = false,
            Action<IServiceCollection>? configureServices = null, DateTime? classStartsAt = null)
        {
            var factory = new MembershipFactory(EnrollmentRequestTime.Parse(time), synchronizeWrites, configureServices);
            try
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
                var room = await db.Rooms.OrderBy(x => x.Id).FirstAsync();
                var other = await db.Users.OrderBy(x => x.Id).FirstAsync();
                var user = new User
                {
                    Email = $"membership-{Guid.NewGuid():N}@example.com", PasswordHash = "not-used", Role = "user",
                    CreatedAt = CreatedAt.AddDays(-2)
                };
                var classes = Enumerable.Range(0, 3).Select(i => new Class
                {
                    RoomId = room.Id, Title = $"Membership class {i}", Capacity = capacity, StartsAt = classStartsAt ?? StartsAt,
                    DurationMinutes = 60, IsCancelled = i == 1 && cancelSecondClass
                }).ToArray();
                db.Users.Add(user);
                db.Classes.AddRange(classes);
                await db.SaveChangesAsync();
                var expiry = validUntil ?? ValidUntil;
                db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = visits, ValidUntil = expiry });
                await db.SaveChangesAsync();
                return new Fixture(factory, user, other, room, classes.Select(x => x.Id).ToArray(), expiry);
            }
            catch
            {
                factory.Dispose();
                throw;
            }
        }

        public HttpClient Authenticate(User user)
        {
            var client = Factory.CreateClient();
            var token = Factory.Services.GetRequiredService<AccessTokenService>().Create(user);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            return client;
        }

        public async Task<long> SeedAsync(int classIndex, int seats, string status = "active", bool own = true)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var enrollment = new Enrollment
            {
                ClassId = ClassIds[classIndex], Seats = seats, UserId = own ? _userId : OtherUser.Id,
                Status = status, CreatedAt = CreatedAt, CancelledAt = status == "cancelled" ? CreatedAt.AddHours(1) : null
            };
            db.Enrollments.Add(enrollment);
            await db.SaveChangesAsync();
            return enrollment.Id;
        }

        public async Task<HttpResponseMessage> CreateAsync(int classIndex, int seats, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
            {
                Content = JsonContent.Create(new { classId = ClassIds[classIndex], seats })
            };
            request.Headers.Add("Idempotency-Key", key);
            return await Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> ChangeAsync(long id, int seats) =>
            Client.PostAsJsonAsync($"/enrollments/{id}/seats", new { seats });

        public async Task<JsonElement> CardAsync(long id)
        {
            using var response = await Client.GetAsync($"/enrollments/{id}");
            var body = await ReadAsync(response, HttpStatusCode.OK);
            Assert.AreEqual(id, body.GetProperty("id").GetInt64());
            return body;
        }

        public async Task AssertStateAsync(int classIndex, int occupied, int visits, int? ownSeats, string status = "active")
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var classId = ClassIds[classIndex];
            var enrollments = await db.Enrollments.AsNoTracking().Where(x => x.ClassId == classId).ToListAsync();
            Assert.AreEqual(occupied, enrollments.Where(x => x.Status == "active").Sum(x => x.Seats));
            var booking = enrollments.SingleOrDefault(x => x.UserId == _userId);
            if (ownSeats is null)
            {
                Assert.IsNull(booking);
            }
            else
            {
                Assert.IsNotNull(booking);
                Assert.AreEqual(ownSeats.Value, booking!.Seats);
                Assert.AreEqual(status, booking.Status);
            }

            var pass = await db.Passes.AsNoTracking().SingleAsync(x => x.UserId == _userId);
            Assert.AreEqual(visits, pass.RemainingVisits);
            Assert.AreEqual(_validUntil, pass.ValidUntil);
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
        }
    }

    private sealed class MembershipFactory(DateTimeOffset now, bool synchronizeWrites,
        Action<IServiceCollection>? configureServices) : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(new FixedTime(now));
                if (synchronizeWrites)
                {
                    services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
                        options.Filters.Add(new MembershipWriteGateFilter(new MembershipWriteGate(true))));
                }
                configureServices?.Invoke(services);
            });
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}
