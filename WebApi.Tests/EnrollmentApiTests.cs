using System.Data.Common;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using WebApi.Auth;

namespace WebApi.Tests;

[TestClass]
public sealed class EnrollmentApiTests
{
    private const string Nine = "2026-09-22T09:00:00Z";
    private const string Ten = "2026-09-22T10:00:00Z";
    private const string Eleven = "2026-09-22T11:00:00Z";
    private const string Noon = "2026-09-22T12:00:00Z";
    private const string Yesterday = "2026-09-21T09:00:00Z";
    private static readonly DateOnly Today = new(2026, 9, 22);

    [TestMethod]
    [DataRow(Noon)]
    [DataRow("2026-09-22T12:00:01Z")]
    public async Task CancelAfterClubCancellation(string now)
    {
        await using var f = await Fixture.OpenAsync(a: 0, b: 2, now: now);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(1, 2, "waitlist");
        await f.ClubCancelAsync();
        Card(await f.GetAsync(0, id), id, "active", 2, 0, clubCancelled: true);
        Cancellation(await f.CancelAsync(0, id), id, 2);
        Card(await f.GetAsync(0, id), id, "cancelled", 2, 2, clubCancelled: true);
        var state = await f.StateAsync();
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(2, state.Visits[1]);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.UserId == f.Users[1]).Status);
    }

    [TestMethod]
    [DataRow(Ten, 2)]
    [DataRow("2026-09-22T10:00:01Z", 0)]
    [DataRow(Noon, -1)]
    [DataRow("2026-09-22T12:00:01Z", -1)]
    public async Task CancelAtRefundAndStartBoundaries(string now, int refund)
    {
        await using var f = await Fixture.OpenAsync(a: 1, now: now);
        var id = await f.SeedAsync(0, 2);
        var result = await f.CancelAsync(0, id);
        if (refund < 0)
            Problem(result, HttpStatusCode.Conflict, "class-started");
        else
            Cancellation(result, id, refund);
        var state = await f.StateAsync();
        Assert.AreEqual(refund < 0 ? 2 : 0, state.Occupied());
        Assert.AreEqual(2, state.Rows.Single().Seats);
        Assert.AreEqual(refund < 0 ? "active" : "cancelled", state.Rows.Single().Status);
        Assert.AreEqual(1 + Math.Max(0, refund), state.Visits[0]);
    }

    [TestMethod]
    public async Task CancelPromotionRefreshesBothClients()
    {
        await using var f = await Fixture.OpenAsync(a: 0, b: 4, now: Ten);
        var id = await f.SeedAsync(0, 2);
        var oldA = await f.SeedAsync(0, 1, "cancelled", lesson: 1);
        var oldB = await f.SeedAsync(1, 1, lesson: 1);
        await f.SeedAsync(1, 2, "waitlist");
        Card(await f.GetAsync(0, id), id, "active", 2, 0);
        Card(await f.GetAsync(0, oldA), oldA, "cancelled", 1, 0);
        Card(await f.GetAsync(1, oldB), oldB, "active", 1, 4);
        Cancellation(await f.CancelAsync(0, id), id, 2);
        Card(await f.GetAsync(0, id), id, "cancelled", 2, 2);
        Card(await f.GetAsync(0, oldA), oldA, "cancelled", 1, 2);
        Card(await f.GetAsync(1, oldB), oldB, "active", 1, 2);
        var state = await f.StateAsync();
        var promoted = state.Active().Single();
        Assert.AreEqual(f.Users[1], promoted.UserId);
        Assert.AreEqual(2, promoted.Seats);
        Card(await f.GetAsync(1, promoted.Id), promoted.Id, "active", 2, 2);
    }

    [TestMethod]
    public async Task CancelPromotionRollsBackTogether()
    {
        await using var f = await Fixture.OpenAsync(a: 0, b: 2, now: Ten);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(1, 2, "waitlist");
        f.BeforeCommit.Arm();
        var result = await f.CancelAsync(0, id);
        Assert.IsTrue((int)result.Status >= 400, result.Text);
        Assert.IsTrue(f.BeforeCommit.Triggered);
        Card(await f.GetAsync(0, id), id, "active", 2, 0);
        var state = await f.StateAsync();
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(id, state.Active().Single().Id);
        Assert.IsNull(state.Rows.Single(x => x.Id == id).CancelledAt);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.UserId == f.Users[1]).Status);
        Assert.AreEqual(0, state.Visits[0]);
        Assert.AreEqual(2, state.Visits[1]);
    }

    [TestMethod]
    public async Task ConcurrentCancelRefundsAndPromotesOnce()
    {
        await using var f = await Fixture.OpenAsync(a: 0, b: 1, c: 2, now: Ten);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(1, 1, "waitlist", created: "2026-09-22T09:01:00Z");
        await f.SeedAsync(2, 2, "waitlist", created: "2026-09-22T09:02:00Z");
        var results = await Task.WhenAll(f.CancelAsync(0, id), f.CancelAsync(0, id));
        foreach (var result in results)
            Cancellation(result, id, 2);
        Assert.AreEqual(results[0].Text, results[1].Text);
        var state = await f.StateAsync();
        var promoted = state.Active().Single();
        Assert.AreEqual(f.Users[1], promoted.UserId);
        Assert.AreEqual(1, promoted.Seats);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.UserId == f.Users[2]).Status);
        CollectionAssert.AreEqual(new[] { 2, 0, 2 }, state.Visits);
        await CheckScheduleAsync(f, 1, 1, 1);
    }

    [TestMethod]
    public async Task ConcurrentCreateAndResizeSharePass()
    {
        await using var f = await Fixture.OpenAsync(a: 1);
        var id = await f.SeedAsync(0, 1);
        var results = await Task.WhenAll(f.CreateAsync(0, 1, lesson: 1), f.ResizeAsync(0, id, 2));
        var state = await f.StateAsync();
        if (results[0].Status == HttpStatusCode.Created)
        {
            Problem(results[1], HttpStatusCode.Conflict, "pass-exhausted");
            Assert.AreEqual(1, state.Occupied(1));
            Assert.AreEqual(1, state.Active().Single().Seats);
        }
        else
        {
            Problem(results[0], HttpStatusCode.Conflict, "pass-exhausted");
            Card(results[1], id, "active", 2, 0);
            Assert.AreEqual(0, state.Occupied(1));
            Assert.AreEqual(2, state.Active().Single().Seats);
        }
        Assert.AreEqual(2, state.Occupied() + state.Occupied(1));
        Assert.AreEqual(0, state.Visits[0]);
    }

    [TestMethod]
    public async Task ConcurrentCreateSameKey()
    {
        await using var f = await Fixture.OpenAsync(capacity: 4, a: 4);
        var one = f.KeyPrefix + "same";
        var results = await Task.WhenAll(f.CreateAsync(0, 2, one), f.CreateAsync(0, 2, one));
        var id = Created(results[0], f.Classes[0], 2, Nine);
        Assert.AreEqual(id, Created(results[1], f.Classes[0], 2, Nine));
        Assert.AreEqual(results[0].Text, results[1].Text);
        var state = await f.StateAsync();
        Assert.AreEqual(id, state.Active().Single().Id);
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(2, state.Visits[0]);
        await CheckScheduleAsync(f, 0, 2, 2);
    }

    [TestMethod]
    public async Task ConcurrentCreateSharesCapacity()
    {
        await using var f = await Fixture.OpenAsync(a: 2, b: 2);
        var results = await Task.WhenAll(f.CreateAsync(0, 2), f.CreateAsync(1, 2));
        var winner = results[0].Status == HttpStatusCode.Created ? 0 : 1;
        var id = Created(results[winner], f.Classes[0], 2, Nine);
        Problem(results[1 - winner], HttpStatusCode.Conflict, "capacity-exceeded");
        var state = await f.StateAsync();
        var booking = state.Rows.Single();
        Assert.AreEqual(id, booking.Id);
        Assert.AreEqual(f.Users[winner], booking.UserId);
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(0, state.Visits[winner]);
        Assert.AreEqual(2, state.Visits[1 - winner]);
    }

    [TestMethod]
    [DataRow("capacity-exceeded")]
    [DataRow("pass-exhausted")]
    [DataRow("pass-expired")]
    [DataRow("class-started")]
    [DataRow("class-cancelled")]
    public async Task CreateBusinessConflicts(string reason)
    {
        var visits = reason == "pass-exhausted" ? 1 : 2;
        await using var f = await Fixture.OpenAsync(capacity: reason == "capacity-exceeded" ? 1 : 2,
            a: visits, now: Ten, starts: reason == "class-started" ? Ten : Noon);
        if (reason == "pass-expired") await f.ExpireAsync(0);
        if (reason == "class-cancelled") await f.ClubCancelAsync();
        Problem(await f.CreateAsync(0, 2), HttpStatusCode.Conflict, reason);
        var state = await f.StateAsync();
        Assert.AreEqual(0, state.Rows.Length);
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(visits, state.Visits[0]);
    }

    [TestMethod]
    public async Task CreateSeparateBookingsAtCapacity()
    {
        await using var f = await Fixture.OpenAsync(capacity: 3, a: 3, starts: "2026-09-23T12:00:00Z");
        var first = Created(await f.CreateAsync(0, 2), f.Classes[0], 2, Nine);
        var second = Created(await f.CreateAsync(0, 1), f.Classes[0], 1, Nine);
        Assert.AreNotEqual(first, second);
        var state = await f.StateAsync();
        CollectionAssert.AreEquivalent(new[] { first, second }, state.Active().Select(x => x.Id).ToArray());
        Assert.IsTrue(state.Active().All(x => x.UserId == f.Users[0]));
        Assert.AreEqual(3, state.Occupied());
        Assert.AreEqual(0, state.Visits[0]);
    }

    [TestMethod]
    public async Task CreateUpdatesAllPassProjections()
    {
        await using var f = await Fixture.OpenAsync(a: 5);
        var oldCancelled = await f.SeedAsync(0, 1, "cancelled", 1);
        var oldActive = await f.SeedAsync(0, 2, lesson: 2);
        Card(await f.GetAsync(0, oldCancelled), oldCancelled, "cancelled", 1, 5);
        Card(await f.GetAsync(0, oldActive), oldActive, "active", 2, 5);
        var id = Created(await f.CreateAsync(0, 2), f.Classes[0], 2, Nine);
        Card(await f.GetAsync(0, id), id, "active", 2, 3);
        Card(await f.GetAsync(0, oldCancelled), oldCancelled, "cancelled", 1, 3);
        Card(await f.GetAsync(0, oldActive), oldActive, "active", 2, 3);
    }

    [TestMethod]
    public async Task DecreaseDoesNotRunWaitlist()
    {
        await using var f = await Fixture.OpenAsync(capacity: 3, a: 0, b: 2, c: 2, now: Ten);
        var id = await f.SeedAsync(0, 3);
        var waiting = await f.SeedAsync(1, 2, "waitlist");
        Card(await f.ResizeAsync(0, id, 1), id, "active", 1, 2);
        await CheckScheduleAsync(f, 0, 2, 1);
        await CheckScheduleAsync(f, 1, 2, 0);
        var state = await f.StateAsync();
        Assert.AreEqual(id, state.Active().Single().Id);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.Id == waiting).Status);
        Assert.AreEqual(2, state.Visits[1]);
        var ordinary = Created(await f.CreateAsync(2, 2), f.Classes[0], 2, Ten);
        state = await f.StateAsync();
        Assert.AreEqual(3, state.Occupied());
        Assert.AreEqual(f.Users[2], state.Active().Single(x => x.Id == ordinary).UserId);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.Id == waiting).Status);
        Assert.AreEqual(2, state.Visits[1]);
    }

    [TestMethod]
    public async Task LateCancelPromotionKeepsTotalOccupancy()
    {
        await using var f = await Fixture.OpenAsync(a: 1, b: 3, now: Eleven);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(1, 2, "waitlist");
        await CheckScheduleAsync(f, 0, 0, 2);
        await CheckScheduleAsync(f, 1, 0, 0);
        await CheckLoadAsync(f, 2);
        Cancellation(await f.CancelAsync(0, id), id, 0);
        await CheckScheduleAsync(f, 0, 0, 0);
        await CheckScheduleAsync(f, 1, 0, 2);
        await CheckLoadAsync(f, 2);
        var state = await f.StateAsync();
        Assert.AreEqual(1, state.Visits[0]);
        Assert.AreEqual(1, state.Visits[1]);
    }

    [TestMethod]
    public async Task PromotionCanSpendSameCancellationRefund()
    {
        await using var f = await Fixture.OpenAsync(a: 0, now: Ten);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(0, 2, "waitlist");
        Cancellation(await f.CancelAsync(0, id), id, 2);
        Card(await f.GetAsync(0, id), id, "cancelled", 2, 0);
        var state = await f.StateAsync();
        var active = state.Active().Single();
        Assert.AreNotEqual(id, active.Id);
        Assert.AreEqual(f.Users[0], active.UserId);
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(0, state.Visits[0]);
        Assert.IsFalse(state.Rows.Any(x => x.Status == "waitlist"));
    }

    [TestMethod]
    public async Task PromotionChecksPassAtCancellation()
    {
        await using var f = await Fixture.OpenAsync(a: 0, b: 2, now: Ten);
        var id = await f.SeedAsync(0, 2);
        await f.SeedAsync(1, 2, "waitlist", created: Yesterday);
        await f.ExpireAsync(1);
        Cancellation(await f.CancelAsync(0, id), id, 2);
        var state = await f.StateAsync();
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(2, state.Visits[1]);
        Assert.AreEqual("waitlist", state.Rows.Single(x => x.UserId == f.Users[1]).Status);
        await CheckScheduleAsync(f, 0, 2, 0);
    }

    [TestMethod]
    public async Task ReadClosedCardAndEnforceOwnership()
    {
        await using var f = await Fixture.OpenAsync(a: 3);
        var id = await f.SeedAsync(0, 2);
        var card = Card(await f.GetAsync(0, id), id, "active", 2, 3);
        Moment(card, "createdAt", Yesterday);
        var scheduled = card.GetProperty("class");
        Assert.AreEqual(f.Classes[0], Long(scheduled, "id"));
        Assert.AreEqual("Йога", Text(scheduled, "title"));
        Assert.AreEqual(45, Int(scheduled, "durationMinutes"));
        Moment(scheduled, "startsAt", Noon);
        Assert.AreEqual(f.RoomId, Long(scheduled.GetProperty("room"), "id"));
        Assert.AreEqual("Север", Text(scheduled.GetProperty("room"), "name"));
        Assert.AreEqual("2026-09-22", Text(card.GetProperty("pass"), "validUntil"));
        Problem(await f.GetAsync(1, id), HttpStatusCode.NotFound);
        Problem(await f.ResizeAsync(1, id, 1), HttpStatusCode.NotFound);
        Problem(await f.CancelAsync(1, id), HttpStatusCode.NotFound);
        foreach (var caller in new[] { -1, -2 })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await f.GetAsync(caller, id)).Status);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await f.CreateAsync(caller, 1)).Status);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await f.ResizeAsync(caller, id, 1)).Status);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await f.CancelAsync(caller, id)).Status);
        }
        var state = await f.StateAsync();
        Assert.AreEqual(id, state.Active().Single().Id);
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(3, state.Visits[0]);
    }

    [TestMethod]
    [DataRow(Ten, 2, false)]
    [DataRow(Eleven, 0, true)]
    public async Task RepeatCancelKeepsOriginalRefund(string firstTime, int refund, bool clubCancelsLater)
    {
        await using var f = await Fixture.OpenAsync(a: 1, now: firstTime);
        var id = await f.SeedAsync(0, 2);
        var first = await f.CancelAsync(0, id);
        Cancellation(first, id, refund);
        var before = await f.StateAsync();
        if (clubCancelsLater) await f.ClubCancelAsync();
        f.Clock.Now = At("2026-09-22T12:01:00Z");
        var second = await f.CancelAsync(0, id);
        Cancellation(second, id, refund);
        Assert.AreEqual(first.Text, second.Text);
        var state = await f.StateAsync();
        Assert.AreEqual(1 + refund, state.Visits[0]);
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual("cancelled", state.Rows.Single().Status);
        Assert.AreEqual(before.Rows.Single().CancelledAt, state.Rows.Single().CancelledAt);
    }

    [TestMethod]
    public async Task ReplayAtClassStart()
    {
        await using var f = await Fixture.OpenAsync(capacity: 6, a: 6);
        var key = f.KeyPrefix + "old";
        var first = await f.CreateAsync(0, 2, key);
        var id = Created(first, f.Classes[0], 2, Nine);
        f.Clock.Now = At(Noon);
        var replay = await f.CreateAsync(0, 2, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.Status);
        Assert.AreEqual(first.Text, replay.Text);
        Problem(await f.CreateAsync(0, 2), HttpStatusCode.Conflict, "class-started");
        var state = await f.StateAsync();
        Assert.AreEqual(id, state.Rows.Single().Id);
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(4, state.Visits[0]);
    }

    [TestMethod]
    public async Task ReplayOriginalAfterCancellation()
    {
        await using var f = await Fixture.OpenAsync(a: 2);
        var key = f.KeyPrefix + "old";
        var first = await f.CreateAsync(0, 2, key);
        var id = Created(first, f.Classes[0], 2, Nine);
        f.Clock.Now = At(Ten);
        Cancellation(await f.CancelAsync(0, id), id, 2);
        var replay = await f.CreateAsync(0, 2, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.Status);
        Assert.AreEqual(first.Text, replay.Text);
        Card(await f.GetAsync(0, id), id, "cancelled", 2, 2);
        var state = await f.StateAsync();
        Assert.AreEqual(id, state.Rows.Single().Id);
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(2, state.Visits[0]);
    }

    [TestMethod]
    public async Task ReplayOriginalAfterResize()
    {
        await using var f = await Fixture.OpenAsync(capacity: 4, a: 7);
        var key = f.KeyPrefix + "create";
        var first = await f.CreateAsync(0, 2, key);
        var id = Created(first, f.Classes[0], 2, Nine);
        f.Clock.Now = At("2026-09-22T09:01:00Z");
        Card(await f.ResizeAsync(0, id, 3), id, "active", 3, 4);
        f.Clock.Now = At("2026-09-22T09:02:00Z");
        var replay = await f.CreateAsync(0, 2, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.Status);
        Assert.AreEqual(first.Text, replay.Text);
        Card(await f.GetAsync(0, id), id, "active", 3, 4);
        Assert.AreEqual(id, (await f.StateAsync()).Rows.Single().Id);
    }

    [TestMethod]
    [DataRow("capacity-exceeded")]
    [DataRow("pass-exhausted")]
    [DataRow("pass-expired")]
    [DataRow("class-started")]
    [DataRow("class-cancelled")]
    [DataRow("enrollment-cancelled")]
    public async Task ResizeBusinessConflicts(string reason)
    {
        var visits = reason == "pass-exhausted" ? 0 : 1;
        await using var f = await Fixture.OpenAsync(capacity: reason == "capacity-exceeded" ? 2 : 3,
            a: visits, now: Ten, starts: reason == "class-started" ? Ten : Noon);
        var status = reason == "enrollment-cancelled" ? "cancelled" : "active";
        var id = await f.SeedAsync(0, 2, status);
        if (reason == "pass-expired") await f.ExpireAsync(0);
        if (reason == "class-cancelled") await f.ClubCancelAsync();
        int[] sizes = reason is "class-started" or "class-cancelled" or "enrollment-cancelled" ? [1, 2, 3] : [3];
        foreach (var size in sizes)
        {
            Problem(await f.ResizeAsync(0, id, size), HttpStatusCode.Conflict, reason);
            var state = await f.StateAsync();
            Assert.AreEqual(2, state.Rows.Single().Seats);
            Assert.AreEqual(status, state.Rows.Single().Status);
            Assert.AreEqual(status == "active" ? 2 : 0, state.Occupied());
            Assert.AreEqual(visits, state.Visits[0]);
        }
    }

    [TestMethod]
    public async Task ResizeEqualAndDecreaseExpiredPass()
    {
        await using var f = await Fixture.OpenAsync(capacity: 3, a: 0);
        var id = await f.SeedAsync(0, 3);
        await f.ExpireAsync(0);
        var equal = Card(await f.ResizeAsync(0, id, 3), id, "active", 3, 0);
        Moment(equal, "createdAt", Yesterday);
        var initial = await f.StateAsync();
        Assert.AreEqual(3, initial.Occupied());
        Assert.AreEqual(0, initial.Visits[0]);
        var smaller = Card(await f.ResizeAsync(0, id, 1), id, "active", 1, 2);
        Moment(smaller, "createdAt", Yesterday);
        var state = await f.StateAsync();
        Assert.AreEqual(1, state.Occupied());
        Assert.AreEqual(id, state.Active().Single().Id);
        Assert.AreEqual(2, state.Visits[0]);
    }

    [TestMethod]
    public async Task ScopeIdempotencyToCaller()
    {
        await using var f = await Fixture.OpenAsync(capacity: 10, a: 10, b: 10);
        var key = new string('k', 10000);
        var body = JsonSerializer.Serialize(new { classId = f.Classes[0], seats = 1, extra = true });
        var first = await f.SendAsync(0, HttpMethod.Post, "/enrollments", body, key);
        var a = Created(first, f.Classes[0], 1, Nine);
        var replay = await f.SendAsync(0, HttpMethod.Post, "/enrollments", body, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.Status);
        Assert.AreEqual(first.Text, replay.Text);
        replay = await f.CreateAsync(0, 1, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.Status);
        Assert.AreEqual(first.Text, replay.Text);
        await f.CreateAsync(0, 2, key);
        var b = Created(await f.SendAsync(1, HttpMethod.Post, "/enrollments", body, key), f.Classes[0], 1, Nine);
        Assert.AreNotEqual(a, b);
        var state = await f.StateAsync();
        CollectionAssert.AreEquivalent(new[] { a, b }, state.Active().Select(x => x.Id).ToArray());
        Assert.AreEqual(2, state.Occupied());
        Assert.AreEqual(9, state.Visits[0]);
        Assert.AreEqual(9, state.Visits[1]);
    }

    [TestMethod]
    public async Task SharedLimitCountsReplays()
    {
        await using var f = await Fixture.OpenAsync(capacity: 4, a: 2, now: "2026-09-22T08:59:00Z");
        var key = f.KeyPrefix + "old";
        var id = Created(await f.CreateAsync(0, 2, key), f.Classes[0], 2, "2026-09-22T08:59:00Z");
        Cancellation(await f.CancelAsync(0, id), id, 2);
        var b = await f.SeedAsync(1, 1, lesson: 1);
        f.Clock.Now = At(Nine);
        f.NewHost();
        for (var i = 0; i < 30; i++)
        {
            Card(await f.GetAsync(0, id), id, "cancelled", 2, 2);
            await CheckScheduleAsync(f, 0, 4, 0);
        }
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await f.CreateAsync(0, 2, key)).Status);
        Card(await f.GetAsync(1, b), b, "active", 1, 8);
        var state = await f.StateAsync();
        Assert.AreEqual("cancelled", state.Rows.Single(x => x.Id == id).Status);
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(2, state.Visits[0]);
    }

    [TestMethod]
    public async Task ValidateEnrollmentInputs()
    {
        await using var f = await Fixture.OpenAsync(capacity: 8, a: 8);
        const string route = "/enrollments";
        var valid = f.Body(1);
        foreach (var key in new[] { null, "", "   " })
            Problem(await f.SendAsync(0, HttpMethod.Post, route, valid, key), HttpStatusCode.BadRequest);
        string?[] invalidCreate = [null, "", "null", "{", "{\"seats\":1}", $"{{\"classId\":{f.Classes[0]}}}",
            "{\"classId\":\"x\",\"seats\":1}", f.Body(1).Replace("\"seats\":1", "\"seats\":1.5"), f.Body(0)];
        foreach (var body in invalidCreate)
            Problem(await f.SendAsync(0, HttpMethod.Post, route, body, f.NewKey()), HttpStatusCode.BadRequest);
        Problem(await f.SendAsync(0, HttpMethod.Post, route, $"{{\"classId\":{long.MaxValue},\"seats\":1}}", f.NewKey()),
            HttpStatusCode.NotFound);
        string?[] invalidResize = [null, "", "null", "{", "{}", "{\"seats\":0}", "{\"seats\":\"x\"}"];
        foreach (var body in invalidResize)
            Problem(await f.SendAsync(0, HttpMethod.Post, $"{route}/{long.MaxValue}/seats", body), HttpStatusCode.BadRequest);
        foreach (var part in new[] { "x", long.MaxValue.ToString(CultureInfo.InvariantCulture) })
        {
            var expected = part == "x" ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound;
            Problem(await f.SendAsync(0, HttpMethod.Get, $"{route}/{part}"), expected);
            Problem(await f.SendAsync(0, HttpMethod.Post, $"{route}/{part}/cancel"), expected);
            Problem(await f.SendAsync(0, HttpMethod.Post, $"{route}/{part}/seats", "{\"seats\":1}"), expected);
        }
        var state = await f.StateAsync();
        Assert.AreEqual(0, state.Rows.Length);
        Assert.AreEqual(0, state.Occupied());
        Assert.AreEqual(8, state.Visits[0]);
    }

    private static async Task CheckScheduleAsync(Fixture f, int caller, int freeSeats, int mySeats)
    {
        var result = await f.SendAsync(caller, HttpMethod.Get,
            $"/classes?from=2026-09-22T00:00:00Z&to=2026-09-23T00:00:00Z&roomId={f.RoomId}");
        Assert.AreEqual(HttpStatusCode.OK, result.Status, result.Text);
        var item = result.Json.GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual(f.Classes[0], Long(item, "id"));
        Assert.IsTrue(item.TryGetProperty("freeSeats", out var free), result.Text);
        Assert.IsTrue(item.TryGetProperty("mySeats", out var mine), result.Text);
        Assert.AreEqual(freeSeats, free.GetInt32());
        Assert.AreEqual(mySeats, mine.GetInt32());
    }

    private static async Task CheckLoadAsync(Fixture f, int bookedSeats)
    {
        var result = await f.SendAsync(2, HttpMethod.Get,
            $"/analytics/load?from=2026-09-22&to=2026-09-22&roomId={f.RoomId}", admin: true);
        Assert.AreEqual(HttpStatusCode.OK, result.Status, result.Text);
        var item = result.Json.GetProperty("items").EnumerateArray().Single();
        Assert.IsTrue(item.TryGetProperty("bookedSeats", out var booked), result.Text);
        Assert.AreEqual(bookedSeats, booked.GetInt32());
        Assert.AreEqual(bookedSeats, Int(item, "occupiedSeats"));
    }

    private static void Problem(Reply reply, HttpStatusCode status, string? reason = null)
    {
        Assert.AreEqual(status, reply.Status, reply.Text);
        Assert.AreEqual((int)status, Int(reply.Json, "status"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(Text(reply.Json, "title")));
        if (reason is not null) Assert.AreEqual(reason, Text(reply.Json, "reason"));
    }

    private static void Cancellation(Reply reply, long id, int refund)
    {
        Assert.AreEqual(HttpStatusCode.OK, reply.Status, reply.Text);
        var json = reply.Json;
        Shape(json, "id", "status", "refundedVisits");
        Assert.AreEqual(id, Long(json, "id"));
        Assert.AreEqual("cancelled", Text(json, "status"));
        Assert.AreEqual(refund, Int(json, "refundedVisits"));
    }

    private static long Created(Reply reply, long classId, int seats, string now)
    {
        Assert.AreEqual(HttpStatusCode.Created, reply.Status, reply.Text);
        var json = reply.Json;
        Shape(json, "id", "classId", "seats", "status", "createdAt");
        Assert.AreEqual(classId, Long(json, "classId"));
        Assert.AreEqual(seats, Int(json, "seats"));
        Assert.AreEqual("active", Text(json, "status"));
        Moment(json, "createdAt", now);
        return Long(json, "id");
    }

    private static JsonElement Card(Reply reply, long id, string status, int seats, int visits, bool clubCancelled = false)
    {
        Assert.AreEqual(HttpStatusCode.OK, reply.Status, reply.Text);
        var json = reply.Json;
        Shape(json, "id", "status", "seats", "createdAt", "class", "pass");
        Assert.AreEqual(id, Long(json, "id"));
        Assert.AreEqual(status, Text(json, "status"));
        Assert.AreEqual(seats, Int(json, "seats"));
        var scheduled = json.GetProperty("class");
        Shape(scheduled, "id", "title", "startsAt", "durationMinutes", "isCancelled", "room");
        Shape(scheduled.GetProperty("room"), "id", "name");
        Assert.AreEqual(clubCancelled, scheduled.GetProperty("isCancelled").GetBoolean());
        var pass = json.GetProperty("pass");
        Shape(pass, "remainingVisits", "validUntil");
        Assert.AreEqual(visits, Int(pass, "remainingVisits"));
        return json;
    }

    private static void Shape(JsonElement json, params string[] keys) =>
        CollectionAssert.AreEquivalent(keys, json.EnumerateObject().Select(x => x.Name).ToArray());

    private static void Moment(JsonElement json, string property, string expected)
    {
        var time = json.GetProperty(property).GetDateTimeOffset();
        Assert.AreEqual(TimeSpan.Zero, time.Offset);
        Assert.AreEqual(At(expected), time);
    }

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);
    private static int Int(JsonElement json, string name) => json.GetProperty(name).GetInt32();
    private static long Long(JsonElement json, string name) => json.GetProperty(name).GetInt64();
    private static string? Text(JsonElement json, string name) => json.GetProperty(name).GetString();

    private sealed record Reply(HttpStatusCode Status, string Text)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Text);
    }

    private sealed record Snapshot(Enrollment[] Rows, int[] Visits, long[] Classes)
    {
        public IEnumerable<Enrollment> Active(int lesson = 0) =>
            Rows.Where(x => x.ClassId == Classes[lesson] && x.Status == "active");
        public int Occupied(int lesson = 0) => Active(lesson).Sum(x => x.Seats);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailBeforeCommit : DbTransactionInterceptor
    {
        private int armed;
        public bool Triggered { get; private set; }
        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Triggered = true;
                throw new InvalidOperationException("Test failure before enrollment commit");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class Fixture(string schema, string connectionString, FixedClock clock) : IAsyncDisposable
    {
        private readonly ApiApplicationFactory root = new();
        private WebApplicationFactory<Program> host = null!;
        private HttpClient client = null!;
        public long[] Users { get; private set; } = [];
        public long[] Classes { get; private set; } = [];
        public long RoomId { get; private set; }
        public string KeyPrefix { get; } = schema + "-";
        public FixedClock Clock { get; } = clock;
        public FailBeforeCommit BeforeCommit { get; } = new();

        public static async Task<Fixture> OpenAsync(int capacity = 2, int a = 8, int b = 8, int c = 8,
            string now = Nine, string starts = Noon)
        {
            var schema = "enrollment_" + Guid.NewGuid().ToString("N");
            await WithDatabaseAsync($"CREATE SCHEMA {schema}");
            var connection = new NpgsqlConnectionStringBuilder(TestDatabase.PostgresConnectionString) { SearchPath = schema };
            var fixture = new Fixture(schema, connection.ConnectionString, new FixedClock(At(now)));
            try
            {
                fixture.NewHost();
                using var scope = fixture.host.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
                fixture.Users = await db.Set<User>().OrderBy(x => x.Id).Select(x => x.Id).Take(3).ToArrayAsync();
                Assert.AreEqual(3, fixture.Users.Length, "Enrollment scenarios need three seeded users.");
                int[] visits = [a, b, c];
                for (var i = 0; i < visits.Length; i++)
                {
                    var uid = fixture.Users[i];
                    await db.Set<Pass>().Where(x => x.UserId == uid).ExecuteDeleteAsync();
                    db.Set<Pass>().Add(new Pass { UserId = uid, RemainingVisits = visits[i], ValidUntil = Today });
                }
                var room = new Room { Name = "Север" };
                var classes = new[]
                {
                    new Class { Room = room, Title = "Йога", Capacity = capacity, DurationMinutes = 45, StartsAt = At(starts).UtcDateTime },
                    new Class { Room = room, Title = "Пилатес", Capacity = 10, DurationMinutes = 45, StartsAt = At("2026-09-23T14:00:00Z").UtcDateTime },
                    new Class { Room = room, Title = "Растяжка", Capacity = 10, DurationMinutes = 45, StartsAt = At("2026-09-24T12:00:00Z").UtcDateTime }
                };
                db.Set<Class>().AddRange(classes);
                await db.SaveChangesAsync();
                fixture.RoomId = room.Id;
                fixture.Classes = classes.Select(x => x.Id).ToArray();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public void NewHost()
        {
            // решение: Новый хост обнуляет лимитер после подготовки повтора, но сохраняет настоящие Postgres и Redis.
            client?.Dispose();
            host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ClubDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<ClubDbContext>>();
                services.AddDbContext<ClubDbContext>(options => options.UseNpgsql(connectionString).AddInterceptors(BeforeCommit));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
            }));
            client = host.CreateClient();
        }

        public async Task<long> SeedAsync(int person, int seats, string status = "active", int lesson = 0, string created = Yesterday)
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var row = new Enrollment
            {
                UserId = Users[person], ClassId = Classes[lesson], Seats = seats, Status = status,
                CreatedAt = At(created).UtcDateTime,
                CancelledAt = status == "cancelled" ? At(created).UtcDateTime : null
            };
            db.Set<Enrollment>().Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        }

        public async Task<Snapshot> StateAsync()
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var rows = await db.Set<Enrollment>().AsNoTracking().IgnoreQueryFilters()
                .Where(x => Classes.Contains(x.ClassId)).ToArrayAsync();
            var visits = await db.Set<Pass>().Where(x => Users.Contains(x.UserId)).OrderBy(x => x.UserId)
                .Select(x => x.RemainingVisits).ToArrayAsync();
            return new Snapshot(rows, visits, Classes);
        }

        public async Task ExpireAsync(int person)
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var date = Today.AddDays(-1);
            await db.Set<Pass>().Where(x => x.UserId == Users[person])
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ValidUntil, date));
        }

        public async Task ClubCancelAsync()
        {
            using var scope = host.Services.CreateScope();
            var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Assert.IsTrue(await work.CancelClassAsync(Classes[0]));
        }

        public Task<Reply> GetAsync(int person, long id) => SendAsync(person, HttpMethod.Get, $"/enrollments/{id}");
        public Task<Reply> CancelAsync(int person, long id) => SendAsync(person, HttpMethod.Post, $"/enrollments/{id}/cancel");
        public Task<Reply> ResizeAsync(int person, long id, int seats) =>
            SendAsync(person, HttpMethod.Post, $"/enrollments/{id}/seats", JsonSerializer.Serialize(new { seats }));
        public Task<Reply> CreateAsync(int person, int seats, string? key = null, int lesson = 0) =>
            SendAsync(person, HttpMethod.Post, "/enrollments", Body(seats, lesson), key ?? NewKey());
        public string Body(int seats, int lesson = 0) => JsonSerializer.Serialize(new { classId = Classes[lesson], seats });
        public string NewKey() => KeyPrefix + Guid.NewGuid().ToString("N");

        public async Task<Reply> SendAsync(int person, HttpMethod method, string path, string? json = null,
            string? key = null, bool admin = false)
        {
            using var request = new HttpRequestMessage(method, path);
            if (person >= 0 || person == -2)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", person < 0 ? "invalid-token" : Token(person, admin));
            if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private string Token(int person, bool admin)
        {
            var options = host.Services.GetRequiredService<JwtOptions>();
            Claim[] claims =
            [
                new(ClaimTypes.NameIdentifier, Users[person].ToString(CultureInfo.InvariantCulture)),
                new(ClaimTypes.Role, admin ? "admin" : "client")
            ];
            var signing = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Key)), SecurityAlgorithms.HmacSha256);
            var token = new JwtSecurityToken(options.Issuer, options.Audience, claims,
                new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), signing);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private static async Task WithDatabaseAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(TestDatabase.PostgresConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            client?.Dispose();
            try
            {
                await root.DisposeAsync();
            }
            finally
            {
                await WithDatabaseAsync($"DROP SCHEMA {schema} CASCADE");
            }
        }
    }
}
