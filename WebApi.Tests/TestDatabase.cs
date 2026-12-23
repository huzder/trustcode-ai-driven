using StackExchange.Redis;

namespace WebApi.Tests;

[TestClass]
public static class TestDatabase
{
    private const string DefaultServerConnectionString =
        "Host=localhost;Port=5433;Database=postgres;Username=club;Password=club";

    private const string DefaultRedisConnectionString = "localhost:6380,defaultDatabase=1";

    private static readonly string ServerConnectionString =
        Environment.GetEnvironmentVariable("TEST_POSTGRES") ?? DefaultServerConnectionString;

    private static PostgresRunDatabase? _database;

    public static string PostgresConnectionString { get; private set; } = null!;

    public static string RedisConnectionString { get; private set; } = null!;

    [AssemblyInitialize]
    public static async Task InitializeAsync(TestContext testContext)
    {
        RedisConnectionString =
            Environment.GetEnvironmentVariable("TEST_REDIS") ?? DefaultRedisConnectionString;

        _database = await CreateRunAsync();
        PostgresConnectionString = _database.ConnectionString;

        await FlushCacheAsync();
    }

    private static async Task FlushCacheAsync()
    {
        var options = ConfigurationOptions.Parse(RedisConnectionString);
        options.AllowAdmin = true;

        using var connection = await ConnectionMultiplexer.ConnectAsync(options);

        foreach (var endpoint in connection.GetEndPoints())
        {
            await connection.GetServer(endpoint).FlushDatabaseAsync(options.DefaultDatabase ?? 0);
        }
    }

    internal static Task<PostgresRunDatabase> CreateRunAsync() =>
        PostgresRunDatabase.CreateAsync(ServerConnectionString);

    [AssemblyCleanup]
    public static async Task CleanupAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }
}
