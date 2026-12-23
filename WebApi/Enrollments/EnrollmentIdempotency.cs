using System.Text.Json;
using DataAccessLayer.UnitOfWork;
using StackExchange.Redis;

namespace WebApi.Enrollments;

public sealed class EnrollmentIdempotency(IConnectionMultiplexer redis)
{
    public const string EnrollmentEndpoint = "POST:/enrollments";
    public const string WaitlistEndpoint = "POST:/enrollments/waitlist";

    public async Task<TResult> ExecuteAsync<TResult, TReceipt>(string endpoint, long userId, string header,
        long classId, int seats, Func<CancellationToken, Task<TResult>> apply,
        Func<TResult, TReceipt?> getReceipt, Func<TReceipt?, string?, TResult> reply, CancellationToken ct)
        where TReceipt : class
    {
        var key = FormattableString.Invariant($"idempotency:{endpoint}:{userId}:{header}");
        var cache = redis.GetDatabase();
        var pending = new Replay<TReceipt>(classId, seats, null);
        var pendingValue = JsonSerializer.Serialize(pending);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var stored = await cache.StringGetAsync(key);
            if (!stored.IsNull)
            {
                // решение: Равенство определяется разобранными полями. Успешный повтор, включая очередь, получает исходный снимок.
                var saved = JsonSerializer.Deserialize<Replay<TReceipt>>(stored.ToString())!;
                if (saved.ClassId != classId || saved.Seats != seats)
                {
                    return reply(null, "idempotency-body-mismatch");
                }

                if (saved.Receipt is { } receipt)
                {
                    return reply(receipt, null);
                }

                if (saved.Reason is { } reason)
                {
                    return reply(null, reason);
                }

                if (saved.Indeterminate)
                {
                    return reply(null, "idempotency-unavailable");
                }

                if (!saved.Retryable)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
                    continue;
                }

                // решение: После отказа обычную запись с тем же телом можно перепроверить;
                // условная замена оставляет право записи только одному повтору.
                var reservation = cache.CreateTransaction();
                reservation.AddCondition(Condition.StringEqual(key, stored));
                var reset = reservation.StringSetAsync(key, pendingValue);
                if (!await reservation.ExecuteAsync())
                {
                    continue;
                }

                await reset;
            }
            // решение: Не даём резерву истечь во время записи; после резерва отключение клиента не прерывает сохранение результата.
            else if (!await cache.StringSetAsync(key, pendingValue, when: When.NotExists))
            {
                continue;
            }

            TResult result;
            try
            {
                result = await apply(CancellationToken.None);
            }
            catch
            {
                try
                {
                    await cache.StringSetAsync(key, JsonSerializer.Serialize(pending with { Indeterminate = true }));
                }
                catch (RedisException)
                {
                    // решение: Если статус неизвестен, не снимаем резерв и не разрешаем ещё одну запись.
                }

                throw;
            }

            if (getReceipt(result) is { } created)
            {
                await cache.StringSetAsync(key, JsonSerializer.Serialize(pending with { Receipt = created }));
            }
            else if (endpoint == WaitlistEndpoint && result is WaitlistWriteResult { Reason: { } reason })
            {
                // решение: Очередь воспроизводит исходный бизнес-отказ, как и исходную квитанцию.
                await cache.StringSetAsync(key, JsonSerializer.Serialize(pending with { Reason = reason }));
            }
            else
            {
                await cache.StringSetAsync(key, JsonSerializer.Serialize(pending with { Retryable = true }));
            }

            return result;
        }
    }

    private sealed record Replay<T>(long ClassId, int Seats, T? Receipt, bool Indeterminate = false,
        string? Reason = null, bool Retryable = false) where T : class;
}
