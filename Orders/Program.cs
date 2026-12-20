using Market;

var builder = WebApplication.CreateBuilder(args);
var store = new Store(builder.Configuration["DB_PATH"] ?? "orders.db", """
    CREATE TABLE IF NOT EXISTS orders(
        id TEXT PRIMARY KEY,
        user_id INTEGER NOT NULL,
        cents INTEGER NOT NULL CHECK(cents > 0),
        description TEXT NOT NULL,
        status TEXT NOT NULL DEFAULT 'NEW' CHECK(status IN ('NEW','FINISHED','CANCELLED')),
        reason TEXT
    );
    CREATE INDEX IF NOT EXISTS by_user ON orders(user_id);
    """);
builder.Services.Register<PaymentResult>(store, Messaging.Results, Messaging.Requests, ApplyResult);
var app = builder.Build();
app.MapGet("/health", () => Results.Ok());
var orders = app.MapGroup("/api/orders");

orders.MapPost("/", (long user_id, CreateOrder body) =>
{
    if (user_id <= 0 || !Money.Valid(body.Amount) ||
        string.IsNullOrWhiteSpace(body.Description) || body.Description.Length > 500)
        return Results.BadRequest();

    var id = Guid.NewGuid();
    var cents = Money.Cents(body.Amount);
    var description = body.Description.Trim();
    store.Write(tx =>
    {
        using var insert = tx.Sql("""
            INSERT INTO orders(id,user_id,cents,description) VALUES ($id,$user,$amount,$description)
            """, ("$id", id), ("$user", user_id), ("$amount", cents), ("$description", description));
        insert.ExecuteNonQuery();
        tx.Enqueue(new PaymentRequest(id, user_id, cents));
        return id;
    });
    return Results.Created($"/api/orders/{id}?user_id={user_id}",
        new Order(id, user_id, body.Amount, description, "NEW", null));
});

orders.MapGet("/", (long user_id) =>
{
    if (user_id <= 0) return Results.BadRequest();
    return Results.Ok(Read(user_id, null));
});

orders.MapGet("/{id:guid}", (long user_id, Guid id) =>
{
    if (user_id <= 0) return Results.BadRequest();
    var order = Read(user_id, id).SingleOrDefault();
    return order == null ? Results.NotFound() : Results.Ok(order);
});
app.Run();

List<Order> Read(long user, Guid? id)
{
    using var db = store.Open();
    using var query = db.Sql("""
        SELECT id,user_id,cents,description,status,reason FROM orders
        WHERE user_id=$user AND ($id IS NULL OR id=$id) ORDER BY rowid DESC
        """, ("$user", user), ("$id", id));
    using var row = query.ExecuteReader();
    var result = new List<Order>();
    while (row.Read())
        result.Add(new Order(row.GetGuid(0), row.GetInt64(1), row.GetInt64(2) / 100m,
            row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5)));
    return result;
}

void ApplyResult(PaymentResult result)
{
    if (result.OrderId == Guid.Empty || result.Paid != (result.Reason == null))
        throw new System.Text.Json.JsonException("Invalid payment result");
    using var db = store.Open();
    using var update = db.Sql("""
        UPDATE orders SET status=$status, reason=$reason WHERE id=$id AND status='NEW'
        """, ("$status", result.Paid ? "FINISHED" : "CANCELLED"),
        ("$reason", result.Reason), ("$id", result.OrderId));
    update.ExecuteNonQuery();
}

record CreateOrder(decimal Amount, string? Description);
record Order(Guid Id, [property: System.Text.Json.Serialization.JsonPropertyName("user_id")] long UserId, decimal Amount, string Description, string Status, string? Reason);
