using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using WebApi.Auth;

namespace WebApi.Tests;

[TestClass]
public class DatabaseInitializationTests
{
    private const string InitialMigration = "20260922072701_Initial";

    [TestMethod]
    public async Task EmptyDatabaseIsMigratedAndMatchesLegacySeed()
    {
        await using var database = new IsolatedDatabase();
        await StartAsync(database);

        await using var db = database.CreateContext();
        await AssertMigrationsAppliedAsync(db);
        LegacySeedBaseline.AssertMatches(LegacySeedBaseline.Expected(), await LegacySeedBaseline.ReadAsync(db));
    }

    [TestMethod]
    public async Task PrecreatedDatabaseStartsWithoutEfWarnings()
    {
        await using var database = new IsolatedDatabase();
        await using var db = database.CreateContext();
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync();

        using var app = database.CreateApplication();
        using var strictApp = app.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services => services.AddDbContext<ClubDbContext>(options =>
                options.ConfigureWarnings(warnings => warnings.Throw(
                    CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning,
                    RelationalEventId.CommandError))));
        });
        using var client = strictApp.CreateClient();
        using var response = await client.GetAsync("/health");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        await AssertMigrationsAppliedAsync(db);
    }

    [TestMethod]
    public async Task RestartPreservesBaselineSchemaAndAllSeedRows()
    {
        await using var database = new IsolatedDatabase();
        await StartAsync(database);

        string[][] before;
        await using (var db = database.CreateContext())
        {
            CollectionAssert.AreEqual(new[] { InitialMigration }, (await db.Database.GetAppliedMigrationsAsync()).ToArray());
            before = await ReadStoredSeedAsync(db);
        }

        await StartAsync(database);

        await using var restarted = database.CreateContext();
        await AssertMigrationsAppliedAsync(restarted);
        CollectionAssert.AreEqual(new[] { InitialMigration }, (await restarted.Database.GetAppliedMigrationsAsync()).ToArray());
        var after = await ReadStoredSeedAsync(restarted);
        for (var table = 0; table < before.Length; table++)
        {
            Assert.IsTrue(before[table].Length > 0);
            CollectionAssert.AreEqual(before[table], after[table]);
        }
    }

    [TestMethod]
    public async Task SeededUserCanLogIn()
    {
        await using var database = new IsolatedDatabase();
        using var app = database.CreateApplication();
        using var client = app.CreateClient();

        using var response = await client.PostAsJsonAsync("/auth/login", new
        {
            email = "user001@club.test",
            password = "Password123!"
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.IsNotNull(login);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(login.AccessToken);

        await using var db = database.CreateContext();
        var user = await db.Users.SingleAsync(x => x.Email == "user001@club.test");
        Assert.AreEqual(user.Id.ToString(), jwt.Claims.Single(x => x.Type == ClaimTypes.NameIdentifier).Value);
        Assert.AreEqual(user.Email, jwt.Claims.Single(x => x.Type == ClaimTypes.Name).Value);
        Assert.AreEqual("user", jwt.Claims.Single(x => x.Type == ClaimTypes.Role).Value);
        Assert.IsFalse(string.IsNullOrEmpty(jwt.RawSignature));
    }

    [TestMethod]
    public async Task FailedSeedRollsBackAndNextStartupCompletesIt()
    {
        await using var database = new IsolatedDatabase();
        using (var app = database.CreateApplication(new FailFinalSeedSave()))
        {
            var error = Assert.ThrowsException<InvalidOperationException>(() => app.CreateClient().Dispose());
            Assert.AreEqual(FailFinalSeedSave.ErrorMessage, error.Message);
        }

        await using (var db = database.CreateContext())
        {
            await AssertMigrationsAppliedAsync(db);
            foreach (var table in await ReadStoredSeedAsync(db))
            {
                Assert.AreEqual(0, table.Length);
            }
        }

        await StartAsync(database);
        await using var restarted = database.CreateContext();
        LegacySeedBaseline.AssertMatches(LegacySeedBaseline.Expected(), await LegacySeedBaseline.ReadAsync(restarted));
    }

    private static async Task StartAsync(IsolatedDatabase database)
    {
        using var app = database.CreateApplication();
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task AssertMigrationsAppliedAsync(ClubDbContext db)
    {
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        CollectionAssert.Contains(applied, InitialMigration);
        CollectionAssert.AreEqual(db.Database.GetMigrations().ToArray(), applied);
        Assert.IsFalse(db.Database.HasPendingModelChanges());
    }

    private static async Task<string[][]> ReadStoredSeedAsync(ClubDbContext db) =>
    [
        await ReadTableAsync<User>(db),
        await ReadTableAsync<Room>(db),
        await ReadTableAsync<Class>(db),
        await ReadTableAsync<Pass>(db),
        await ReadTableAsync<Enrollment>(db)
    ];

    private static async Task<string[]> ReadTableAsync<TEntity>(ClubDbContext db) where TEntity : class =>
        (await db.Set<TEntity>().IgnoreQueryFilters().ToListAsync())
        .Select(row => JsonSerializer.Serialize(db.Entry(row).Properties
            .OrderBy(property => property.Metadata.Name, StringComparer.Ordinal)
            .ToDictionary(property => property.Metadata.Name, property => property.CurrentValue)))
        .OrderBy(row => row, StringComparer.Ordinal)
        .ToArray();

    private sealed class IsolatedDatabase : IAsyncDisposable
    {
        private readonly string _connectionString = new NpgsqlConnectionStringBuilder(TestDatabase.PostgresConnectionString)
        {
            Database = $"club_init_{Guid.NewGuid():N}"
        }.ConnectionString;

        public ApiApplicationFactory CreateApplication(SaveChangesInterceptor? interceptor = null) =>
            new SeedApplicationFactory(_connectionString, interceptor);

        public ClubDbContext CreateContext() => new(new DbContextOptionsBuilder<ClubDbContext>()
            .UseNpgsql(_connectionString).Options);

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateContext();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class SeedApplicationFactory(string connectionString, SaveChangesInterceptor? interceptor)
        : ApiApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(new SeedClock());
                if (interceptor != null)
                {
                    services.AddDbContext<ClubDbContext>(options => options.AddInterceptors(interceptor));
                }
            });
        }
    }

    private sealed class SeedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(LegacySeedBaseline.Now);
    }

    private sealed class FailFinalSeedSave : SaveChangesInterceptor
    {
        internal const string ErrorMessage = "Injected failure before saving seed enrollments.";
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (++_saves == 3)
            {
                throw new InvalidOperationException(ErrorMessage);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
