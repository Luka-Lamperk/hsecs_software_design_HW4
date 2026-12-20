using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Market;

public static class Messaging
{
    public const string Requests = "payment.requests";
    public const string Results = "payment.results";

    public static void Register<T>(this IServiceCollection services, Store store,
        string input, string output, Action<T> handle)
    {
        store.Initialize();
        services.AddSingleton<IConnectionMultiplexer>(_ =>
            ConnectionMultiplexer.Connect((Environment.GetEnvironmentVariable("REDIS") ??
                "localhost:6379") + ",abortConnect=false,connectRetry=1,connectTimeout=1500"));
        services.AddHostedService(sp => new Publisher(store,
            sp.GetRequiredService<IConnectionMultiplexer>().GetDatabase(), output,
            sp.GetRequiredService<ILogger<Publisher>>()));
        services.AddHostedService(sp => new Consumer<T>(
            sp.GetRequiredService<IConnectionMultiplexer>().GetDatabase(), input, handle,
            sp.GetRequiredService<ILogger<Consumer<T>>>()));
    }
}

internal abstract class Worker(ILogger logger) : BackgroundService
{
    protected ILogger Log { get; } = logger;
    protected abstract Task<bool> Step();

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!await Step()) await Task.Delay(100, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Log.LogWarning(ex, "Retrying after 1 second");
                await Task.Delay(1000, token);
            }
        }
    }
}

internal sealed class Publisher(Store store, IDatabase broker, string stream, ILogger logger)
    : Worker(logger)
{
    protected override async Task<bool> Step()
    {
        long id;
        string body;
        using (var db = store.Open())
        using (var query = db.Sql("SELECT id,payload FROM outbox ORDER BY id LIMIT 1"))
        using (var row = query.ExecuteReader())
        {
            if (!row.Read()) return false;
            id = row.GetInt64(0);
            body = row.GetString(1);
        }

        // No database locks during network I/O. A crash here can duplicate a message.
        await broker.StreamAddAsync(stream, "body", body);
        store.Write(tx =>
        {
            using var delete = tx.Sql("DELETE FROM outbox WHERE id=$id", ("$id", id));
            return delete.ExecuteNonQuery();
        });
        return true;
    }
}

internal sealed class Consumer<T>(IDatabase broker, string stream, Action<T> handle,
    ILogger logger) : Worker(logger)
{
    private const string Group = "market";
    private readonly string name = Guid.NewGuid().ToString("N");
    private bool ready;
    private RedisValue cursor = "0-0";
    private DateTime nextRecovery;

    protected override async Task<bool> Step()
    {
        if (!ready)
        {
            try { await broker.StreamCreateConsumerGroupAsync(stream, Group, "0-0", true); }
            catch (RedisServerException e) when (e.Message.Contains("BUSYGROUP")) { }
            ready = true;
        }

        try
        {
            if (DateTime.UtcNow >= nextRecovery)
            {
                var pending = await broker.StreamAutoClaimAsync(stream, Group, name, 5000, cursor, 32);
                cursor = pending.NextStartId;
                nextRecovery = DateTime.UtcNow.AddSeconds(1);
                await Process(pending.ClaimedEntries);
            }
            var batch = await broker.StreamReadGroupAsync(stream, Group, name, ">", 32);
            await Process(batch);
            return batch.Length > 0;
        }
        catch (RedisServerException e) when (e.Message.Contains("NOGROUP"))
        {
            ready = false;
            throw;
        }
    }

    private async Task Process(StreamEntry[] entries)
    {
        foreach (var entry in entries)
        {
            var body = entry["body"].ToString();
            try
            {
                var message = JsonSerializer.Deserialize<T>(body)
                    ?? throw new JsonException("Empty message");
                handle(message); // Returns only after local commit.
            }
            catch (JsonException ex)
            {
                Log.LogError(ex, "Invalid message {Id}", entry.Id);
                await broker.StreamAddAsync(stream + ".invalid", "body", body);
            }
            await broker.StreamAcknowledgeAsync(stream, Group, entry.Id);
        }
    }
}
