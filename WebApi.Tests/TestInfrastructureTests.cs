using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using DataAccessLayer.UnitOfWork;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using WebApi.Auth;
using WebApi.Enrollments;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public sealed class TestInfrastructureTests
{
    private static readonly DateTime CreatedAt = new(2030, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task StartsWithConfiguredPostgresAndRedis()
    {
        using var app = new ApiApplicationFactory();
        using var client = app.CreateClient();
        using var health = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.IsTrue(applied.Length > 0);
        CollectionAssert.AreEqual(db.Database.GetMigrations().ToArray(), applied);
        Assert.IsTrue(await db.Users.AnyAsync(x => x.Email == "user001@club.test"));

        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        await redis.GetDatabase().PingAsync();
        Assert.IsTrue(redis.IsConnected);
    }

    [TestMethod]
    public async Task IndependentRunsDoNotShareCommittedRows()
    {
        await using var runA = await TestDatabase.CreateRunAsync();
        await using var runB = await TestDatabase.CreateRunAsync();
        using var factory = new ApiApplicationFactory();
        using var appA = ForRun(factory, runA);
        using var appB = ForRun(factory, runB);
        using var scopeA = appA.Services.CreateScope();
        using var scopeB = appB.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<ClubDbContext>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<ClubDbContext>();
        Assert.AreNotEqual(dbA.Database.GetDbConnection().Database, dbB.Database.GetDbConnection().Database);

        var marker = $"run-{Guid.NewGuid():N}@example.com";
        dbA.Users.Add(new User { Email = marker, PasswordHash = "not-used", Role = "user", CreatedAt = CreatedAt });
        await dbA.SaveChangesAsync();

        using var readScopeA = appA.Services.CreateScope();
        var readA = readScopeA.ServiceProvider.GetRequiredService<ClubDbContext>();
        Assert.IsTrue(await readA.Users.AsNoTracking().AnyAsync(x => x.Email == marker));
        Assert.IsFalse(await dbB.Users.AsNoTracking().AnyAsync(x => x.Email == marker));
    }

    [TestMethod]
    public async Task EnrollmentCardAgreesAcrossRepositoryServiceAndHttp()
    {
        using var app = new ApiApplicationFactory();
        var fixture = await SeedBookingAsync(app.Services);
        using (var scope = app.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Enrollment;
            var entries = await repository.GetByUserAsync(fixture.Member.Id);
            Assert.IsTrue(entries.All(x => x.UserId == fixture.Member.Id));
            var saved = entries.Single(x => x.Id == fixture.Booking.Id);
            Assert.AreEqual(fixture.Booking.ClassId, saved.ClassId);
            Assert.AreEqual(2, saved.Seats);
            Assert.AreEqual("active", saved.Status);
            Assert.AreEqual(CreatedAt, saved.CreatedAt);
        }

        using (var scope = app.Services.CreateScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var card = await sender.Send(new GetEnrollmentCard(fixture.Booking.Id, fixture.Member.Id));
            Assert.IsNotNull(card);
            Assert.AreEqual(fixture.Booking.Id, card.Id);
            Assert.AreEqual("active", card.Status);
            Assert.AreEqual(2, card.Seats);
            Assert.AreEqual(fixture.Booking.ClassId, card.Class.Id);
            Assert.AreEqual(fixture.Pass.RemainingVisits, card.Pass.RemainingVisits);
            Assert.AreEqual(fixture.Pass.ValidUntil, card.Pass.ValidUntil);
            Assert.IsNull(await sender.Send(new GetEnrollmentCard(fixture.Booking.Id, fixture.ForeignUserId)));
        }

        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, fixture.Member.Email));
        using var response = await client.GetAsync($"/enrollments/{fixture.Booking.Id}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertCard(json.RootElement, fixture);
    }

    [TestMethod]
    public async Task SeededMemberCanLogInAndAllRoutesRequireJwt()
    {
        using var app = new ApiApplicationFactory();
        var fixture = await SeedBookingAsync(app.Services);
        using var client = app.CreateClient();
        var token = await LoginAsync(client, fixture.Member.Email);
        var before = await ReadWriteStateAsync(app.Services);
        var prefix = $"infra-{Guid.NewGuid():N}";
        const long missingId = long.MaxValue;
        var body = new { classId = missingId, seats = 1, ignored = true };
        RouteProbe[] routes =
        [
            new(HttpMethod.Get, "/analytics/load?from=2030-01-02&to=2030-01-04&groupBy=room", HttpStatusCode.Forbidden),
            new(HttpMethod.Get, "/schedule?from=2030-01-02T00:00:00Z&to=2030-01-04T00:00:00Z", HttpStatusCode.OK),
            new(HttpMethod.Get, $"/enrollments/{fixture.Booking.Id}", HttpStatusCode.OK),
            new(HttpMethod.Post, "/enrollments", HttpStatusCode.NotFound, body, "create"),
            new(HttpMethod.Post, "/enrollments/waitlist", HttpStatusCode.NotFound, body, "waitlist"),
            new(HttpMethod.Post, $"/enrollments/waitlist/{missingId}/cancel", HttpStatusCode.NotFound),
            new(HttpMethod.Post, $"/enrollments/{missingId}/cancel", HttpStatusCode.NotFound),
            new(HttpMethod.Post, $"/enrollments/{missingId}/seats", HttpStatusCode.NotFound, new { seats = 1, ignored = true })
        ];

        foreach (var credential in new string?[] { null, "invalid.jwt.token", token })
        {
            client.DefaultRequestHeaders.Authorization = credential is null ? null : new AuthenticationHeaderValue("Bearer", credential);
            foreach (var route in routes)
            {
                using var request = new HttpRequestMessage(route.Method, route.Path);
                AddKey(request, prefix, route);
                if (route.Body is not null)
                {
                    request.Content = JsonContent.Create(route.Body);
                }

                using var response = await client.SendAsync(request);
                var expected = credential == token ? route.MemberStatus : HttpStatusCode.Unauthorized;
                Assert.AreEqual(expected, response.StatusCode, $"{route.Method} {route.Path}");
            }

            Assert.AreEqual(before, await ReadWriteStateAsync(app.Services));
        }

        foreach (var route in routes.Where(x => x.Body is not null))
        {
            foreach (var malformed in new[] { false, true })
            {
                using var request = new HttpRequestMessage(route.Method, route.Path);
                AddKey(request, $"{prefix}-invalid-{malformed}", route);
                if (malformed)
                {
                    request.Content = new StringContent("{", Encoding.UTF8, "application/json");
                }

                using var response = await client.SendAsync(request);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, $"{route.Method} {route.Path}");
            }
        }

        Assert.AreEqual(before, await ReadWriteStateAsync(app.Services));
    }

    private static WebApplicationFactory<Program> ForRun(ApiApplicationFactory factory, PostgresRunDatabase run) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = run.ConnectionString
            })));

    private static async Task<string> LoginAsync(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("/auth/login", new { email, password = "Password123!" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.IsNotNull(login);
        Assert.IsFalse(string.IsNullOrWhiteSpace(login.AccessToken));
        return login.AccessToken;
    }

    private static void AddKey(HttpRequestMessage request, string prefix, RouteProbe route)
    {
        if (route.KeySuffix is not null)
        {
            request.Headers.Add("Idempotency-Key", $"{prefix}-{route.KeySuffix}");
        }
    }

    private static async Task<BookingFixture> SeedBookingAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var memberAndPass = await (
            from member in db.Users.AsNoTracking()
            join pass in db.Passes.AsNoTracking() on member.Id equals pass.UserId
            where member.Role == "user" && member.Email.StartsWith("user") && member.Email.EndsWith("@club.test")
            orderby member.Id, pass.Id
            select new { Member = member, Pass = pass }).FirstAsync();
        var foreignUserId = await db.Users.Where(x => x.Id != memberAndPass.Member.Id)
            .Select(x => x.Id).FirstAsync();
        var room = await db.Rooms.AsNoTracking().OrderBy(x => x.Id).FirstAsync();
        var scheduledClass = new Class
        {
            RoomId = room.Id,
            Title = "Test infrastructure booking",
            StartsAt = CreatedAt.AddDays(1),
            DurationMinutes = 60,
            Capacity = 8
        };
        var booking = new Enrollment
        {
            UserId = memberAndPass.Member.Id,
            Class = scheduledClass,
            Status = "active",
            Seats = 2,
            CreatedAt = CreatedAt
        };
        db.Enrollments.Add(booking);
        await db.SaveChangesAsync();
        return new BookingFixture(memberAndPass.Member, memberAndPass.Pass, room, scheduledClass, booking, foreignUserId);
    }

    private static async Task<string> ReadWriteStateAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var enrollments = await db.Enrollments.AsNoTracking().OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.ClassId, x.UserId, x.Status, x.Seats, x.CreatedAt, x.CancelledAt }).ToListAsync();
        var passes = await db.Passes.AsNoTracking().OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.UserId, x.RemainingVisits, x.ValidUntil }).ToListAsync();
        return JsonSerializer.Serialize(new { enrollments, passes });
    }

    private static void AssertCard(JsonElement card, BookingFixture fixture)
    {
        AssertFields(card, "id", "status", "seats", "createdAt", "class", "pass");
        Assert.AreEqual(fixture.Booking.Id, card.GetProperty("id").GetInt64());
        Assert.AreEqual("active", card.GetProperty("status").GetString());
        Assert.AreEqual(2, card.GetProperty("seats").GetInt32());
        Assert.AreEqual(CreatedAt, card.GetProperty("createdAt").GetDateTime());

        var scheduledClass = card.GetProperty("class");
        AssertFields(scheduledClass, "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        Assert.AreEqual(fixture.Class.Id, scheduledClass.GetProperty("id").GetInt64());
        Assert.AreEqual(fixture.Class.Title, scheduledClass.GetProperty("title").GetString());
        Assert.AreEqual(fixture.Class.StartsAt, scheduledClass.GetProperty("startsAt").GetDateTime());
        Assert.AreEqual(fixture.Class.DurationMinutes, scheduledClass.GetProperty("durationMinutes").GetInt32());
        Assert.IsFalse(scheduledClass.GetProperty("isCancelled").GetBoolean());
        var room = scheduledClass.GetProperty("room");
        AssertFields(room, "id", "name");
        Assert.AreEqual(fixture.Room.Id, room.GetProperty("id").GetInt64());
        Assert.AreEqual(fixture.Room.Name, room.GetProperty("name").GetString());

        var pass = card.GetProperty("pass");
        AssertFields(pass, "remainingVisits", "validUntil");
        Assert.AreEqual(fixture.Pass.RemainingVisits, pass.GetProperty("remainingVisits").GetInt32());
        Assert.AreEqual(fixture.Pass.ValidUntil, pass.GetProperty("validUntil").Deserialize<DateOnly>());
    }

    private static void AssertFields(JsonElement json, params string[] fields) =>
        CollectionAssert.AreEquivalent(fields, json.EnumerateObject().Select(x => x.Name).ToArray());

    private sealed record BookingFixture(User Member, Pass Pass, Room Room, Class Class, Enrollment Booking, long ForeignUserId);

    private sealed record RouteProbe(HttpMethod Method, string Path, HttpStatusCode MemberStatus,
        object? Body = null, string? KeySuffix = null);
}
