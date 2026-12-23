using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using WebApi.Auth;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public sealed class EnrollmentHttpContractTests
{
    private const string Bookings = "/enrollments";
    private const string Queue = Bookings + "/waitlist";
    private const long MissingId = long.MaxValue;
    private static readonly DateTimeOffset Now = new(2026, 9, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly PassExpiry = new(2026, 10, 22);
    private const string From = "2026-09-22T09:00:00Z";
    private const string To = "2026-09-22T10:00:00Z";
    private const string Day = "2026-09-22";

    [TestMethod]
    public async Task ActiveBookingCannotCancelAtStart()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(2, Now.AddHours(1));
        var booking = await f.Book(f.A, c, 2);
        JoinReceipt(await f.Join(f.B, c, 1, "head"), c, 1, 1, Now);
        var before = await f.State();
        f.Clock.Now = Now.AddHours(1);

        Problem(await f.Send(HttpMethod.Post, $"{Bookings}/{booking.Id}/cancel", f.A), 409, "class-started");
        Assert.AreEqual(before, await f.State());
    }

    [TestMethod]
    public async Task AnalyticsGroupsAndDateBounds()
    {
        await using var f = await Fixture.Create();
        var first = await f.AddClass(5);
        var second = await f.AddClass(8);
        await f.Book(f.A, first, 1);
        await f.Book(f.B, first, 2);
        await f.Book(f.A, first, 2, cancelled: true);
        await f.Book(f.C, second, 4);
        await f.AddClass(9, new DateTimeOffset(2026, 9, 23, 0, 0, 0, TimeSpan.Zero));
        await f.AddClass(10, room: await f.AddRoom());
        var before = await f.State();

        var items = Items((await f.Send(HttpMethod.Get, Analytics(f.Room.Id), f.Admin)).Json(200));
        CheckAnalyticsRow(items.Single(), Day, f.Room, 2, 13, 7);
        items = Items((await f.Send(HttpMethod.Get, Analytics(f.Room.Id, "2026-09-23"), f.Admin)).Json(200));
        Assert.AreEqual(2, items.Length);
        CheckAnalyticsRow(items.Single(i => i.GetProperty("date").GetString() == Day), Day, f.Room, 2, 13, 7);
        CheckAnalyticsRow(items.Single(i => i.GetProperty("date").GetString() == "2026-09-23"),
            "2026-09-23", f.Room, 1, 9, 0);

        foreach (var query in new[]
        {
            $"to={Day}", $"from={Day}", $"from=2026-02-30&to={Day}", $"from={From}&to={Day}",
            $"from={Day}&to={To}", $"from={Day}&to=2026-09-21", $"from={Day}&to={Day}&roomId=abc"
        })
        {
            Problem(await f.Send(HttpMethod.Get, $"/analytics/load?{query}", f.Admin), 400);
            Assert.AreEqual(before, await f.State());
        }
    }

    [TestMethod]
    public async Task BookingValidationAndOwnerIsolation()
    {
        await using var f = await Fixture.Create();
        var booking = await f.Book(f.A, await f.AddClass(), 2);
        var before = await f.State();
        foreach (var (method, suffix, body) in new (HttpMethod, string, string?)[]
        {
            (HttpMethod.Get, "", null), (HttpMethod.Post, "/seats", "{\"seats\":3}"),
            (HttpMethod.Post, "/cancel", null)
        })
        {
            Problem(await f.Send(method, $"{Bookings}/abc{suffix}", f.A, body), 400);
            Problem(await f.Send(method, $"{Bookings}/{MissingId}{suffix}", f.A, body), 404);
            Problem(await f.Send(method, $"{Bookings}/{booking.Id}{suffix}", f.B, body), 404);
            Problem(await f.Send(method, $"{Bookings}/{booking.Id}{suffix}", f.Admin, body), 404);
        }

        foreach (var body in new string?[] { null, "{}", "{\"seats\":0}", "{\"seats\":1.5}", "{" })
            Problem(await f.Send(HttpMethod.Post, $"{Bookings}/{booking.Id}/seats", f.A, body), 400);

        Assert.AreEqual(before, await f.State());
    }

    [TestMethod]
    public async Task CancelPromotesInQueueOrderBeforeResponse()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(3);
        var original = await f.Book(f.A, c, 3);
        var first = JoinReceipt(await f.Join(f.B, c, 2, "head"), c, 2, 1, Now);
        f.Clock.Now = Now.AddSeconds(1);
        var second = JoinReceipt(await f.Join(f.C, c, 2, "tail"), c, 2, 2, f.Clock.Now);
        var queuedTail = (await f.Rows(c)).Single(e => e.Id == second);
        f.Clock.Now = Now.AddSeconds(2);

        var cancelPath = $"{Bookings}/{original.Id}/cancel";
        var cancellation = await f.Send(HttpMethod.Post, cancelPath, f.A);
        CheckCancelled(cancellation.Json(200), original.Id, 3);
        var after = await f.Rows(c);
        var promoted = after.Single(e => e.Status == "active");
        Assert.AreEqual(f.B.Id, promoted.UserId);
        Assert.AreEqual(2, promoted.Seats);
        Assert.AreNotEqual(first, promoted.Id);
        Assert.AreNotEqual(second, promoted.Id);
        Assert.AreEqual(queuedTail.Status, after.Single(e => e.Id == second).Status);
        Assert.AreEqual(9, await f.Visits(f.A));
        Assert.AreEqual(4, await f.Visits(f.B));
        Assert.AreEqual(6, await f.Visits(f.C));

        var schedule = Schedule(f.Room.Id, to: "2026-09-22T13:00:00Z");
        var forB = Page((await f.Send(HttpMethod.Get, schedule, f.B)).Json(200)).Single();
        var forC = Page((await f.Send(HttpMethod.Get, schedule, f.C)).Json(200)).Single();
        Assert.AreEqual(2, Int(forB, "mySeats"));
        Assert.AreEqual(1, Int(forB, "freeSeats"));
        Assert.AreEqual(0, Int(forC, "mySeats"));
        CheckCard((await f.Send(HttpMethod.Get, $"{Bookings}/{promoted.Id}", f.B)).Json(200), promoted.Id, c, f.Room, 2, 4);

        var state = await f.State();
        var retry = await f.Send(HttpMethod.Post, cancelPath, f.A);
        CheckCancelled(retry.Json(200), original.Id, 3);
        Assert.AreEqual(cancellation.Text, retry.Text);
        Assert.AreEqual(state, await f.State());
    }

    [TestMethod]
    public async Task CancelThenRepeatAfterStart()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(2, Now.AddHours(1));
        var original = await f.Book(f.A, c, 2);
        var path = $"{Bookings}/{original.Id}";
        f.Clock.Now = Now.AddHours(1).AddSeconds(-1);
        CheckCard((await f.Send(HttpMethod.Get, path, f.A)).Json(200), original.Id, c, f.Room, 2, 6);

        var first = await f.Send(HttpMethod.Post, path + "/cancel", f.A);
        CheckCancelled(first.Json(200), original.Id, 0);
        Assert.IsFalse((await f.Rows(c)).Any(e => e.Status == "active"));
        Assert.AreEqual(6, await f.Visits(f.A));
        var state = await f.State();
        f.Clock.Now = Now.AddHours(1);
        var second = await f.Send(HttpMethod.Post, path + "/cancel", f.A);
        CheckCancelled(second.Json(200), original.Id, 0);
        Assert.AreEqual(first.Text, second.Text);
        Assert.AreEqual(state, await f.State());
        CheckCard((await f.Send(HttpMethod.Get, path, f.A)).Json(200), original.Id, c, f.Room, 2, 6, "cancelled");
    }

    [TestMethod]
    public async Task ClubCancellationPreservesExistingBookings()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(5, Now.AddHours(1), cancelled: true);
        var original = await f.Book(f.A, c, 2);
        f.Clock.Now = Now.AddHours(1).AddMinutes(1);
        var before = await f.State();

        var failure = Problem(await f.CreateBooking(f.B, c, 1, "club-cancelled"), 409);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.GetProperty("reason").GetString()));
        Assert.AreEqual(before, await f.State());
        var path = $"{Bookings}/{original.Id}";
        CheckCard((await f.Send(HttpMethod.Get, path, f.A)).Json(200), original.Id, c, f.Room, 2, 6);
        var result = (await f.Send(HttpMethod.Post, path + "/cancel", f.A)).Json(200);
        CheckCancelled(result, original.Id, Int(result, "refundedVisits"));
        CheckCard((await f.Send(HttpMethod.Get, path, f.A)).Json(200), original.Id, c, f.Room, 2,
            await f.Visits(f.A), "cancelled");
        Assert.AreEqual(2, (await f.Rows(c)).Single().Seats);
    }

    [TestMethod]
    public async Task ConcurrentBookingPreservesCapacity()
    {
        await using var f = await Fixture.Create(visits: 3);
        var c = await f.AddClass(1, Now.AddHours(1));
        var results = await Task.WhenAll(f.CreateBooking(f.A, c, 1, "race-a"), f.CreateBooking(f.B, c, 1, "race-b"));
        CollectionAssert.AreEquivalent(new[] { 201, 409 }, results.Select(r => r.Status).ToArray());
        var loser = Problem(results.Single(r => r.Status == 409), 409);
        Assert.IsFalse(string.IsNullOrWhiteSpace(loser.GetProperty("reason").GetString()));
        var active = (await f.Rows(c)).Single();
        Assert.AreEqual("active", active.Status);
        Assert.AreEqual(1, active.Seats);
        Assert.AreEqual(results[0].Status == 201 ? f.A.Id : f.B.Id, active.UserId);
        Assert.AreEqual(active.Id, CreatedReceipt(results.Single(r => r.Status == 201), c, 1, Now));
        Assert.AreEqual(results[0].Status == 201 ? 2 : 3, await f.Visits(f.A));
        Assert.AreEqual(results[1].Status == 201 ? 2 : 3, await f.Visits(f.B));
    }

    [TestMethod]
    public async Task CreateRepeatAndCreateSeparateBooking()
    {
        await using var f = await Fixture.Create(visits: 8);
        var c = await f.AddClass(5, Now.AddHours(1));
        var body = JsonSerializer.Serialize(new { classId = c.Id, seats = 2, userId = 999 });
        var first = await f.Send(HttpMethod.Post, Bookings, f.A, body, "booking-a");
        var firstId = CreatedReceipt(first, c, 2, Now);
        Assert.AreEqual(6, await f.Visits(f.A));
        var state = await f.State();

        var repeat = await f.Send(HttpMethod.Post, Bookings, f.A, body, "booking-a");
        Assert.AreEqual(firstId, CreatedReceipt(repeat, c, 2, Now));
        Assert.AreEqual(first.Text, repeat.Text);
        Assert.AreEqual(state, await f.State());
        var second = await f.Send(HttpMethod.Post, Bookings, f.A, body, "booking-b");
        var secondId = CreatedReceipt(second, c, 2, Now);
        Assert.AreNotEqual(firstId, secondId);
        var rows = await f.Rows(c);
        Assert.IsTrue(rows.All(e => e.UserId == f.A.Id && e.Status == "active"));
        CollectionAssert.AreEquivalent(new[] { firstId, secondId }, rows.Select(e => e.Id).ToArray());
        Assert.AreEqual(4, rows.Sum(e => e.Seats));
        Assert.AreEqual(4, await f.Visits(f.A));
    }

    [TestMethod]
    public async Task CreateValidationAndNotFound()
    {
        await using var f = await Fixture.Create();
        await CheckWriteValidation(f, Bookings, await f.AddClass());
    }

    [TestMethod]
    public async Task IdempotencyIsScopedAndRejectsBodyMutation()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(2);
        var a = CreatedReceipt(await f.CreateBooking(f.A, c, 1, "shared"), c, 1, Now);
        var state = await f.State();
        Problem(await f.CreateBooking(f.A, c, 2, "shared"), 409, "idempotency-body-mismatch");
        Assert.AreEqual(state, await f.State());
        var b = CreatedReceipt(await f.CreateBooking(f.B, c, 1, "shared"), c, 1, Now);
        Assert.AreNotEqual(a, b);
        Assert.AreEqual(f.B.Id, (await f.Rows(c)).Single(e => e.Id == b).UserId);
        var queueId = JoinReceipt(await f.Join(f.A, c, 1, "shared"), c, 1, 1, Now);
        Assert.AreNotEqual(a, queueId);
        Assert.IsTrue(await f.Redis.KeyExistsAsync($"idempotency:POST:/enrollments:{f.A.Id}:shared"));
        Assert.IsTrue(await f.Redis.KeyExistsAsync($"idempotency:POST:/enrollments/waitlist:{f.A.Id}:shared"));

        var refused = Problem(await f.CreateBooking(f.C, c, 1, "after-refusal"), 409);
        Assert.AreNotEqual("idempotency-body-mismatch", refused.GetProperty("reason").GetString());
        state = await f.State();
        Problem(await f.CreateBooking(f.C, c, 2, "after-refusal"), 409, "idempotency-body-mismatch");
        Problem(await f.Join(f.A, c, 2, "shared"), 409, "idempotency-body-mismatch");
        Assert.AreEqual(state, await f.State());
        await f.SetCapacity(c, 4);
        Problem(await f.CreateBooking(f.C, c, 2, "after-refusal"), 409, "idempotency-body-mismatch");
        var retries = await Task.WhenAll(f.CreateBooking(f.C, c, 1, "after-refusal"),
            f.CreateBooking(f.C, c, 1, "after-refusal"));
        var recovered = CreatedReceipt(retries[0], c, 1, Now);
        Assert.AreEqual(recovered, CreatedReceipt(retries[1], c, 1, Now));
        Assert.AreEqual(recovered, (await f.Rows(c)).Single(e => e.UserId == f.C.Id && e.Status == "active").Id);
        Assert.AreEqual(5, await f.Visits(f.C));
    }

    [TestMethod]
    public async Task JwtAndAdminPolicy()
    {
        await using var f = await Fixture.Create();
        var routes = await PrepareRoutes(f);
        var before = await f.State();
        foreach (var route in routes)
        {
            (await f.Send(route.Method, route.Path, body: route.Body, key: route.Key)).Expect(401);
            (await f.Send(route.Method, route.Path, body: route.Body, key: route.Key, invalidToken: true)).Expect(401);
        }
        (await f.Send(HttpMethod.Get, Analytics(f.Room.Id), f.A)).Expect(403);
        Assert.AreEqual(before, await f.State());
        await ExerciseRoutes(f, routes);
    }

    [TestMethod]
    public async Task LiteralRoutesAndControllerOwnership()
    {
        await using var f = await Fixture.Create();
        var routes = await PrepareRoutes(f);
        var controllers = routes.Select(r => r.Controller).ToHashSet(StringComparer.Ordinal);
        var actual = new List<string>();
        foreach (var endpoint in f.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (action is null || !controllers.Contains(action.ControllerTypeInfo.Name))
                continue;

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>();
            Assert.IsNotNull(methods);
            actual.AddRange(methods.HttpMethods.Select(m =>
                $"{m} {endpoint.RoutePattern.RawText!.TrimStart('/')} {action.ControllerTypeInfo.Name}"));
        }

        CollectionAssert.AreEquivalent(routes.Select(r => $"{r.Method} {r.Pattern} {r.Controller}").ToArray(), actual.ToArray());
        foreach (var route in routes)
        {
            var user = route.Controller == "AnalyticsController" ? f.Admin : f.A;
            (await f.Send(route.Method, "/api" + route.Path, user, route.Body, route.Key)).Expect(404);
            (await f.Send(route.Method, "/v1" + route.Path, user, route.Body, route.Key)).Expect(404);
        }
        await ExerciseRoutes(f, routes);
    }

    [TestMethod]
    public async Task ResizeReturnsFullCurrentCard()
    {
        await using var f = await Fixture.Create();
        var firstClass = await f.AddClass();
        var secondClass = await f.AddClass();
        var first = await f.Book(f.A, firstClass, 2);
        var second = await f.Book(f.A, secondClass, 1);
        var firstPath = $"{Bookings}/{first.Id}";
        var secondPath = $"{Bookings}/{second.Id}";
        CheckCard((await f.Send(HttpMethod.Get, firstPath, f.A)).Json(200), first.Id, firstClass, f.Room, 2, 6);
        CheckCard((await f.Send(HttpMethod.Get, secondPath, f.A)).Json(200), second.Id, secondClass, f.Room, 1, 6);

        foreach (var (seats, visits) in new[] { (3, 5), (1, 7) })
        {
            var result = await f.Send(HttpMethod.Post, firstPath + "/seats", f.A, JsonSerializer.Serialize(new { seats }));
            CheckCard(result.Json(200), first.Id, firstClass, f.Room, seats, visits);
            CheckCard((await f.Send(HttpMethod.Get, firstPath, f.A)).Json(200), first.Id, firstClass, f.Room, seats, visits);
            CheckCard((await f.Send(HttpMethod.Get, secondPath, f.A)).Json(200), second.Id, secondClass, f.Room, 1, visits);
            Assert.AreEqual(seats, (await f.Rows(firstClass)).Single().Seats);
            Assert.AreEqual(visits, await f.Visits(f.A));
        }
    }

    [TestMethod]
    public async Task SchedulePagesTimeAndAggregates()
    {
        await using var f = await Fixture.Create();
        var classes = new List<Class>();
        for (var i = 0; i < 25; i++)
            classes.Add(await f.AddClass(6, Now.AddMinutes(i)));
        await f.AddClass(start: Now.AddMinutes(30), cancelled: true);
        await f.AddClass(start: Now.AddHours(1));
        await f.Book(f.A, classes[0], 1);
        await f.Book(f.A, classes[0], 2);
        await f.Book(f.B, classes[0], 1);
        await f.Book(f.B, classes[0], 1, cancelled: true);
        var path = Schedule(f.Room.Id, "2026-09-22T12:00:00+03:00", "2026-09-22T10:00:00");
        var first = (await f.Send(HttpMethod.Get, path, f.A)).Json(200);
        var firstPage = Page(first);
        Assert.AreEqual(20, firstPage.Length);
        var token = first.GetProperty("continuationToken").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        var second = (await f.Send(HttpMethod.Get, path + "&continuationToken=" + Uri.EscapeDataString(token!), f.A)).Json(200);
        var secondPage = Page(second);
        Assert.AreEqual(5, secondPage.Length);
        Assert.AreEqual(JsonValueKind.Null, second.GetProperty("continuationToken").ValueKind);

        var combined = firstPage.Concat(secondPage).ToArray();
        CollectionAssert.AreEqual(classes.Select(c => c.Id).ToArray(), combined.Select(i => Long(i, "classId")).ToArray());
        for (var i = 0; i < combined.Length; i++)
        {
            var item = combined[i];
            Assert.AreEqual(new DateTimeOffset(classes[i].StartsAt), Utc(item, "startsAt"));
            CheckRoom(item.GetProperty("room"), f.Room);
            Assert.AreEqual(6, Int(item, "capacity"));
            Assert.AreEqual(i == 0 ? 3 : 0, Int(item, "mySeats"));
            Assert.AreEqual(i == 0 ? 2 : 6, Int(item, "freeSeats"));
        }
    }

    [TestMethod]
    public async Task ScheduleValidationAndRoomFilter()
    {
        await using var f = await Fixture.Create();
        var first = await f.AddClass(start: Now);
        var second = await f.AddClass(start: Now.AddMinutes(1));
        await f.AddClass(start: Now.AddMinutes(2), room: await f.AddRoom());
        var before = await f.State();
        var path = Schedule(f.Room.Id);
        var limited = (await f.Send(HttpMethod.Get, path + "&limit=1", f.A)).Json(200);
        Assert.AreEqual(first.Id, Long(Page(limited).Single(), "classId"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(limited.GetProperty("continuationToken").GetString()));
        var all = (await f.Send(HttpMethod.Get, path + "&limit=100", f.A)).Json(200);
        CollectionAssert.AreEqual(new[] { first.Id, second.Id }, Page(all).Select(i => Long(i, "classId")).ToArray());
        Assert.AreEqual(JsonValueKind.Null, all.GetProperty("continuationToken").ValueKind);
        var empty = (await f.Send(HttpMethod.Get, Schedule(MissingId), f.A)).Json(200);
        Assert.AreEqual(0, Page(empty).Length);
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("continuationToken").ValueKind);

        foreach (var invalid in new[]
        {
            $"/schedule?to={To}", $"/schedule?from={From}", $"/schedule?from=nope&to={To}",
            $"/schedule?from={From}&to=nope", Schedule(f.Room.Id, From, From), Schedule(f.Room.Id, To, From),
            $"/schedule?from={From}&to={To}&roomId=abc", path + "&limit=0", path + "&limit=101",
            path + "&limit=abc", path + "&continuationToken=invalid"
        })
        {
            Problem(await f.Send(HttpMethod.Get, invalid, f.A), 400);
            Assert.AreEqual(before, await f.State());
        }
    }

    [TestMethod]
    public async Task SharedUserRateLimit()
    {
        await using var f = await Fixture.Create();
        var c = await f.AddClass(start: Now.AddMinutes(30));
        var before = await f.State();
        for (var i = 0; i < 30; i++)
        {
            (await f.Send(HttpMethod.Get, Schedule(f.Room.Id), f.Admin)).Expect(200);
            (await f.Send(HttpMethod.Get, Analytics(f.Room.Id), f.Admin)).Expect(200);
        }
        Problem(await f.CreateBooking(f.Admin, c, 1, "rate-limited"), 429);
        (await f.Send(HttpMethod.Get, Schedule(f.Room.Id), f.OtherAdmin)).Expect(200);
        Assert.AreEqual(before, await f.State());
    }

    [TestMethod]
    public async Task WaitlistCancelOwnershipAndRepeat()
    {
        await using var f = await Fixture.Create();
        var c = await f.FullClass();
        var id = JoinReceipt(await f.Join(f.A, c, 1, "to-leave"), c, 1, 1, Now);
        var before = await f.State();
        var queued = (await f.Rows(c)).Single(e => e.Id == id);
        Problem(await f.Send(HttpMethod.Post, $"{Queue}/abc/cancel", f.A), 400);
        Problem(await f.Send(HttpMethod.Post, $"{Queue}/{MissingId}/cancel", f.A), 404);
        var path = $"{Queue}/{id}/cancel";
        Problem(await f.Send(HttpMethod.Post, path, f.B), 404);
        Assert.AreEqual(before, await f.State());

        var first = await f.Send(HttpMethod.Post, path, f.A);
        var body = first.Json(200);
        Fields(body, "id", "status");
        Assert.AreEqual(id, Long(body, "id"));
        Assert.AreEqual("cancelled", body.GetProperty("status").GetString());
        var rows = await f.Rows(c);
        Assert.IsFalse(rows.Any(e => e.Id == id && e.Status == queued.Status));
        Assert.AreEqual(c.Capacity, rows.Where(e => e.Status == "active").Sum(e => e.Seats));
        Assert.AreEqual(6, await f.Visits(f.A));
        Assert.AreEqual(6, await f.Visits(f.B));
        Assert.AreEqual(6, await f.Visits(f.C));
        var after = await f.State();
        var repeat = await f.Send(HttpMethod.Post, path, f.A);
        repeat.Expect(200);
        Assert.AreEqual(first.Text, repeat.Text);
        Assert.AreEqual(after, await f.State());
        JoinReceipt(await f.Join(f.B, c, 1, "new-head"), c, 1, 1, Now);
    }

    [TestMethod]
    public async Task WaitlistJoinReturnsQueuePosition()
    {
        await using var f = await Fixture.Create();
        var c = await f.FullClass();
        var activeId = (await f.Rows(c)).Single().Id;
        var a = JoinReceipt(await f.Join(f.A, c, 2, "queue-a"), c, 2, 1, Now);
        f.Clock.Now = Now.AddSeconds(1);
        var b = JoinReceipt(await f.Join(f.B, c, 1, "queue-b"), c, 1, 2, f.Clock.Now);
        Assert.AreNotEqual(a, b);
        var rows = await f.Rows(c);
        Assert.AreEqual(f.A.Id, rows.Single(e => e.Id == a).UserId);
        Assert.AreEqual(f.B.Id, rows.Single(e => e.Id == b).UserId);
        var active = rows.Single(e => e.Status == "active");
        Assert.AreEqual(activeId, active.Id);
        Assert.AreEqual(c.Capacity, active.Seats);
        Assert.AreEqual(6, await f.Visits(f.A));
        Assert.AreEqual(6, await f.Visits(f.B));
    }

    [TestMethod]
    public async Task WaitlistJoinValidation()
    {
        await using var f = await Fixture.Create();
        await CheckWriteValidation(f, Queue, await f.FullClass());
    }

    private static async Task CheckWriteValidation(Fixture f, string path, Class c)
    {
        var before = await f.State();
        foreach (var key in new string?[] { null, "", "  " })
        {
            Problem(await f.Send(HttpMethod.Post, path, f.A, Seats(c.Id, 1), key), 400);
            Assert.AreEqual(before, await f.State());
        }
        foreach (var body in new string?[]
        {
            null, "{", "{\"seats\":1}", $"{{\"classId\":{c.Id}}}", Seats(c.Id, 0),
            $"{{\"classId\":{c.Id},\"seats\":1.5}}", "{\"classId\":\"abc\",\"seats\":1}"
        })
        {
            Problem(await f.Send(HttpMethod.Post, path, f.A, body, "invalid"), 400);
            Assert.AreEqual(before, await f.State());
        }
        Problem(await f.Send(HttpMethod.Post, path, f.A, Seats(MissingId, 1), "not-found"), 404);
        Assert.AreEqual(before, await f.State());
    }

    private static async Task<RouteCase[]> PrepareRoutes(Fixture f)
    {
        var available = await f.AddClass();
        var resize = await f.Book(f.A, await f.AddClass(), 2);
        var cancel = await f.Book(f.A, await f.AddClass(), 1);
        var join = await f.FullClass();
        var leave = await f.FullClass();
        var queued = JoinReceipt(await f.Join(f.A, leave, 1, "prepare"), leave, 1, 1, Now);
        return
        [
            new(HttpMethod.Get, $"{Bookings}/{resize.Id}", "enrollments/{id}", "EnrollmentsController", 200),
            new(HttpMethod.Post, Bookings, "enrollments", "EnrollmentsController", 201, Seats(available.Id, 1), "create"),
            new(HttpMethod.Post, $"{Bookings}/{resize.Id}/seats", "enrollments/{id}/seats", "EnrollmentsController", 200, "{\"seats\":3}"),
            new(HttpMethod.Post, $"{Bookings}/{cancel.Id}/cancel", "enrollments/{id}/cancel", "EnrollmentsController", 200),
            new(HttpMethod.Post, Queue, "enrollments/waitlist", "WaitlistController", 201, Seats(join.Id, 1), "join"),
            new(HttpMethod.Post, $"{Queue}/{queued}/cancel", "enrollments/waitlist/{id}/cancel", "WaitlistController", 200),
            new(HttpMethod.Get, Schedule(f.Room.Id), "schedule", "ScheduleController", 200),
            new(HttpMethod.Get, Analytics(f.Room.Id), "analytics/load", "AnalyticsController", 200)
        ];
    }

    private static async Task ExerciseRoutes(Fixture f, IEnumerable<RouteCase> routes)
    {
        foreach (var route in routes)
        {
            var user = route.Controller == "AnalyticsController" ? f.Admin : f.A;
            (await f.Send(route.Method, route.Path, user, route.Body, route.Key)).Expect(route.Status);
        }
    }

    private static string Seats(long classId, int seats) => JsonSerializer.Serialize(new { classId, seats });

    private static string Schedule(long room, string from = From, string to = To) =>
        $"/schedule?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}&roomId={room}";

    private static string Analytics(long room, string to = Day) => $"/analytics/load?from={Day}&to={to}&roomId={room}";

    private static JsonElement Problem(Reply reply, int status, string? reason = null)
    {
        var body = reply.Json(status);
        Assert.AreEqual("application/problem+json", reply.MediaType);
        Assert.AreEqual(status, Int(body, "status"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("title").GetString()));
        if (reason is not null)
            Assert.AreEqual(reason, body.GetProperty("reason").GetString());
        return body;
    }

    private static long CreatedReceipt(Reply reply, Class c, int seats, DateTimeOffset createdAt)
    {
        var body = reply.Json(201);
        Fields(body, "id", "classId", "seats", "status", "createdAt");
        Assert.AreEqual(c.Id, Long(body, "classId"));
        Assert.AreEqual(seats, Int(body, "seats"));
        Assert.AreEqual("active", body.GetProperty("status").GetString());
        Assert.AreEqual(createdAt, Utc(body, "createdAt"));
        return Long(body, "id");
    }

    private static long JoinReceipt(Reply reply, Class c, int seats, int position, DateTimeOffset createdAt)
    {
        var body = reply.Json(201);
        Fields(body, "id", "classId", "seats", "position", "createdAt");
        Assert.AreEqual(c.Id, Long(body, "classId"));
        Assert.AreEqual(seats, Int(body, "seats"));
        Assert.AreEqual(position, Int(body, "position"));
        Assert.AreEqual(createdAt, Utc(body, "createdAt"));
        return Long(body, "id");
    }

    private static void CheckCancelled(JsonElement body, long id, int refunded)
    {
        Fields(body, "id", "status", "refundedVisits");
        Assert.AreEqual(id, Long(body, "id"));
        Assert.AreEqual("cancelled", body.GetProperty("status").GetString());
        Assert.AreEqual(refunded, Int(body, "refundedVisits"));
    }

    private static void CheckCard(JsonElement body, long id, Class c, Room room, int seats, int visits, string status = "active")
    {
        Fields(body, "id", "status", "seats", "createdAt", "class", "pass");
        Assert.AreEqual(id, Long(body, "id"));
        Assert.AreEqual(status, body.GetProperty("status").GetString());
        Assert.AreEqual(seats, Int(body, "seats"));
        Utc(body, "createdAt");
        var session = body.GetProperty("class");
        Fields(session, "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        Assert.AreEqual(c.Id, Long(session, "id"));
        Assert.AreEqual(c.Title, session.GetProperty("title").GetString());
        Assert.AreEqual(new DateTimeOffset(c.StartsAt), Utc(session, "startsAt"));
        Assert.AreEqual(c.DurationMinutes, Int(session, "durationMinutes"));
        Assert.AreEqual(c.IsCancelled, session.GetProperty("isCancelled").GetBoolean());
        CheckRoom(session.GetProperty("room"), room);
        var pass = body.GetProperty("pass");
        Fields(pass, "remainingVisits", "validUntil");
        Assert.AreEqual(visits, Int(pass, "remainingVisits"));
        Assert.AreEqual("2026-10-22", pass.GetProperty("validUntil").GetString());
    }

    private static void CheckAnalyticsRow(JsonElement item, string day, Room room, int classes, int capacity, int seats)
    {
        Fields(item, "date", "room", "classesCount", "totalCapacity", "bookedSeats");
        Assert.AreEqual(day, item.GetProperty("date").GetString());
        CheckRoom(item.GetProperty("room"), room);
        Assert.AreEqual(classes, Int(item, "classesCount"));
        Assert.AreEqual(capacity, Int(item, "totalCapacity"));
        Assert.AreEqual(seats, Int(item, "bookedSeats"));
    }

    private static void CheckRoom(JsonElement value, Room room)
    {
        Fields(value, "id", "name");
        Assert.AreEqual(room.Id, Long(value, "id"));
        Assert.AreEqual(room.Name, value.GetProperty("name").GetString());
    }

    private static JsonElement[] Items(JsonElement body)
    {
        Fields(body, "items");
        return body.GetProperty("items").EnumerateArray().ToArray();
    }

    private static JsonElement[] Page(JsonElement body)
    {
        Fields(body, "items", "continuationToken");
        var items = body.GetProperty("items").EnumerateArray().ToArray();
        foreach (var item in items)
            Fields(item, "classId", "title", "startsAt", "durationMinutes", "room", "capacity", "freeSeats", "mySeats");
        return items;
    }

    private static void Fields(JsonElement item, params string[] names) =>
        CollectionAssert.AreEquivalent(names, item.EnumerateObject().Select(p => p.Name).ToArray());

    private static int Int(JsonElement item, string key) => item.GetProperty(key).GetInt32();
    private static long Long(JsonElement item, string key) => item.GetProperty(key).GetInt64();

    private static DateTimeOffset Utc(JsonElement item, string key)
    {
        var moment = item.GetProperty(key);
        var value = moment.GetDateTimeOffset();
        var text = moment.GetString()!;
        Assert.IsTrue(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal), text);
        return value;
    }

    private sealed record RouteCase(HttpMethod Method, string Path, string Pattern, string Controller, int Status,
        string? Body = null, string? Key = null);

    private sealed record Reply(int Status, string Text, string? MediaType)
    {
        public void Expect(int status) => Assert.AreEqual(status, Status, Text);

        public JsonElement Json(int status)
        {
            Expect(status);
            using var document = JsonDocument.Parse(Text);
            return document.RootElement.Clone();
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = EnrollmentHttpContractTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Factory(FixedClock clock) : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Factory _factory;
        private readonly HttpClient _client;
        private readonly List<long> _rooms = [];
        private readonly List<long> _users = [];
        private readonly Dictionary<long, string> _tokens = [];
        private readonly System.Collections.Concurrent.ConcurrentDictionary<RedisKey, byte> _keys = new();

        private Fixture()
        {
            _factory = new Factory(Clock);
            _client = _factory.CreateClient();
        }

        public FixedClock Clock { get; } = new();
        public IServiceProvider Services => _factory.Services;
        public IDatabase Redis => Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        public Room Room { get; private set; } = null!;
        public User A { get; private set; } = null!;
        public User B { get; private set; } = null!;
        public User C { get; private set; } = null!;
        public User Admin { get; private set; } = null!;
        public User OtherAdmin { get; private set; } = null!;

        public static async Task<Fixture> Create(int visits = 6)
        {
            var f = new Fixture();
            try
            {
                f.Room = await f.AddRoom();
                f.A = await f.AddUser("user", visits);
                f.B = await f.AddUser("user", visits);
                f.C = await f.AddUser("user", visits);
                f.Admin = await f.AddUser("admin", visits);
                f.OtherAdmin = await f.AddUser("admin", visits);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        private static ClubDbContext Db() => new(new DbContextOptionsBuilder<ClubDbContext>()
            .UseNpgsql(TestDatabase.PostgresConnectionString).Options);

        public async Task<Room> AddRoom()
        {
            await using var db = Db();
            var room = new Room { Name = $"Contract {Guid.NewGuid():N}" };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            _rooms.Add(room.Id);
            return room;
        }

        private async Task<User> AddUser(string role, int visits)
        {
            await using var db = Db();
            var user = new User
            {
                Email = $"{Guid.NewGuid():N}@example.test", Role = role, PasswordHash = "unused",
                CreatedAt = Now.AddDays(-1).UtcDateTime
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            _users.Add(user.Id);
            db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = visits, ValidUntil = PassExpiry });
            await db.SaveChangesAsync();
            _tokens.Add(user.Id, Services.GetRequiredService<AccessTokenService>().Create(user).AccessToken);
            return user;
        }

        public async Task<Class> AddClass(int capacity = 6, DateTimeOffset? start = null, Room? room = null,
            bool cancelled = false)
        {
            await using var db = Db();
            var c = new Class
            {
                RoomId = (room ?? Room).Id, StartsAt = (start ?? Now.AddHours(3)).UtcDateTime,
                Capacity = capacity, Title = "Contract class", DurationMinutes = 45, IsCancelled = cancelled
            };
            db.Classes.Add(c);
            await db.SaveChangesAsync();
            return c;
        }

        public async Task SetCapacity(Class c, int capacity)
        {
            await using var db = Db();
            await db.Classes.Where(x => x.Id == c.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Capacity, capacity));
        }

        public async Task<Class> FullClass()
        {
            var c = await AddClass(2);
            await Book(C, c, 2);
            return c;
        }

        public async Task<Enrollment> Book(User owner, Class c, int seats, bool cancelled = false)
        {
            await using var db = Db();
            var e = new Enrollment
            {
                UserId = owner.Id, ClassId = c.Id, Seats = seats, Status = cancelled ? "cancelled" : "active",
                CreatedAt = Now.AddMinutes(-5).UtcDateTime,
                CancelledAt = cancelled ? Now.AddMinutes(-1).UtcDateTime : null
            };
            db.Enrollments.Add(e);
            await db.SaveChangesAsync();
            return e;
        }

        public async Task<Enrollment[]> Rows(Class c)
        {
            await using var db = Db();
            return await db.Enrollments.AsNoTracking().Where(e => e.ClassId == c.Id).ToArrayAsync();
        }

        public async Task<int> Visits(User user)
        {
            await using var db = Db();
            return await db.Passes.Where(p => p.UserId == user.Id).Select(p => p.RemainingVisits).SingleAsync();
        }

        public async Task<string> State()
        {
            await using var db = Db();
            var classes = db.Classes.Where(c => _rooms.Contains(c.RoomId));
            var sessions = await classes.OrderBy(c => c.Id)
                .Select(c => new { c.Id, c.RoomId, c.Title, c.StartsAt, c.DurationMinutes, c.Capacity, c.IsCancelled }).ToArrayAsync();
            var entries = await db.Enrollments.Where(e => classes.Any(c => c.Id == e.ClassId)).OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.UserId, e.ClassId, e.Status, e.Seats, e.CreatedAt, e.CancelledAt }).ToArrayAsync();
            var passes = await db.Passes.Where(p => _users.Contains(p.UserId)).OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.UserId, p.RemainingVisits, p.ValidUntil }).ToArrayAsync();
            return JsonSerializer.Serialize(new { sessions, entries, passes });
        }

        public Task<Reply> CreateBooking(User user, Class c, int seats, string key) =>
            Send(HttpMethod.Post, Bookings, user, Seats(c.Id, seats), key);

        public Task<Reply> Join(User user, Class c, int seats, string key) =>
            Send(HttpMethod.Post, Queue, user, Seats(c.Id, seats), key);

        public async Task<Reply> Send(HttpMethod method, string path, User? user = null, string? body = null,
            string? key = null, bool invalidToken = false)
        {
            using var req = new HttpRequestMessage(method, path);
            if (user is not null || invalidToken)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", invalidToken ? "invalid" : _tokens[user!.Id]);
            if (body is not null)
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (key is not null)
            {
                Assert.IsTrue(req.Headers.TryAddWithoutValidation("Idempotency-Key", key));
                if (user is not null && (path == Bookings || path == Queue))
                    _keys.TryAdd($"idempotency:POST:{path}:{user.Id}:{key}", 0);
            }
            using var response = await _client.SendAsync(req);
            return new Reply((int)response.StatusCode, await response.Content.ReadAsStringAsync(),
                response.Content.Headers.ContentType?.MediaType);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var db = Db();
                var classes = db.Classes.Where(c => _rooms.Contains(c.RoomId));
                await db.Enrollments.Where(e => classes.Any(c => c.Id == e.ClassId)).ExecuteDeleteAsync();
                await classes.ExecuteDeleteAsync();
                await db.Passes.Where(p => _users.Contains(p.UserId)).ExecuteDeleteAsync();
                await db.Users.Where(u => _users.Contains(u.Id)).ExecuteDeleteAsync();
                await db.Rooms.Where(r => _rooms.Contains(r.Id)).ExecuteDeleteAsync();
                var keys = _keys.Keys.ToArray();
                if (keys.Length > 0)
                    await Redis.KeyDeleteAsync(keys);
            }
            finally
            {
                _client.Dispose();
                await _factory.DisposeAsync();
            }
        }
    }
}
