namespace AtentisServer.Storage;

/// <summary>
/// Две базы данных на одном или разных серверах:
///   Raw       - «atentis»:   сырые рыночные данные (котировки) и состояние сборщика;
///   Analytics - «analytics»: данные торговли со счёта (сделки atentis_trade_micex / atentis_trade_forts, история заявок и позиций).
/// Если строка подключения Analytics не задана, данные торговли пишутся в ту же базу, что и сырые (обратная совместимость).
/// </summary>
public sealed class DataSources : IDisposable
{
    public DataSources(IConfiguration? configuration, ILoggerFactory? loggers = null)
    {
        Raw = new NpgsqlDataSourceProvider(configuration, loggers?.CreateLogger<NpgsqlDataSourceProvider>(), "Postgres");
        Analytics = new NpgsqlDataSourceProvider(configuration, loggers?.CreateLogger<NpgsqlDataSourceProvider>(), "Analytics");
    }

    /// <summary>Для тестов: строки подключения напрямую.</summary>
    public DataSources(string? rawConnectionString, string? analyticsConnectionString = null)
    {
        Raw = new NpgsqlDataSourceProvider(rawConnectionString);
        Analytics = new NpgsqlDataSourceProvider(analyticsConnectionString);
    }

    public NpgsqlDataSourceProvider Raw { get; }
    public NpgsqlDataSourceProvider Analytics { get; }

    /// <summary>База данных торговли со счёта: отдельная, если настроена, иначе та же, что и сырые данные.</summary>
    public NpgsqlDataSourceProvider AnalyticsOrRaw => Analytics.IsConfigured ? Analytics : Raw;

    public bool IsConfigured => Raw.IsConfigured;

    /// <summary>Меняется при любом изменении параметров любой из баз - тогда схему нужно проверить заново.</summary>
    public long Generation => Raw.Generation + Analytics.Generation * 1_000_003L;

    public void Dispose()
    {
        Raw.Dispose();
        Analytics.Dispose();
    }
}
