using Market;

var builder = WebApplication.CreateBuilder(args);
var store = new Store(builder.Configuration["DB_PATH"] ?? "payments.db", """
    CREATE TABLE IF NOT EXISTS accounts(
        user_id INTEGER PRIMARY KEY,
        cents INTEGER NOT NULL DEFAULT 0 CHECK(typeof(cents)='integer' AND cents >= 0)
    );
    CREATE TABLE IF NOT EXISTS inbox(
        order_id TEXT PRIMARY KEY,
        user_id INTEGER NOT NULL,
        cents INTEGER NOT NULL,
        outcome TEXT NOT NULL DEFAULT 'Paid'
    );
    """);
builder.Services.Register<PaymentRequest>(store, Messaging.Requests, Messaging.Results, Charge);
var app = builder.Build();
app.MapGet("/health", () => Results.Ok());
var accounts = app.MapGroup("/api/accounts");

accounts.MapPost("/", (long user_id) =>
{
    if (user_id <= 0) return Results.BadRequest();
    using var db = store.Open();
    using var create = db.Sql("""
        INSERT INTO accounts(user_id) VALUES ($user) ON CONFLICT(user_id) DO NOTHING
        """, ("$user", user_id));
    if (create.ExecuteNonQuery() == 0) return Results.Conflict("Account already exists");
    return Results.Created($"/api/accounts/balance?user_id={user_id}", new { user_id, balance = 0 });
});

accounts.MapGet("/balance", (long user_id) =>
{
    if (user_id <= 0) return Results.BadRequest();
    using var db = store.Open();
    using var read = db.Sql("SELECT cents FROM accounts WHERE user_id=$user", ("$user", user_id));
    if (read.ExecuteScalar() is not long cents) return Results.NotFound();
    return Results.Ok(new { user_id, balance = cents / 100m });
});

accounts.MapPost("/deposit", (long user_id, Deposit body) =>
{
    if (user_id <= 0 || !Money.Valid(body.Amount)) return Results.BadRequest();
    var amount = Money.Cents(body.Amount);
    return store.Write<IResult>(tx =>
    {
        using var update = tx.Sql("""
            UPDATE accounts SET cents=cents+$amount
            WHERE user_id=$user AND cents <= $limit RETURNING cents
            """, ("$amount", amount), ("$user", user_id), ("$limit", long.MaxValue - amount));
        if (update.ExecuteScalar() is long cents)
            return Results.Ok(new { user_id, balance = cents / 100m });
        return Exists(tx, user_id) ? Results.Conflict("Balance limit") : Results.NotFound();
    });
});
app.Run();

static bool Exists(Microsoft.Data.Sqlite.SqliteTransaction tx, long user)
{
    using var query = tx.Sql("SELECT 1 FROM accounts WHERE user_id=$id", ("$id", user));
    return query.ExecuteScalar() != null;
}

void Charge(PaymentRequest request)
{
    var (id, user, cents) = request;
    if (id == Guid.Empty || user <= 0 || cents <= 0)
        throw new System.Text.Json.JsonException("Invalid payment request");

    store.Write(tx =>
    {
        // The unique business key also covers duplicates with different stream IDs.
        using var claim = tx.Sql("""
            INSERT INTO inbox(order_id,user_id,cents) VALUES($id,$user,$amount)
            ON CONFLICT(order_id) DO NOTHING
            """, ("$id", id), ("$user", user), ("$amount", cents));
        if (claim.ExecuteNonQuery() == 0) return false;

        using var debit = tx.Sql("""
            UPDATE accounts SET cents=cents-$amount WHERE user_id=$user AND cents >= $amount
            """, ("$amount", cents), ("$user", user));
        string? reason = null;
        if (debit.ExecuteNonQuery() == 0)
        {
            reason = Exists(tx, user) ? "InsufficientFunds" : "AccountNotFound";
            using var failure = tx.Sql("UPDATE inbox SET outcome=$reason WHERE order_id=$id",
                ("$reason", reason), ("$id", id));
            failure.ExecuteNonQuery();
        }
        tx.Enqueue(new PaymentResult(id, reason == null, reason));
        return true;
    });
}

record Deposit(decimal Amount);
