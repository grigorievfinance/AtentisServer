using AtentisServer.Contracts;
using AtentisServer.Storage;
using Npgsql;

namespace AtentisServer.Control;

public interface IDatabaseTester
{
    Task<(bool Ok, string Message)> TestAsync(DatabaseSettingsDto db, string? existingConnectionString, CancellationToken ct);
}

/// <summary>Проверка подключения к PostgreSQL из «Панели управления» (кнопка «Проверить»).</summary>
public sealed class DatabaseTester : IDatabaseTester
{
    public async Task<(bool Ok, string Message)> TestAsync(DatabaseSettingsDto db, string? existingConnectionString, CancellationToken ct)
    {
        var errors = SettingsValidator.ValidateDatabase(db);
        if (errors.Count > 0) return (false, string.Join(" ", errors));

        var primary = LocalSettingsStore.BuildConnectionString(db, existingConnectionString);
        var checks = new List<(string Role, string Cs)> { ("сырых данных", primary) };
        if (!string.IsNullOrWhiteSpace(db.AnalyticsDatabase))
            checks.Add(("торговли", LocalSettingsStore.BuildAnalyticsConnectionString(primary, db.AnalyticsDatabase)));

        var notes = new List<string>();
        foreach (var (role, connectionString) in checks)
        {
            try
            {
                var cs = new NpgsqlConnectionStringBuilder(connectionString)
                {
                    Timeout = 8,
                    CommandTimeout = 8,
                    ApplicationName = "AtentisServer (проверка)",
                    Pooling = false
                }.ConnectionString;
                var dbName = new NpgsqlConnectionStringBuilder(cs).Database;

                await using var conn = new NpgsqlConnection(cs);
                await conn.OpenAsync(ct);

                await using var cmd = new NpgsqlCommand(
                    "SELECT has_database_privilege(current_user, current_database(), 'CREATE'), " +
                    "EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = 'atentis'), " +
                    "to_regclass('public.atentis_trade_micex') IS NOT NULL", conn);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                var canCreate = r.GetBoolean(0);
                var rawReady = r.GetBoolean(1);
                var tradeReady = r.GetBoolean(2);
                var ready = role == "торговли" ? tradeReady : rawReady;
                if (!canCreate && !ready)
                    return (false, $"База {role} «{dbName}»: подключение есть, но у пользователя нет права создавать таблицы. Попросите администратора выдать право (см. инструкцию).");
                notes.Add($"база {role} «{dbName}»: " + (ready ? "подключение успешно, таблицы уже созданы" : "подключение успешно, таблицы будут созданы автоматически"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return (false, $"База {role}: " + DbErrorTranslator.Translate(ex));
            }
        }
        return (true, "Подключение успешно. " + string.Join("; ", notes) + ".");
    }
}
