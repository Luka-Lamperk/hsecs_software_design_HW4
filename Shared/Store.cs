using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Market;

public record PaymentRequest(Guid OrderId, long UserId, long Cents);
public record PaymentResult(Guid OrderId, bool Paid, string? Reason);

public static class Money
{
    public static bool Valid(decimal amount) =>
        amount is > 0 and <= 1_000_000_000m && decimal.Round(amount, 2) == amount;

    public static long Cents(decimal amount) => (long)(amount * 100);
}

public sealed class Store(string path, string schema)
{
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, DefaultTimeout = 15
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Initialize()
    {
        using var db = Open();
        using var command = db.Sql("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                payload TEXT NOT NULL
            );
            """ + schema);
        command.ExecuteNonQuery();
    }

    public T Write<T>(Func<SqliteTransaction, T> work)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var result = work(tx);
        tx.Commit();
        return result;
    }
}

public static class SqlExtensions
{
    public static SqliteCommand SqlCommandFor(SqliteConnection db, string query,
        params (string Key, object? Value)[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = query;
        foreach (var (key, value) in args)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    public static SqliteCommand Sql(this SqliteConnection db, string query,
        params (string, object?)[] args) => SqlCommandFor(db, query, args);

    public static SqliteCommand Sql(this SqliteTransaction tx, string query,
        params (string, object?)[] args)
    {
        var command = tx.Connection!.Sql(query, args);
        command.Transaction = tx;
        return command;
    }

    public static void Enqueue<T>(this SqliteTransaction tx, T message)
    {
        using var insert = tx.Sql("INSERT INTO outbox(payload) VALUES ($body)",
            ("$body", JsonSerializer.Serialize(message)));
        insert.ExecuteNonQuery();
    }
}
