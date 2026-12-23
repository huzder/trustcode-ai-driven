using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Common.Caching;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace WebApi.Tests;

public sealed partial class MembershipTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RateLimitAppliesToCachedResponses(bool replay)
    {
        using var f = await Fixture.CreateAsync(Daytime, 5);
        using var created = await f.CreateAsync(0, 2, "booking-41");
        var id = (await ReadAsync(created, HttpStatusCode.Created)).GetProperty("id").GetInt64();
        AssertBooking(await f.CardAsync(id), "active", 2);
        for (var i = 0; i < 58; i++)
        {
            using var response = await f.Client.GetAsync($"/enrollments/{id}");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        using var limited = replay ? await f.CreateAsync(0, 2, "booking-41") :
            await f.Client.GetAsync($"/enrollments/{id}");
        await ReadAsync(limited, HttpStatusCode.TooManyRequests);
        await f.AssertStateAsync(0, occupied: 2, visits: 3, ownSeats: 2);
    }

    [TestMethod]
    public async Task WarmedCardReflectsSeatUpdate()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5);
        var id = await f.SeedAsync(0, 2);
        var before = await f.CardAsync(id);
        AssertBooking(before, "active", 2);
        using var changed = await f.ChangeAsync(id, 3);
        var card = await ReadAsync(changed, HttpStatusCode.OK);
        AssertFields(card, "id", "status", "seats", "createdAt", "class", "pass");
        Assert.AreEqual(id, card.GetProperty("id").GetInt64());
        Assert.AreEqual(before.GetProperty("createdAt").GetString(), card.GetProperty("createdAt").GetString());
        var scheduled = card.GetProperty("class");
        AssertFields(scheduled, "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        Assert.AreEqual(f.ClassIds[0], scheduled.GetProperty("id").GetInt64());
        var room = scheduled.GetProperty("room");
        AssertFields(room, "id", "name");
        Assert.AreEqual(f.Room.Id, room.GetProperty("id").GetInt64());
        Assert.AreEqual(f.Room.Name, room.GetProperty("name").GetString());
        foreach (var current in new[] { card, await f.CardAsync(id), await f.CardAsync(id) })
        {
            AssertBooking(current, "active", 3);
            AssertPass(current, 4, "2026-09-22");
        }
        await f.AssertStateAsync(0, occupied: 3, visits: 4, ownSeats: 3);
    }

    [TestMethod]
    public async Task ChangedWaitlistBodyIsNotApplied()
    {
        const int capacity = 4;
        using var f = await Fixture.CreateAsync(Daytime, 5, capacity: capacity);
        var firstBooking = await f.SeedAsync(0, capacity, own: false);
        var secondBooking = await f.SeedAsync(1, capacity, own: false);
        using var first = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[0], 2, "shared-41");
        var receipt = await ReadAsync(first, HttpStatusCode.Created);
        AssertWaitlistReceipt(receipt, f.ClassIds[0], 2, 1);
        using var changed = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[1], 1, "shared-41");
        await AssertConflictAsync(changed, "idempotency-body-mismatch");
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var entries = await db.Enrollments.AsNoTracking()
            .Where(x => f.ClassIds.Contains(x.ClassId) && x.Id != firstBooking && x.Id != secondBooking)
            .ToListAsync();
        Assert.AreEqual(1, entries.Count);
        var entry = entries.Single();
        Assert.AreEqual(receipt.GetProperty("id").GetInt64(), entry.Id);
        Assert.AreEqual(f.ClassIds[0], entry.ClassId);
        Assert.AreEqual(f.UserId, entry.UserId);
        Assert.AreEqual("waitlist", entry.Status);
        Assert.AreEqual(2, entry.Seats);
        var pass = await db.Passes.AsNoTracking().SingleAsync(x => x.UserId == f.UserId);
        Assert.AreEqual(5, pass.RemainingVisits);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentReplayAppliesOnce()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5, synchronizeWrites: true);
        var left = f.CreateAsync(0, 2, "concurrent-41");
        var right = f.CreateAsync(0, 2, "concurrent-41");
        await Task.WhenAll(left, right);
        using var first = await left;
        using var second = await right;
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        await f.AssertStateAsync(0, occupied: 2, visits: 3, ownSeats: 2);
    }

    [TestMethod]
    [DataRow("absent")]
    [DataRow("")]
    [DataRow("   ")]
    public async Task EnrollmentRejectsMissingOrBlankKey(string key)
    {
        using var f = await Fixture.CreateAsync(Daytime, 5);
        using var response = await KeyedPostAsync(f.Client, "/enrollments", f.ClassIds[0], 2,
            key == "absent" ? null : key);
        await ReadAsync(response, HttpStatusCode.BadRequest);
        await f.AssertStateAsync(0, occupied: 0, visits: 5, ownSeats: null);
    }

    [TestMethod]
    public async Task EnrollmentReplayReturnsOriginalResponse()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5);
        using var first = await f.CreateAsync(0, 2, "booking-41");
        var receipt = await ReadAsync(first, HttpStatusCode.Created);
        AssertBooking(receipt, "active", 2);
        using var changed = await f.ChangeAsync(receipt.GetProperty("id").GetInt64(), 3);
        AssertBooking(await ReadAsync(changed, HttpStatusCode.OK), "active", 3);
        using var replay = await f.CreateAsync(0, 2, "booking-41");
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        await f.AssertStateAsync(0, occupied: 3, visits: 2, ownSeats: 3);
    }

    [TestMethod]
    public async Task OverlappingReadCannotRestoreStaleCard()
    {
        var probe = new CacheWriteProbe();
        using var f = await Fixture.CreateAsync(Daytime, 5, configureServices: services =>
            services.AddSingleton<ICacheService>(sp => new ProbedCache(
                new RedisCacheService(sp.GetRequiredService<IConnectionMultiplexer>(), TimeSpan.FromMinutes(5)), probe)));
        var id = await f.SeedAsync(0, 2);
        var oldRead = f.CardAsync(id);
        try
        {
            await probe.SnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var changed = await f.ChangeAsync(id, 3).WaitAsync(TimeSpan.FromSeconds(15));
            AssertBooking(await ReadAsync(changed, HttpStatusCode.OK), "active", 3);
        }
        finally
        {
            probe.Release.TrySetResult(true);
        }

        AssertBooking(await oldRead, "active", 2);
        var hitsBefore = Volatile.Read(ref probe.Hits);
        foreach (var card in new[] { await f.CardAsync(id), await f.CardAsync(id) })
        {
            AssertBooking(card, "active", 3);
            AssertPass(card, 4, "2026-09-22");
        }
        Assert.AreEqual(hitsBefore + 2, Volatile.Read(ref probe.Hits));
        await f.AssertStateAsync(0, occupied: 3, visits: 4, ownSeats: 3);
    }

    [TestMethod]
    public async Task RedisIdempotencyIsolatesUserAndEndpoint()
    {
        const int capacity = 4;
        using var f = await Fixture.CreateAsync(Daytime, 5, capacity: capacity);
        await f.SeedAsync(2, capacity, own: false);
        using var first = await f.CreateAsync(0, 2, "shared-41");
        var receipt = await ReadAsync(first, HttpStatusCode.Created);
        var redis = f.Factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var originalKey = FormattableString.Invariant($"idempotency:POST:/enrollments:{f.UserId}:shared-41");
        var originalRecord = await redis.StringGetAsync(originalKey);
        Assert.IsFalse(originalRecord.IsNull);
        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var other = new User
        {
            Email = $"cache-{Guid.NewGuid():N}@example.com", PasswordHash = "not-used", Role = "user", CreatedAt = CreatedAt
        };
        db.Users.Add(other);
        await db.SaveChangesAsync();
        db.Passes.Add(new Pass { UserId = other.Id, RemainingVisits = 5, ValidUntil = ValidUntil });
        await db.SaveChangesAsync();

        using var otherClient = f.Authenticate(other);
        using var otherCreate = await KeyedPostAsync(otherClient, "/enrollments", f.ClassIds[1], 1, "shared-41");
        var otherReceipt = await ReadAsync(otherCreate, HttpStatusCode.Created);
        var otherId = otherReceipt.GetProperty("id").GetInt64();
        Assert.AreNotEqual(receipt.GetProperty("id").GetInt64(), otherId);
        Assert.AreEqual(f.ClassIds[1], otherReceipt.GetProperty("classId").GetInt64());
        using var queue = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[2], 1, "shared-41");
        var queueReceipt = await ReadAsync(queue, HttpStatusCode.Created);
        AssertWaitlistReceipt(queueReceipt, f.ClassIds[2], 1, 1);
        Assert.AreNotEqual(receipt.GetProperty("id").GetInt64(), queueReceipt.GetProperty("id").GetInt64());
        Assert.AreEqual(originalRecord, await redis.StringGetAsync(originalKey));
        Assert.IsFalse((await redis.StringGetAsync(FormattableString.Invariant(
            $"idempotency:POST:/enrollments:{other.Id}:shared-41"))).IsNull);
        Assert.IsFalse((await redis.StringGetAsync(FormattableString.Invariant(
            $"idempotency:POST:/enrollments/waitlist:{f.UserId}:shared-41"))).IsNull);
        var saved = await db.Enrollments.AsNoTracking().SingleAsync(x => x.Id == otherId);
        Assert.AreEqual(other.Id, saved.UserId);
        Assert.AreEqual(1, saved.Seats);
        await f.AssertStateAsync(0, occupied: 2, visits: 3, ownSeats: 2);
        await f.AssertStateAsync(2, occupied: capacity, visits: 3, ownSeats: 1, status: "waitlist");
    }

    [TestMethod]
    public async Task RejectedUpdatePreservesCard()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5, capacity: 8);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(0, 6, own: false);
        AssertBooking(await f.CardAsync(id), "active", 2);
        using var rejected = await f.ChangeAsync(id, 0);
        await ReadAsync(rejected, HttpStatusCode.BadRequest);
        var card = await f.CardAsync(id);
        AssertBooking(card, "active", 2);
        AssertPass(card, 5, "2026-09-22");
        await f.AssertStateAsync(0, occupied: 8, visits: 5, ownSeats: 2);
    }

    [TestMethod]
    public async Task WriteRoutesValidateInputAndProtectWarmedCards()
    {
        using var f = await Fixture.CreateAsync(Daytime, 5, capacity: 2, cancelSecondClass: true);
        var id = await f.SeedAsync(0, 2);
        AssertBooking(await f.CardAsync(id), "active", 2);
        using var foreign = f.Authenticate(f.OtherUser);
        using var foreignCard = await foreign.GetAsync($"/enrollments/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, foreignCard.StatusCode);
        using var foreignWrite = await foreign.PostAsJsonAsync($"/enrollments/{id}/seats", new { seats = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, foreignWrite.StatusCode);
        using var anonymous = f.Factory.CreateClient();
        using var noToken = await anonymous.PostAsJsonAsync($"/enrollments/{id}/seats", new { seats = 1 });
        Assert.AreEqual(HttpStatusCode.Unauthorized, noToken.StatusCode);
        using var invalidId = await f.Client.PostAsJsonAsync("/enrollments/invalid/seats", new { seats = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidId.StatusCode);
        foreach (var json in new string?[] { null, "{}", "{", "{\"seats\":\"1\"}" })
        {
            using var content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await f.Client.PostAsync($"/enrollments/{id}/seats", content);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var overflow = await f.ChangeAsync(id, 3);
        await AssertConflictAsync(overflow, "capacity-exceeded");
        using var cancelled = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[1], 1, "cancelled");
        await AssertConflictAsync(cancelled, "class-cancelled");
        using var missingClass = await KeyedPostAsync(f.Client, "/enrollments/waitlist", -1, 1, "missing");
        Assert.AreEqual(HttpStatusCode.NotFound, missingClass.StatusCode);
        using var missingKey = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[2], 1, null);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingKey.StatusCode);
        using var invalidWaitlist = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[2], 0, "invalid");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidWaitlist.StatusCode);
        await f.AssertStateAsync(0, occupied: 2, visits: 5, ownSeats: 2);
        await f.AssertStateAsync(2, occupied: 0, visits: 5, ownSeats: null);
    }

    [TestMethod]
    public async Task WaitlistPositionsAndExactReplayDoNotConsumeVisits()
    {
        const int capacity = 4;
        using var f = await Fixture.CreateAsync(Daytime, 5, capacity: capacity);
        await f.SeedAsync(0, capacity, own: false);
        using var first = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[0], 2, "first");
        var firstReceipt = await ReadAsync(first, HttpStatusCode.Created);
        AssertWaitlistReceipt(firstReceipt, f.ClassIds[0], 2, 1);
        using var other = f.Authenticate(f.OtherUser);
        using var second = await KeyedPostAsync(other, "/enrollments/waitlist", f.ClassIds[0], 1, "second");
        AssertWaitlistReceipt(await ReadAsync(second, HttpStatusCode.Created), f.ClassIds[0], 1, 2);
        using var replay = await KeyedPostAsync(f.Client, "/enrollments/waitlist", f.ClassIds[0], 2, "first");
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        await f.AssertStateAsync(0, occupied: capacity, visits: 5, ownSeats: 2, status: "waitlist");
    }

    private static async Task<HttpResponseMessage> KeyedPostAsync(HttpClient client, string path,
        long classId, int seats, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { classId, seats, ignored = true })
        };
        if (key is not null)
        {
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        }
        return await client.SendAsync(request);
    }

    private static void AssertWaitlistReceipt(JsonElement receipt, long classId, int seats, int position)
    {
        AssertFields(receipt, "id", "classId", "seats", "position", "createdAt");
        Assert.IsTrue(receipt.GetProperty("id").GetInt64() > 0);
        Assert.AreEqual(classId, receipt.GetProperty("classId").GetInt64());
        Assert.AreEqual(seats, receipt.GetProperty("seats").GetInt32());
        Assert.AreEqual(position, receipt.GetProperty("position").GetInt32());
        Assert.AreEqual(Daytime, receipt.GetProperty("createdAt").GetString());
    }

    private sealed class CacheWriteProbe
    {
        public readonly TaskCompletionSource<bool> SnapshotReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Hits;
    }

    private sealed class ProbedCache(ICacheService inner, CacheWriteProbe probe) : ICacheService
    {
        public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
        {
            var result = await inner.GetAsync<T>(key, ct);
            if (result is EnrollmentCard)
            {
                Interlocked.Increment(ref probe.Hits);
            }
            return result;
        }

        public async Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default)
        {
            if (value is EnrollmentCard { Seats: 2 } && probe.SnapshotReady.TrySetResult(true))
            {
                await probe.Release.Task.WaitAsync(ct);
            }
            await inner.SetAsync(key, value, ttl, ct);
        }

        public Task RemoveAsync(string key, CancellationToken ct = default) => inner.RemoveAsync(key, ct);
    }
}
