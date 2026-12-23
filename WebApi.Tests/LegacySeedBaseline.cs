using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace WebApi.Tests;

internal static class LegacySeedBaseline
{
    internal static readonly DateTime Now = new(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc);

    internal sealed record UserRow(string Email, string Role, DateTime CreatedAt);
    internal sealed record ClassRow(string Room, string Title, DateTime StartsAt, int Duration, int Capacity, bool IsCancelled);
    internal sealed record PassRow(string Email, int Visits, DateOnly ValidUntil);
    internal sealed record EnrollmentRow(string Email, ClassRow Class, int Seats, string Status, DateTime CreatedAt, DateTime? CancelledAt);
    internal sealed record Snapshot(UserRow[] Users, string[] Rooms, ClassRow[] Classes, PassRow[] Passes, EnrollmentRow[] Enrollments);

    internal static Snapshot Expected()
    {
        var random = new Random(20260101);
        var today = DateOnly.FromDateTime(Now);
        string[] rooms = ["Hall A", "Hall B", "Hall C", "Hall D", "Hall E", "Hall F", "Hall G", "Hall H", "Hall J", "Hall K"];
        string[] titles = ["Yoga", "Pilates", "Stretching", "Functional Training", "Boxing", "Cycling", "Aerobics", "Barre", "TRX", "Dance Mix"];
        int[] durations = [45, 60, 90];
        var users = Enumerable.Range(0, 205).Select(i => i < 200
            ? new UserRow($"user{i + 1:D3}@club.test", "user", Now.AddDays(-random.Next(30, 400)))
            : new UserRow($"admin{i - 199:D3}@club.test", "admin", Now.AddDays(-random.Next(30, 400)))).ToArray();

        var visits = new int[users.Length];
        var expiry = new DateOnly[users.Length];
        for (var i = 0; i < users.Length; i++)
        {
            var position = i + 1;
            visits[i] = (position % 20) switch { 0 => 0, 10 => 1, _ => 10 + random.Next(0, 31) };
            expiry[i] = position % 17 == 0 ? today.AddDays(-random.Next(1, 31)) : today.AddDays(30 + random.Next(0, 151));
        }

        var classes = new ClassRow[200];
        for (var i = 0; i < classes.Length; i++)
        {
            var start = i > 0 && i % 40 == 0 ? classes[i - 1].StartsAt : Now.AddMinutes((i - 100) * 432);
            classes[i] = new ClassRow(rooms[i % 10], titles[i % 10], start, durations[i % 3], 8 + random.Next(0, 23), i % 13 == 0);
        }

        int[] soon = [20, 50, 80, 100, 115];
        for (var i = 0; i < soon.Length; i++)
        {
            classes[150 + i] = classes[150 + i] with { StartsAt = Now.AddMinutes(soon[i]), IsCancelled = false };
        }

        var taken = new int[classes.Length];
        var enrollments = new List<EnrollmentRow>();
        var donorPosition = 0;

        DateTime CreationTime(int slot)
        {
            var upper = classes[slot].StartsAt < Now ? classes[slot].StartsAt : Now;
            return upper.AddHours(-random.Next(1, 721));
        }

        void AddActive(int user, int slot, int seats, DateTime created)
        {
            visits[user] -= seats;
            taken[slot] += seats;
            enrollments.Add(new EnrollmentRow(users[user].Email, classes[slot], seats, "active", created, null));
        }

        int NextDonor(int seats)
        {
            for (var attempt = 0; attempt < users.Length; attempt++)
            {
                var i = donorPosition++ % users.Length;
                if (visits[i] >= seats && expiry[i] >= today)
                {
                    return i;
                }
            }

            return -1;
        }

        for (var i = 0; i < 250; i++)
        {
            var user = random.Next(0, 200);
            var slot = random.Next(0, classes.Length);
            var seats = random.Next(1, 4);
            var created = CreationTime(slot);
            if (i % 5 == 0)
            {
                var window = classes[slot].StartsAt - created;
                var offset = TimeSpan.FromHours(random.Next(1, 48));
                enrollments.Add(new EnrollmentRow(users[user].Email, classes[slot], seats, "cancelled", created,
                    created + (offset < window ? offset : window * 0.5)));
            }
            else if (taken[slot] + seats <= classes[slot].Capacity && visits[user] >= seats)
            {
                AddActive(user, slot, seats, created);
            }
        }

        int[] targets = [0, 0, 1, 1, 2, 2];
        var slots = Enumerable.Range(0, classes.Length);
        var filled = slots.Where(i => !classes[i].IsCancelled && classes[i].StartsAt > Now.AddHours(3)).Take(targets.Length).ToArray();
        for (var i = 0; i < filled.Length; i++)
        {
            var slot = filled[i];
            while (classes[slot].Capacity - taken[slot] > targets[i])
            {
                var seats = Math.Min(2, classes[slot].Capacity - taken[slot] - targets[i]);
                var user = NextDonor(seats);
                if (user < 0)
                {
                    break;
                }

                AddActive(user, slot, seats, CreationTime(slot));
            }
        }

        foreach (var slot in slots.Where(i => !classes[i].IsCancelled && classes[i].StartsAt > Now.AddDays(1)).Skip(20).Take(3))
        {
            var user = NextDonor(2);
            if (user >= 0 && taken[slot] + 2 <= classes[slot].Capacity)
            {
                AddActive(user, slot, 1, CreationTime(slot));
                AddActive(user, slot, 1, CreationTime(slot));
            }
        }

        var passes = users.Select((user, i) => new PassRow(user.Email, visits[i], expiry[i])).ToArray();
        return new Snapshot(users, rooms, classes, passes, enrollments.ToArray());
    }

    internal static async Task<Snapshot> ReadAsync(DataAccessLayer.ClubDbContext db)
    {
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var rooms = await db.Rooms.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name);
        var emails = users.ToDictionary(x => x.Id, x => x.Email);
        var classes = (await db.Classes.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(x => x.Id,
            x => new ClassRow(rooms[x.RoomId], x.Title, x.StartsAt, x.DurationMinutes, x.Capacity, x.IsCancelled));
        var passes = await db.Passes.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var enrollments = await db.Enrollments.IgnoreQueryFilters().AsNoTracking().ToListAsync();

        Assert.IsTrue(users.All(x => !string.IsNullOrWhiteSpace(x.PasswordHash)));
        return new Snapshot(
            users.Select(x => new UserRow(x.Email, x.Role, x.CreatedAt)).ToArray(),
            rooms.Values.ToArray(),
            classes.Values.ToArray(),
            passes.Select(x => new PassRow(emails[x.UserId], x.RemainingVisits, x.ValidUntil)).ToArray(),
            enrollments.Select(x => new EnrollmentRow(emails[x.UserId], classes[x.ClassId], x.Seats, x.Status, x.CreatedAt, x.CancelledAt)).ToArray());
    }

    internal static void AssertMatches(Snapshot expected, Snapshot actual)
    {
        Compare(expected.Users, actual.Users, "users");
        Compare(expected.Rooms, actual.Rooms, "rooms");
        Compare(expected.Classes, actual.Classes, "classes");
        Compare(expected.Passes, actual.Passes, "passes");
        Compare(expected.Enrollments, actual.Enrollments, "enrollments");
    }

    private static void Compare<T>(T[] expected, T[] actual, string table)
    {
        static string[] OrderedJson(T[] rows) => rows.Select(row => JsonSerializer.Serialize(row))
            .OrderBy(row => row, StringComparer.Ordinal).ToArray();

        Assert.AreEqual(expected.Length, actual.Length, table);
        CollectionAssert.AreEqual(OrderedJson(expected), OrderedJson(actual), table);
    }
}
