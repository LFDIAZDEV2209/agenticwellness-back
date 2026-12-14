using System.Text.Json;
using CoppAddresd.Application.Features.Agents.Vita;
using StackExchange.Redis;

namespace CoppAddresd.Infrastructure.Cache;

/// <summary>Un único valor protegido por sesión en Valkey. Sin fallback local entre réplicas.</summary>
public sealed class VitaPilotStore(IConnectionMultiplexer connection, Func<string, string> protect,
    Func<string, string> unprotect) : IPilotStore
{
    private static RedisKey Key(string key) => $"vita:pilot:v1:{key}";
    private static RedisChannel Events(string key) => RedisChannel.Literal($"vita:pilot:events:{key}");

    /// <summary>Suscribir antes de releer evita perder la publicación entre ambas operaciones.</summary>
    public async Task WaitAsync(string key, long revision, CancellationToken ct)
    {
        var subscriber = connection.GetSubscriber();
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Events(key);
        void Signal(RedisChannel _, RedisValue value) => wake.TrySetResult();
        await subscriber.SubscribeAsync(channel, Signal);
        try
        {
            var current = await ReadAsync(key, ct);
            if (current?.Revision != revision) return;
            await Task.WhenAny(wake.Task, Task.Delay(TimeSpan.FromSeconds(20), ct));
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            await subscriber.UnsubscribeAsync(channel, Signal);
        }
    }

    public async Task<PilotFrame?> ReadAsync(string key, CancellationToken ct)
    {
        var value = await connection.GetDatabase().StringGetAsync(Key(key)).WaitAsync(ct);
        return value.IsNull ? null : JsonSerializer.Deserialize<PilotFrame>(unprotect(value.ToString()));
    }

    public async Task<bool> ReplaceAsync(string key, PilotFrame? previous, PilotFrame next, CancellationToken ct)
    {
        var db = connection.GetDatabase();
        var current = await db.StringGetAsync(Key(key)).WaitAsync(ct);
        if (current.IsNull != (previous is null)) return false;
        if (previous is not null &&
            JsonSerializer.Deserialize<PilotFrame>(unprotect(current.ToString()))?.Revision != previous.Revision)
            return false;
        var transaction = db.CreateTransaction();
        transaction.AddCondition(current.IsNull ? Condition.KeyNotExists(Key(key)) : Condition.StringEqual(Key(key), current));
        var write = transaction.StringSetAsync(Key(key), protect(JsonSerializer.Serialize(next)), TimeSpan.FromMinutes(5));
        var signal = transaction.PublishAsync(Events(key), next.Revision);
        if (!await transaction.ExecuteAsync().WaitAsync(ct)) return false;
        await signal.WaitAsync(ct);
        return await write.WaitAsync(ct);
    }
}
