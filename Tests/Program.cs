using System.Net.Http.Json;
using System.Text.Json;
using StackExchange.Redis;

using var http = new HttpClient {
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("API") ?? "http://localhost:8080/")
};
var user = Random.Shared.NextInt64(1000000, 1_000_000_000_000);
Console.WriteLine($"Running for user {user}");

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

async Task<JsonElement> Send(string path, int expected, object? body = null,
    bool post = false, long? owner = null)
{
    var url = $"api/{path}?user_id={owner ?? user}";
    using var response = body != null ? await http.PostAsJsonAsync(url, body)
        : post ? await http.PostAsync(url, null) : await http.GetAsync(url);
    string raw = await response.Content.ReadAsStringAsync();
    Check((int)response.StatusCode == expected, $"{url}: {response.StatusCode} {raw}");
    return expected >= 400 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
}

async Task<Guid> Order(decimal amount, long? owner = null)
{
    var order = await Send("orders", 201, new { amount, description = "Блокнот" }, owner: owner);
    Check(order.GetProperty("status").GetString() == "NEW", "Initial status");
    Check(order.GetProperty("user_id").GetInt64() == (owner ?? user), "Owner");
    return order.GetProperty("id").GetGuid();
}

async Task<JsonElement> Final(Guid id, long? owner = null)
{
    for (int i = 0; i < 150; i++)
    {
        var order = await Send($"orders/{id}", 200, owner: owner);
        if (order.GetProperty("status").GetString() != "NEW") return order;
        await Task.Delay(100);
    }
    throw new TimeoutException(id.ToString());
}

async Task Balance(decimal expected)
{
    var value = (await Send("accounts/balance", 200)).GetProperty("balance").GetDecimal();
    Check(value == expected, $"Expected {expected}, got {value}");
}

for (int retry = 0; ; retry++)
{
    try
    {
        await Send("orders", 200);
        await Send("accounts/balance", 404);
        break;
    }
    catch when (retry < 30) { await Task.Delay(500); }
}
var absent = await Final(await Order(1, user + 1), user + 1);
Check(absent.GetProperty("reason").GetString() == "AccountNotFound", "Missing account");
await Send("accounts", 201, post: true);
await Send("accounts", 409, post: true);
await Send("accounts/deposit", 400, new { amount = -1 });
await Send("orders", 400, new { amount = 1.001m, description = "test" });
await Balance(0);
Console.WriteLine("PASS account creation, validation, missing account");

await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
    Send("accounts/deposit", 200, new { amount = 5.01m })));
await Balance(100.20m);
var ids = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => Order(10)));
await Send($"orders/{ids[0]}", 404, owner: user + 1);
var completed = await Task.WhenAll(ids.Select(id => Final(id)));
var paid = completed.Where(x => x.GetProperty("status").GetString() == "FINISHED").ToList();
Check(paid.Count == 10 && completed.Count(x => x.GetProperty("status").GetString() == "CANCELLED"
    && x.GetProperty("reason").GetString() == "InsufficientFunds") == 5, "Payment outcomes");
Check((await Send("orders", 200)).GetArrayLength() == 15, "Orders list");
await Balance(.20m);
Console.WriteLine("PASS concurrent deposits and orders, ownership, exact balance");

await Send("accounts/deposit", 200, new { amount = 100 });
using var connection = await ConnectionMultiplexer.ConnectAsync(
    Environment.GetEnvironmentVariable("REDIS") ?? "localhost:6379");
var broker = connection.GetDatabase();
var duplicate = JsonSerializer.Serialize(new {
    OrderId = paid.First().GetProperty("id").GetGuid(), UserId = user, Cents = 1000
});
for (int i = 0; i < 5; i++)
    await broker.StreamAddAsync("payment.requests", "body", duplicate);
// The next request follows all duplicates in the same stream.
Check((await Final(await Order(.20m))).GetProperty("status").GetString() == "FINISHED", "Barrier");
await Balance(100);
Console.WriteLine("PASS five replays of a paid order with sufficient funds");
