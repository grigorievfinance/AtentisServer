using AtentisServer.Configuration;
using Microsoft.Extensions.Options;

namespace AtentisServer.Storage;

/// <summary>Готовность баз данных для сборщика: настроены ли, актуальна ли схема в каждой из них.</summary>
public interface IDatabaseGate
{
    bool IsConfigured { get; }

    /// <summary>Увеличивается при смене параметров подключения - тогда схему нужно проверить заново.</summary>
    long Generation { get; }

    Task EnsureReadyAsync(CancellationToken ct);
}

public sealed class PostgresDatabaseGate : IDatabaseGate
{
    private readonly DataSources _sources;
    private readonly SchemaMigrator _migrator;
    private readonly IDataStore _store;
    private readonly DatabaseOptions _options;

    public PostgresDatabaseGate(DataSources sources, SchemaMigrator migrator, IDataStore store, IOptions<DatabaseOptions> options)
    {
        _sources = sources;
        _migrator = migrator;
        _store = store;
        _options = options.Value;
    }

    public bool IsConfigured => _sources.IsConfigured;
    public long Generation => _sources.Generation;

    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        // 1. База сырых рыночных данных («atentis»)
        await Step(_sources.Raw, "сырых данных", async () =>
        {
            if (_options.AutoMigrate) await _migrator.MigrateAsync(_sources.Raw, MigrationSet.Raw, ct);
            else await Ping(_sources.Raw, ct);
        });

        // 2. База данных торговли со счёта («analytics»; если не задана отдельно - та же база)
        var analytics = _sources.AnalyticsOrRaw;
        await Step(analytics, "торговли", async () =>
        {
            if (_options.AutoMigrate) await _migrator.MigrateAsync(analytics, MigrationSet.Analytics, ct);
            else await Ping(analytics, ct);
        });

        // 3. В таблицах сделок есть все нужные колонки (в том числе если таблицы созданы вручную раньше)
        await Step(analytics, "торговли", () => _store.VerifySchemaAsync(ct));
    }

    private static async Task Ping(NpgsqlDataSourceProvider provider, CancellationToken ct)
    {
        await using var cmd = provider.Require().CreateCommand("SELECT 1");
        await cmd.ExecuteScalarAsync(ct);
    }

    /// <summary>Любую ошибку превращает в сообщение с названием базы: «База «analytics»: PostgreSQL отклонил пароль».</summary>
    private static async Task Step(NpgsqlDataSourceProvider provider, string role, Func<Task> action)
    {
        try { await action(); }
        catch (DatabaseSetupException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var name = provider.DatabaseName;
            throw new DatabaseSetupException($"База {role} «{name}»: {DbErrorTranslator.Translate(ex)}", ex);
        }
    }
}
