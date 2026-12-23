using Npgsql;

namespace WebApi.Tests;

// решение: Выделение базы использует один механизм для сборки и проверки двух одновременных прогонов.
// решение: Redis и запуск Docker не входят в область этой фикстуры: дополнительные базы не сбрасывают общий кэш.
internal sealed class PostgresRunDatabase : IAsyncDisposable
{
    private readonly string _serverConnectionString;
    private readonly string _name;

    private PostgresRunDatabase(string serverConnectionString)
    {
        _serverConnectionString = serverConnectionString;
        _name = $"club_tests_{Guid.NewGuid():N}";
        ConnectionString = new NpgsqlConnectionStringBuilder(serverConnectionString)
        {
            Database = _name
        }.ConnectionString;
    }

    public string ConnectionString { get; }

    public static async Task<PostgresRunDatabase> CreateAsync(string serverConnectionString)
    {
        var database = new PostgresRunDatabase(serverConnectionString);
        await database.ExecuteOnServerAsync($"CREATE DATABASE \"{database._name}\"");
        return database;
    }

    public async ValueTask DisposeAsync()
    {
        await using var databaseConnection = new NpgsqlConnection(ConnectionString);
        NpgsqlConnection.ClearPool(databaseConnection);
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
    }

    private async Task ExecuteOnServerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_serverConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
