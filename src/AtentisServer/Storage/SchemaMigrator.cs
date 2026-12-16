using System.Reflection;
using Npgsql;

namespace AtentisServer.Storage;

/// <summary>Набор миграций: для базы сырых данных или для базы торговли со счёта.</summary>
public sealed record MigrationSet(string Name, string ResourceMarker, string MigrationsTable, string? CreateSchema)
{
    /// <summary>База «atentis»: схема atentis (котировки, состояние сборщика).</summary>
    public static readonly MigrationSet Raw = new("raw", ".Raw.", "atentis.schema_migrations", "atentis");

    /// <summary>База «analytics»: таблицы в схеме public (atentis_trade_micex, atentis_trade_forts, ...).</summary>
    public static readonly MigrationSet Analytics = new("analytics", ".Analytics.", "public.atentis_schema_migrations", null);
}

/// <summary>
/// Минимальный мигратор: применяет встроенные SQL-файлы Storage/Sql/{Raw|Analytics}/NNN_name.sql по порядку,
/// один раз, под advisory-lock (безопасно при случайном параллельном запуске двух экземпляров).
/// </summary>
public sealed class SchemaMigrator
{
    private const long AdvisoryLockKey = 0x41544E54_4953; // "ATNTIS"

    private readonly ILogger<SchemaMigrator> _log;

    public SchemaMigrator(ILogger<SchemaMigrator> log) => _log = log;

    public async Task MigrateAsync(NpgsqlDataSourceProvider provider, MigrationSet set, CancellationToken ct)
    {
        await using var conn = await provider.Require().OpenConnectionAsync(ct);
        await Exec(conn, "SELECT pg_advisory_lock(@k)", ct, ("k", AdvisoryLockKey));
        try
        {
            if (set.CreateSchema is not null) await Exec(conn, $"CREATE SCHEMA IF NOT EXISTS {set.CreateSchema}", ct);
            await Exec(conn, $"""
                CREATE TABLE IF NOT EXISTS {set.MigrationsTable} (
                    version int PRIMARY KEY, name text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())
                """, ct);

            var applied = new HashSet<int>();
            await using (var cmd = new NpgsqlCommand($"SELECT version FROM {set.MigrationsTable}", conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) applied.Add(r.GetInt32(0));

            foreach (var (version, name, sql) in LoadScripts(set))
            {
                if (applied.Contains(version)) continue;
                _log.LogInformation("Применяю миграцию {Set} {Version}: {Name}", set.Name, version, name);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var cmd = new NpgsqlCommand(sql, conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
                await using (var cmd = new NpgsqlCommand(
                    $"INSERT INTO {set.MigrationsTable} (version, name) VALUES (@v, @n)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("v", version);
                    cmd.Parameters.AddWithValue("n", name);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
        }
        finally
        {
            await Exec(conn, "SELECT pg_advisory_unlock(@k)", CancellationToken.None, ("k", AdvisoryLockKey));
        }
    }

    internal static IEnumerable<(int Version, string Name, string Sql)> LoadScripts(MigrationSet set)
    {
        var asm = typeof(SchemaMigrator).Assembly;
        foreach (var res in asm.GetManifestResourceNames()
                     .Where(n => n.EndsWith(".sql") && n.Contains(set.ResourceMarker, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            var file = res[..^4].Split('.').Last();            // 001_init
            var us = file.IndexOf('_');
            if (us <= 0 || !int.TryParse(file[..us], out var version))
                throw new InvalidOperationException($"Некорректное имя файла миграции: {res}");
            using var s = asm.GetManifestResourceStream(res)!;
            using var rd = new StreamReader(s);
            yield return (version, file[(us + 1)..], rd.ReadToEnd());
        }
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct, params (string, object)[] ps)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
