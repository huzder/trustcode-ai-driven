using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using DataAccessLayer.UnitOfWork;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using WebApi.Auth;
using WebApi.Enrollments;

namespace WebApi.Tests;

[TestClass]
[DoNotParallelize]
public sealed class WaitlistContractTests
{
    private static readonly DateTimeOffset Morning = new(2026, 9, 22, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = Morning.AddHours(4);
    private static readonly DateTimeOffset Boundary = Start.AddHours(-2);
    private const string Window = "?from=2026-09-22T00:00:00Z&to=2026-09-23T00:00:00Z";

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task CancelledClassNeverPromotes(int minutesAfterStart)
    {
        await using var f = await Fixture.Create(2, 2, 0, 5);
        await f.JoinOk(1, 2);
        await using (var scope = f.Factory.Services.CreateAsyncScope())
        {
            Assert.IsTrue(await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CancelClassAsync(f.ClassId));
        }

        f.Clock.Now = Start.AddMinutes(minutesAfterStart);
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.State(0, [1], [2, 5]);
    }

    [TestMethod]
    public async Task ConcurrentJoins()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5);
        var results = await Race(f, "rooms", () => f.Join(1, 1), () => f.Join(1, 1));
        Assert.AreEqual(1, (await Read(results.Item1, HttpStatusCode.Created)).GetProperty("position").GetInt32());
        await Problem(results.Item2, HttpStatusCode.Conflict, "already-waiting");
        await f.State(2, [1], [0, 5]);
        Assert.AreEqual(2, (await f.Rows()).Length);
    }

    [TestMethod]
    [DataRow(2, 1, 5, 1)]
    [DataRow(3, 6, 6, 2)]
    public async Task BlockedHead(int headSeats, int headVisits, int tailVisits, int tailSeats)
    {
        await using var f = await Fixture.Create(2, 2, 0, headVisits, tailVisits);
        Assert.AreEqual(1, (await f.JoinOk(1, headSeats)).GetProperty("position").GetInt32());
        Assert.AreEqual(2, (await f.JoinOk(2, tailSeats)).GetProperty("position").GetInt32());
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.State(0, [1, 2], [2, headVisits, tailVisits]);
        Assert.AreEqual(3, (await f.Rows()).Length);
    }

    [TestMethod]
    public async Task PromotionRollback()
    {
        await using var f = await Fixture.Create(4, 4, 1, 5, 6);
        await f.JoinOk(1, 2);
        await f.JoinOk(2, 2);
        var before = await f.Rows();
        f.Sql.FailOnEnrollmentUpdate = 3;
        using var response = await f.Cancel();
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.IsTrue(f.Sql.FaultTriggered);
        await f.State(4, [1, 2], [1, 5, 6]);
        CollectionAssert.AreEqual(before.Select(x => (x.Id, x.Status, x.Seats, x.CancelledAt)).ToArray(),
            (await f.Rows()).Select(x => (x.Id, x.Status, x.Seats, x.CancelledAt)).ToArray());
        await f.Card(0, f.BookingId, "active", 4, 1);
    }

    [TestMethod]
    public async Task ScopedReplay()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5, 6);
        var other = await f.AddClass(1, Start);
        await f.AddBooking(0, other, 1);
        const string key = "same-key";
        var first = await f.JoinOk(1, 2, key);
        using var exact = await f.Join(1, 2, key);
        using var changed = await f.Join(1, 1, key, other);
        var separate = await Read(await f.Join(2, 1, key, other), HttpStatusCode.Created);
        Assert.AreEqual(other, separate.GetProperty("classId").GetInt64());
        Assert.AreEqual(1, separate.GetProperty("seats").GetInt32());
        Assert.AreEqual(1, separate.GetProperty("position").GetInt32());
        await f.State(2, [1], [0, 5, 6]);
        var original = (await f.Rows()).Single(x => x.Status == "waitlist");
        Assert.AreEqual(first.GetProperty("id").GetInt64(), original.Id);
        Assert.AreEqual(2, original.Seats);
        var waitingElsewhere = (await f.Rows(other)).Single(x => x.Status == "waitlist");
        Assert.AreEqual(f.Users[2], waitingElsewhere.UserId);
        Assert.AreEqual(1, (await f.Rows(other)).Where(x => x.Status == "active").Sum(x => x.Seats));
        var redis = f.Factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        foreach (var user in f.Users.Skip(1))
        {
            Assert.IsTrue(await redis.KeyExistsAsync($"idempotency:{EnrollmentIdempotency.WaitlistEndpoint}:{user}:{key}"));
            Assert.IsFalse(await redis.KeyExistsAsync($"idempotency:{EnrollmentIdempotency.EnrollmentEndpoint}:{user}:{key}"));
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task SeatsAvailable(int seats)
    {
        await using var f = await Fixture.Create(5, 3, 2, 5);
        await Problem(await f.Join(1, seats), HttpStatusCode.Conflict, "seats-available");
        await f.State(3, [], [2, 5]);
        Assert.AreEqual(1, (await f.Rows()).Length);
    }

    [TestMethod]
    [DataRow(false, "class-started")]
    [DataRow(true, "class-cancelled")]
    public async Task ClassConflicts(bool cancelled, string reason)
    {
        await using var f = await Fixture.Create(2, 2, 0, 5);
        if (cancelled)
        {
            await using var scope = f.Factory.Services.CreateAsyncScope();
            Assert.IsTrue(await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CancelClassAsync(f.ClassId));
        }
        else
        {
            f.Clock.Now = Start;
        }

        await Problem(await f.Join(1, 1), HttpStatusCode.Conflict, reason);
        await f.State(2, [], [0, 5]);
        Assert.AreEqual(1, (await f.Rows()).Length);
    }

    [TestMethod]
    public async Task RequiredInput()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5);
        var body = $"{{\"classId\":{f.ClassId},\"seats\":1}}";
        foreach (var (header, json) in new (string?, string?)[]
        {
            (null, body), ("", body), ("  ", body), ("key", null), ("key", ""), ("key", "null"), ("key", "{"),
            ("key", "{\"seats\":1}"), ("key", $"{{\"classId\":{f.ClassId}}}"),
            ("key", "{\"classId\":\"abc\",\"seats\":1}"),
            ("key", $"{{\"classId\":{f.ClassId},\"seats\":1.5}}"),
            ("key", $"{{\"classId\":{f.ClassId},\"seats\":0}}")
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist");
            if (header is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", header);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            await Problem(await f.Clients[1].SendAsync(request), HttpStatusCode.BadRequest);
        }

        await Problem(await f.Join(1, 1, classId: -999), HttpStatusCode.NotFound, "class-not-found");
        await f.State(2, [], [0, 5]);
        Assert.AreEqual(1, (await f.Rows()).Length);
    }

    [TestMethod]
    public async Task JoinForAdditionalSeats()
    {
        await using var f = await Fixture.Create(5, 3, 0, 5, 5);
        var ownBooking = await f.AddBooking(1, f.ClassId, 1);
        f.Clock.Now = Morning.AddMinutes(-1);
        await f.JoinOk(2, 2);
        f.Clock.Now = Morning;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = JsonContent.Create(new { classId = f.ClassId, seats = 2, userId = f.Users[2] })
        };
        request.Headers.Add("Idempotency-Key", "join-b");
        var receipt = await Read(await f.Clients[1].SendAsync(request), HttpStatusCode.Created);
        Fields(receipt, "id", "classId", "seats", "position", "createdAt");
        Assert.AreEqual(f.ClassId, receipt.GetProperty("classId").GetInt64());
        Assert.AreEqual(2, receipt.GetProperty("seats").GetInt32());
        Assert.AreEqual(2, receipt.GetProperty("position").GetInt32());
        var created = receipt.GetProperty("createdAt").GetDateTimeOffset();
        Assert.AreEqual(Morning, created);
        Assert.AreEqual(TimeSpan.Zero, created.Offset);
        await f.State(4, [2, 1], [0, 5, 5]);
        Assert.AreEqual(f.Users[1], (await f.Rows()).Single(x => x.Id == receipt.GetProperty("id").GetInt64()).UserId);
        await f.Card(1, ownBooking, "active", 1, 5);
    }

    [TestMethod]
    public async Task LateCancellation()
    {
        await using var f = await Fixture.Create(2, 2, 3, 5);
        var waiting = (await f.JoinOk(1, 2)).GetProperty("id").GetInt64();
        await f.Schedule(0, 2, 0);
        await f.Schedule(1, 0, 0);
        var loadUrl = $"/analytics/load?from=2026-09-22&to=2026-09-22&roomId={f.RoomId}";
        var before = (await Read(await f.Admin.GetAsync(loadUrl), HttpStatusCode.OK))
            .GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual(2, before.GetProperty("bookedSeats").GetInt32());

        f.Clock.Now = Boundary.AddSeconds(1);
        await Cancellation(await f.Cancel(), f.BookingId, 0);
        await f.Schedule(0, 0, 0);
        var item = await f.Schedule(1, 2, 0);
        var after = (await Read(await f.Admin.GetAsync(loadUrl), HttpStatusCode.OK))
            .GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual(2, after.GetProperty("bookedSeats").GetInt32());
        await f.State(2, [], [3, 3]);
        var promoted = (await f.Rows()).Single(x => x.Status == "active");
        Assert.AreNotEqual(waiting, promoted.Id);
        Assert.IsFalse(item.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Number &&
            p.Value.TryGetInt64(out var value) && value == promoted.Id && p.Name.Contains("enrollment", StringComparison.OrdinalIgnoreCase)));
        using var hidden = await f.Clients[1].GetAsync($"/enrollments/{waiting}");
        Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode);
        await f.Card(1, promoted.Id, "active", 2, 3);
    }

    [TestMethod]
    public async Task LeavingShiftsQueue()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5, 5, 5, 5);
        f.Clock.Now = Morning.AddMinutes(-3);
        var first = (await f.JoinOk(1, 1)).GetProperty("id").GetInt64();
        f.Clock.Now = Morning.AddMinutes(-2);
        await f.JoinOk(2, 1);
        f.Clock.Now = Morning.AddMinutes(-1);
        await f.JoinOk(3, 1);
        f.Clock.Now = Morning;
        await Left(await f.Leave(1, first), first);
        await Left(await f.Leave(1, first), first);
        Assert.AreEqual(3, (await f.JoinOk(4, 1)).GetProperty("position").GetInt32());
        await f.State(2, [2, 3, 4], [0, 5, 5, 5, 5]);
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.State(2, [4], [2, 5, 4, 4, 5]);
        CollectionAssert.AreEquivalent(new[] { f.Users[2], f.Users[3] },
            (await f.Rows()).Where(x => x.Status == "active" && x.Seats == 1).Select(x => x.UserId).ToArray());
    }

    [TestMethod]
    public async Task LeaveInputAndOwnership()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5, 5);
        var waiting = (await f.JoinOk(1, 2)).GetProperty("id").GetInt64();
        await Problem(await f.Clients[2].PostAsync("/enrollments/waitlist/abc/cancel", null), HttpStatusCode.BadRequest);
        await Problem(await f.Clients[2].PostAsync("/enrollments/waitlist/9223372036854775808/cancel", null), HttpStatusCode.BadRequest);
        await Problem(await f.Leave(2, waiting), HttpStatusCode.NotFound);
        await Problem(await f.Leave(2, -99), HttpStatusCode.NotFound);
        await Problem(await f.Leave(0, f.BookingId), HttpStatusCode.NotFound);
        await f.State(2, [1], [0, 5, 5]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BookingRacesWithPromotion(bool cancelFirst)
    {
        await using var f = await Fixture.Create(2, 2, 0, 3, 4);
        await f.JoinOk(1, 2);
        Func<Task<HttpResponseMessage>> direct = () => f.CreateBooking(2, 2);
        var (first, second) = await Race(f, "classes", cancelFirst ? f.Cancel : direct, cancelFirst ? direct : f.Cancel);
        await Cancellation(cancelFirst ? first : second, f.BookingId, 2);
        await Problem(cancelFirst ? second : first, HttpStatusCode.Conflict, "capacity-exceeded");
        await f.State(2, [], [2, 1, 4]);
        var rows = await f.Rows();
        Assert.AreEqual(f.Users[1], rows.Single(x => x.Status == "active").UserId);
        Assert.IsFalse(rows.Any(x => x.UserId == f.Users[2]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PromotionUsesCancellationDate(bool expired)
    {
        await using var f = await Fixture.Create(2, 2, 0, 2, 5);
        await f.UpdateClassStart(Start.AddDays(2));
        await f.SetValidity(1, new DateOnly(2026, 9, 22));
        await f.SetValidity(2, new DateOnly(2026, 9, 25));
        f.Clock.Now = Morning.AddDays(-1);
        await f.JoinOk(1, 2);
        await f.JoinOk(2, 1);
        f.Clock.Now = Morning.AddHours(14).AddSeconds(expired ? 0 : -1);
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.State(expired ? 0 : 2, expired ? [1, 2] : [2], [2, expired ? 2 : 0, 5]);
        if (!expired) Assert.AreEqual(f.Users[1], (await f.Rows()).Single(x => x.Status == "active").UserId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LeavingRacesWithPromotion(bool cancelFirst)
    {
        await using var f = await Fixture.Create(2, 2, 0, 3);
        await f.SetValidity(1, new DateOnly(2026, 9, 23));
        var waiting = (await f.JoinOk(1, 2)).GetProperty("id").GetInt64();
        f.Clock.Now = Boundary;
        Func<Task<HttpResponseMessage>> leave = () => f.Leave(1, waiting);
        var (first, second) = await Race(f, "rooms", cancelFirst ? f.Cancel : leave, cancelFirst ? leave : f.Cancel);
        await Cancellation(cancelFirst ? first : second, f.BookingId, 2);
        await Left(cancelFirst ? second : first, waiting);
        await Left(await f.Leave(1, waiting), waiting);
        await f.State(cancelFirst ? 2 : 0, [], [2, cancelFirst ? 1 : 3]);
        var rows = await f.Rows();
        Assert.AreEqual(cancelFirst ? "waitlist-promoted" : "waitlist-left", rows.Single(x => x.Id == waiting).Status);
        if (cancelFirst)
        {
            var active = rows.Single(x => x.Status == "active");
            Assert.AreEqual(f.Users[1], active.UserId);
            Assert.AreNotEqual(waiting, active.Id);
        }
    }

    [TestMethod]
    public async Task PromotionRefreshesCards()
    {
        await using var f = await Fixture.Create(2, 2, 3, 5);
        var other = await f.AddClass(5, Start.AddDays(1));
        var a = await f.AddBooking(0, other, 1);
        var b = await f.AddBooking(1, other, 1);
        var oldB = await f.AddBooking(1, other, 1, "cancelled");
        await f.JoinOk(1, 2);
        await f.Card(0, f.BookingId, "active", 2, 3);
        await f.Card(0, a, "active", 1, 3);
        await f.Card(1, b, "active", 1, 5);
        await f.Card(1, oldB, "cancelled", 1, 5);
        f.Clock.Now = Boundary;
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.Card(0, f.BookingId, "cancelled", 2, 5);
        await f.Card(0, a, "active", 1, 5);
        await f.Card(1, b, "active", 1, 3);
        await f.Card(1, oldB, "cancelled", 1, 3);
        var promoted = (await f.Rows()).Single(x => x.Status == "active");
        await f.Card(1, promoted.Id, "active", 2, 3);
    }

    [TestMethod]
    public async Task RefundFundsOnePromotion()
    {
        await using var f = await Fixture.Create(2, 2, 0);
        var waiting = (await f.JoinOk(0, 2)).GetProperty("id").GetInt64();
        f.Clock.Now = Boundary;
        var (first, second) = await Race(f, "rooms", f.Cancel, f.Cancel);
        await Cancellation(first, f.BookingId, 2);
        await Cancellation(second, f.BookingId, 2);
        f.Clock.Now = Start.AddMinutes(1);
        await Cancellation(await f.Cancel(), f.BookingId, 2);
        await f.State(2, [], [0]);
        var rows = await f.Rows();
        Assert.AreEqual("waitlist-promoted", rows.Single(x => x.Id == waiting).Status);
        Assert.AreEqual("cancelled", rows.Single(x => x.Id == f.BookingId).Status);
        Assert.AreNotEqual(waiting, rows.Single(x => x.Status == "active").Id);
        Assert.AreEqual(3, rows.Length);
    }

    [TestMethod]
    public async Task DecreasingSeatsDoesNotPromote()
    {
        await using var f = await Fixture.Create(4, 4, 0, 6, 3);
        await f.JoinOk(1, 2);
        var card = await Read(await f.Clients[0].PostAsJsonAsync($"/enrollments/{f.BookingId}/seats", new { seats = 2 }), HttpStatusCode.OK);
        Assert.AreEqual(2, card.GetProperty("pass").GetProperty("remainingVisits").GetInt32());
        await f.Schedule(1, 0, 2);
        await f.State(2, [1], [2, 6, 3]);
        await Read(await f.CreateBooking(2, 2), HttpStatusCode.Created);
        await f.Schedule(2, 2, 0);
        await f.State(4, [1], [2, 6, 1]);
    }

    [TestMethod]
    public async Task StartedClassDoesNotPromote()
    {
        await using var f = await Fixture.Create(2, 2, 1, 5);
        await f.JoinOk(1, 2);
        f.Clock.Now = Start;
        await Problem(await f.Cancel(), HttpStatusCode.Conflict, "class-started");
        await f.State(2, [1], [1, 5]);
        await f.Card(0, f.BookingId, "active", 2, 1);
        Assert.AreEqual(2, (await f.Rows()).Length);
    }

    [TestMethod]
    public async Task AuthenticationAndSharedLimit()
    {
        await using var f = await Fixture.Create(2, 2, 0, 5, 5);
        var ownCard = await f.AddBooking(1, await f.AddClass(2, Start.AddDays(1)), 1);
        using var anonymous = f.Factory.CreateClient();
        using var invalid = f.Factory.CreateClient();
        invalid.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid");
        foreach (var client in new[] { anonymous, invalid })
        {
            using var join = await client.PostAsJsonAsync("/enrollments/waitlist", new { classId = f.ClassId, seats = 1 });
            using var leave = await client.PostAsync("/enrollments/waitlist/99/cancel", null);
            Assert.AreEqual(HttpStatusCode.Unauthorized, join.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, leave.StatusCode);
        }

        for (var i = 0; i < 30; i++)
        {
            using var schedule = await f.Clients[1].GetAsync($"/schedule{Window}&roomId={f.RoomId}");
            using var card = await f.Clients[1].GetAsync($"/enrollments/{ownCard}");
            Assert.AreEqual(HttpStatusCode.OK, schedule.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, card.StatusCode);
        }

        using var rejected = await f.Join(1, 1, "rate-key");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        await f.State(2, [], [0, 5, 5]);
        Assert.AreEqual(1, (await f.JoinOk(2, 1, "rate-key")).GetProperty("position").GetInt32());
        await f.State(2, [2], [0, 5, 5]);
    }

    private static async Task<(HttpResponseMessage, HttpResponseMessage)> Race(Fixture fixture, string table,
        Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        var gate = fixture.Sql.Gate = new LockGate(table);
        var firstRequest = first();
        Task<HttpResponseMessage>? secondRequest = null;
        var timeout = TimeSpan.FromSeconds(15);
        try
        {
            await gate.Held.Task.WaitAsync(timeout);
            secondRequest = second();
            await gate.SecondEntered.Task.WaitAsync(timeout);
        }
        finally
        {
            gate.Release.TrySetResult(true);
        }

        return (await firstRequest.WaitAsync(timeout), await secondRequest!.WaitAsync(timeout));
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode expected)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(expected, response.StatusCode, text);
            using var json = JsonDocument.Parse(text);
            return json.RootElement.Clone();
        }
    }

    private static void Fields(JsonElement body, params string[] names) =>
        CollectionAssert.AreEquivalent(names, body.EnumerateObject().Select(x => x.Name).ToArray());

    private static async Task Problem(HttpResponseMessage response, HttpStatusCode status, string? reason = null)
    {
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await Read(response, status);
        Assert.AreEqual((int)status, body.GetProperty("status").GetInt32());
        Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
        if (reason is not null) Assert.AreEqual(reason, body.GetProperty("reason").GetString());
    }

    private static async Task Cancellation(HttpResponseMessage response, long id, int refunded)
    {
        var body = await Read(response, HttpStatusCode.OK);
        Fields(body, "id", "status", "refundedVisits");
        Assert.AreEqual(id, body.GetProperty("id").GetInt64());
        Assert.AreEqual("cancelled", body.GetProperty("status").GetString());
        Assert.AreEqual(refunded, body.GetProperty("refundedVisits").GetInt32());
    }

    private static async Task Left(HttpResponseMessage response, long id)
    {
        var body = await Read(response, HttpStatusCode.OK);
        Fields(body, "id", "status");
        Assert.AreEqual(id, body.GetProperty("id").GetInt64());
        Assert.AreEqual("cancelled", body.GetProperty("status").GetString());
    }

    private sealed class ClockSource : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Morning;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LockGate(string table)
    {
        public string Table { get; } = table;
        public int Entered;
        public int Exited;
        public TaskCompletionSource<bool> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class SqlControl : DbCommandInterceptor
    {
        public LockGate? Gate;
        public int FailOnEnrollmentUpdate;
        public bool FaultTriggered;
        private int _enrollmentUpdates;

        private static bool Updates(DbCommand command, string table) => command.CommandText.TrimStart().Replace("\"", "", StringComparison.Ordinal)
            .StartsWith($"UPDATE {table} ", StringComparison.OrdinalIgnoreCase);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var gate = Gate;
            if (gate is not null && Updates(command, gate.Table) && Interlocked.Increment(ref gate.Entered) == 2)
            {
                gate.SecondEntered.TrySetResult(true);
            }

            if (FailOnEnrollmentUpdate > 0 && Updates(command, "enrollments") &&
                Interlocked.Increment(ref _enrollmentUpdates) == FailOnEnrollmentUpdate)
            {
                FaultTriggered = true;
                throw new InvalidOperationException("Injected failure after preparation of the first promotion.");
            }

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            var gate = Gate;
            if (gate is not null && Updates(command, gate.Table) && Interlocked.Increment(ref gate.Exited) == 1)
            {
                gate.Held.TrySetResult(true);
                await gate.Release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class WaitlistFactory(ClockSource clock, SqlControl sql) : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.AddDbContext<ClubDbContext>(options => options.AddInterceptors(sql));
            });
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ClockSource Clock { get; } = new();
        public SqlControl Sql { get; } = new();
        public WaitlistFactory Factory { get; }
        public HttpClient[] Clients { get; private set; } = [];
        public HttpClient Admin { get; private set; } = null!;
        public long[] Users { get; private set; } = [];
        public long RoomId { get; private set; }
        public long ClassId { get; private set; }
        public long BookingId { get; private set; }
        private long _adminId;

        private Fixture() => Factory = new WaitlistFactory(Clock, Sql);

        public static async Task<Fixture> Create(int capacity, int occupied, params int[] visits)
        {
            var f = new Fixture();
            try
            {
                await using var scope = f.Factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
                var room = new Room { Name = $"Waitlist {Guid.NewGuid():N}" };
                var users = Enumerable.Range(0, visits.Length).Select(_ => NewUser("user")).ToArray();
                var admin = NewUser("admin");
                db.Add(room);
                db.Users.AddRange(users.Append(admin));
                await db.SaveChangesAsync();
                f.Users = users.Select(x => x.Id).ToArray();
                f._adminId = admin.Id;
                f.RoomId = room.Id;
                db.Passes.AddRange(users.Select((user, i) => new Pass
                {
                    UserId = user.Id, RemainingVisits = visits[i], ValidUntil = new DateOnly(2026, 9, 30)
                }));
                await db.SaveChangesAsync();
                f.ClassId = await f.AddClass(capacity, Start);
                f.BookingId = await f.AddBooking(0, f.ClassId, occupied);
                var tokens = ActivatorUtilities.GetServiceOrCreateInstance<AccessTokenService>(scope.ServiceProvider);
                f.Clients = users.Select(u => f.Authenticated(tokens, u)).ToArray();
                f.Admin = f.Authenticated(tokens, admin);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        private static User NewUser(string role) => new()
        {
            Email = $"wait-{Guid.NewGuid():N}@example.test", PasswordHash = "unused", Role = role,
            CreatedAt = Morning.AddDays(-2).UtcDateTime
        };

        private HttpClient Authenticated(AccessTokenService tokens, User user)
        {
            var login = JsonSerializer.SerializeToElement(tokens.Create(user));
            var jwt = login.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String)
                .Select(x => x.Value.GetString()).Single(x => x?.Count(c => c == '.') == 2);
            var client = Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            return client;
        }

        public async Task<long> AddClass(int capacity, DateTimeOffset startsAt)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var scheduled = new Class { RoomId = RoomId, Title = "Waitlist scenario", Capacity = capacity,
                StartsAt = startsAt.UtcDateTime, DurationMinutes = 45 };
            db.Classes.Add(scheduled);
            await db.SaveChangesAsync();
            return scheduled.Id;
        }

        public async Task<long> AddBooking(int user, long classId, int seats, string status = "active")
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var booking = new Enrollment { UserId = Users[user], ClassId = classId, Seats = seats,
                Status = status, CreatedAt = Morning.AddDays(-2).UtcDateTime };
            db.Enrollments.Add(booking);
            await db.SaveChangesAsync();
            return booking.Id;
        }

        public async Task SetValidity(int user, DateOnly day)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var userId = Users[user];
            await db.Passes.Where(x => x.UserId == userId).ExecuteUpdateAsync(x => x.SetProperty(p => p.ValidUntil, day));
        }

        public async Task UpdateClassStart(DateTimeOffset startsAt)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            await db.Classes.Where(x => x.Id == ClassId).ExecuteUpdateAsync(x => x.SetProperty(c => c.StartsAt, startsAt.UtcDateTime));
        }

        public Task<HttpResponseMessage> Join(int user, int seats, string? key = null, long? classId = null) =>
            Post(user, "/enrollments/waitlist", classId ?? ClassId, seats, key);

        public async Task<JsonElement> JoinOk(int user, int seats, string? key = null) =>
            await Read(await Join(user, seats, key), HttpStatusCode.Created);

        public Task<HttpResponseMessage> CreateBooking(int user, int seats) => Post(user, "/enrollments", ClassId, seats, null);

        private async Task<HttpResponseMessage> Post(int user, string path, long classId, int seats, string? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { classId, seats }) };
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
            return await Clients[user].SendAsync(request);
        }

        public Task<HttpResponseMessage> Cancel() => Clients[0].PostAsync($"/enrollments/{BookingId}/cancel", null);
        public Task<HttpResponseMessage> Leave(int user, long id) => Clients[user].PostAsync($"/enrollments/waitlist/{id}/cancel", null);

        public async Task<Enrollment[]> Rows(long? classId = null)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var selected = classId ?? ClassId;
            return await db.Enrollments.AsNoTracking().Where(x => x.ClassId == selected).OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.Id).ToArrayAsync();
        }

        public async Task State(int occupied, int[] waiting, int[] visits)
        {
            var rows = await Rows();
            Assert.AreEqual(occupied, rows.Where(x => x.Status == "active").Sum(x => x.Seats));
            CollectionAssert.AreEqual(waiting.Select(i => Users[i]).ToArray(),
                rows.Where(x => x.Status == "waitlist").Select(x => x.UserId).ToArray());
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var balances = await db.Passes.AsNoTracking().Where(x => Users.Contains(x.UserId))
                .ToDictionaryAsync(x => x.UserId, x => x.RemainingVisits);
            CollectionAssert.AreEqual(visits, Users.Select(id => balances[id]).ToArray());
        }

        public async Task Card(int user, long id, string status, int seats, int visits)
        {
            var card = await Read(await Clients[user].GetAsync($"/enrollments/{id}"), HttpStatusCode.OK);
            Assert.AreEqual(status, card.GetProperty("status").GetString());
            Assert.AreEqual(seats, card.GetProperty("seats").GetInt32());
            Assert.AreEqual(visits, card.GetProperty("pass").GetProperty("remainingVisits").GetInt32());
        }

        public async Task<JsonElement> Schedule(int user, int mySeats, int freeSeats)
        {
            var body = await Read(await Clients[user].GetAsync($"/schedule{Window}&roomId={RoomId}"), HttpStatusCode.OK);
            var item = body.GetProperty("items").EnumerateArray().Single();
            Assert.AreEqual(mySeats, item.GetProperty("mySeats").GetInt32());
            Assert.AreEqual(freeSeats, item.GetProperty("freeSeats").GetInt32());
            return item;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (RoomId != 0)
                {
                    await using var scope = Factory.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
                    var classes = db.Classes.IgnoreQueryFilters().Where(x => x.RoomId == RoomId);
                    await db.Enrollments.Where(x => classes.Any(c => c.Id == x.ClassId)).ExecuteDeleteAsync();
                    await classes.ExecuteDeleteAsync();
                    await db.Rooms.Where(x => x.Id == RoomId).ExecuteDeleteAsync();
                    await db.Passes.Where(x => Users.Contains(x.UserId)).ExecuteDeleteAsync();
                    await db.Users.Where(x => Users.Contains(x.Id) || x.Id == _adminId).ExecuteDeleteAsync();
                }
            }
            finally
            {
                foreach (var client in Clients) client.Dispose();
                Admin?.Dispose();
                await Factory.DisposeAsync();
            }
        }
    }
}
