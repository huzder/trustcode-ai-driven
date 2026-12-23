using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace WebApi.Classes;

public sealed record ScheduleCursor(DateTime From, DateTime To, long? RoomId, int Limit, int ScanPosition);

public sealed class ScheduleContinuationTokens(IDataProtectionProvider provider)
{
    // решение: Изолируем формат токена отдельным назначением Data Protection, не добавляя хранилище токенов.
    private readonly IDataProtector _protector = provider.CreateProtector("WebApi.Schedule.Continuation.v1");
    private static readonly JsonSerializerOptions PayloadOptions = new() { RespectRequiredConstructorParameters = true };

    public string Write(ScheduleCursor cursor) => _protector.Protect(JsonSerializer.Serialize(cursor, PayloadOptions));

    public ScheduleCursor? Read(string token)
    {
        try
        {
            var cursor = JsonSerializer.Deserialize<ScheduleCursor>(_protector.Unprotect(token), PayloadOptions);
            return cursor is { Limit: >= 1 and <= 100, ScanPosition: >= 0 }
                && cursor.From.Kind == DateTimeKind.Utc && cursor.To.Kind == DateTimeKind.Utc && cursor.From < cursor.To
                ? cursor : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
