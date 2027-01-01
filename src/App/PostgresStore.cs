using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using TradersPost.Relay;

namespace App;

/// <summary>
/// Keeps the sign-ins in PostgreSQL. To keep them somewhere else, write the five functions of <see cref="IRelayStore"/> for it and give that in Program.cs. Values
/// and claims are in one table. What it gets is encrypted already. The times are those of the database, which all processes share.
/// </summary>
public sealed class PostgresStore : IRelayStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource database;

    private PostgresStore(NpgsqlDataSource database) => this.database = database;

    /// <summary>Opens the database, and makes the table when there is none.</summary>
    /// <param name="address">Such as <c>postgres://user:password@host:5432/name</c>, or a connection string of Npgsql.</param>
    public static async Task<PostgresStore> OpenAsync(string address)
    {
        var store = new PostgresStore(NpgsqlDataSource.Create(ConnectionString(address)));
        try
        {
            await using var connection = await store.database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            // The lock is for processes that start at the same time.
            await using var make = new NpgsqlCommand(
                """
                SELECT pg_advisory_xact_lock(hashtext('traderspost_server'));
                CREATE TABLE IF NOT EXISTS traderspost_server (key text PRIMARY KEY, value bytea, holder text, ends timestamptz NOT NULL);
                CREATE INDEX IF NOT EXISTS traderspost_server_ends ON traderspost_server (ends)
                """,
                connection,
                transaction);
            await make.ExecuteNonQueryAsync();
            await transaction.CommitAsync();

            return store;
        }
        catch
        {
            await store.DisposeAsync();

            throw;
        }
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT value FROM traderspost_server WHERE key = $1 AND ends > now()", key);

        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    public async Task PutAsync(string key, byte[] value, DateTimeOffset ends, CancellationToken cancellationToken)
    {
        await using var old = Command("DELETE FROM traderspost_server WHERE ends < now() - interval '1 minute'");
        await old.ExecuteNonQueryAsync(cancellationToken);
        await using var command = Command(
            """
            INSERT INTO traderspost_server (key, value, ends) VALUES ($1, $2, $3)
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, ends = EXCLUDED.ends
            """,
            key,
            value,
            ends.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = Command("DELETE FROM traderspost_server WHERE key = $1 RETURNING ends > now()", key);

        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    public async Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT key FROM traderspost_server WHERE starts_with(key, $1) AND ends > now()", prefix);
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<string>();
        while (await rows.ReadAsync(cancellationToken))
        {
            keys.Add(rows.GetString(0));
        }

        return keys;
    }

    /// <summary>It is one statement, so that two processes cannot both get the key.</summary>
    public async Task<bool> ClaimAsync(string key, string holder, TimeSpan lasts, CancellationToken cancellationToken)
    {
        await using var command = Command(
            """
            INSERT INTO traderspost_server AS held (key, holder, ends) VALUES ('claim ' || $1, $2, now() + $3)
            ON CONFLICT (key) DO UPDATE SET holder = EXCLUDED.holder, ends = EXCLUDED.ends
            WHERE held.holder = EXCLUDED.holder OR held.ends <= now()
            """,
            key,
            holder,
            lasts);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private NpgsqlCommand Command(string sql, params object[] values)
    {
        var command = database.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    /// <summary>Hosts give an address, and Npgsql wants a connection string.</summary>
    public static string ConnectionString(string address)
    {
        if (!address.StartsWith("postgres://", StringComparison.Ordinal) && !address.StartsWith("postgresql://", StringComparison.Ordinal))
        {
            return address;
        }

        var at = new Uri(address);
        var who = at.UserInfo.Split(':', 2);
        var made = new NpgsqlConnectionStringBuilder
        {
            Host = at.Host.Trim('[', ']'),
            Port = at.Port > 0 ? at.Port : 5432,
            Username = Uri.UnescapeDataString(who[0]),
            Password = who.Length > 1 ? Uri.UnescapeDataString(who[1]) : null,
            Database = Uri.UnescapeDataString(at.AbsolutePath.Trim('/')),
        };
        foreach (var (name, value) in QueryHelpers.ParseQuery(at.Query))
        {
            // Npgsql writes sslmode=verify-full as SslMode=VerifyFull. What it does not have is left out.
            var key = name.Replace("_", "", StringComparison.Ordinal);
            if (made.ContainsKey(key))
            {
                made[key] = key == "sslmode" ? value.ToString().Replace("-", "", StringComparison.Ordinal) : value.ToString();
            }
        }

        return made.ConnectionString;
    }
}
