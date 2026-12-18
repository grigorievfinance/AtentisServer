using System.Diagnostics;
using AtentisServer.Configuration;
using AtentisServer.Monitoring;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace AtentisServer.Storage;

/// <summary>
/// Запись в PostgreSQL. Используется NpgsqlDataSource (пул соединений, потокобезопасно), а не одно общее подключение.
/// Вставки - пакетные через unnest(), с ON CONFLICT DO NOTHING: никаких SELECT на каждую строку, нет гонок и дублей.
/// Все значения передаются параметрами, SQL строится только из констант.
/// </summary>
public sealed class PostgresStore : IDataStore
{
    private readonly DataSources _sources;
    private readonly int _timeoutSeconds;
    private readonly ILogger<PostgresStore> _log;

    // Какие колонки есть в таблицах сделок (определяется один раз на подключение и перепроверяется при смене настроек).
    private readonly object _schemaGate = new();
    private readonly Dictionary<(long Generation, string Table), HashSet<string>> _tradeColumns = new();

    public PostgresStore(DataSources sources, IOptions<DatabaseOptions> options, ILogger<PostgresStore> log)
    {
        _sources = sources;
        _timeoutSeconds = options.Value.CommandTimeoutSeconds;
        _log = log;
    }

    /// <summary>База сырых рыночных данных («atentis»).</summary>
    private NpgsqlDataSource Raw => _sources.Raw.Require();

    /// <summary>База данных торговли со счёта («analytics»).</summary>
    private NpgsqlDataSource Analytics => _sources.AnalyticsOrRaw.Require();

    // ------------------------------------------------------------------ сделки -> analytics.atentis_trade_micex / atentis_trade_forts

    private async Task<HashSet<string>> TradeColumnsAsync(string table, CancellationToken ct)
    {
        var provider = _sources.AnalyticsOrRaw;
        var key = (provider.Generation, table);
        lock (_schemaGate) if (_tradeColumns.TryGetValue(key, out var cached)) return cached;

        const string sql = "SELECT column_name FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @t";
        await using var cmd = Analytics.CreateCommand(sql);
        cmd.CommandTimeout = _timeoutSeconds;
        cmd.Parameters.AddWithValue("t", table);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) found.Add(r.GetString(0).ToLowerInvariant());
        if (found.Count > 0) lock (_schemaGate) _tradeColumns[key] = found;   // отсутствующую таблицу не запоминаем: её могут создать позже
        return found;
    }

    /// <summary>Забыть известные колонки таблиц сделок (после изменения схемы).</summary>
    public void InvalidateSchemaCache()
    {
        lock (_schemaGate) _tradeColumns.Clear();
    }

    public async Task VerifySchemaAsync(CancellationToken ct)
    {
        var dbName = _sources.AnalyticsOrRaw.DatabaseName;
        lock (_schemaGate) _tradeColumns.Clear();
        foreach (var table in TradeTables.All)
        {
            var columns = await TradeColumnsAsync(table, ct);
            if (columns.Count == 0)
                throw new DatabaseSetupException($"В базе «{dbName}» нет таблицы {table}. Создайте её скриптом из инструкции (deploy\\postgres\\01-create-databases.sql) или включите автоматическое создание таблиц.");
            var missing = TradeTables.LayoutFor(columns).Where(c => c.Required && !columns.Contains(c.Name)).Select(c => $"«{c.Name}» ({c.Description})").ToList();
            if (missing.Count > 0)
                throw new DatabaseSetupException($"В таблице {table} (база «{dbName}») нет колонок: {string.Join(", ", missing)}. Приложение не может записывать в неё сделки.");
        }
    }

    private readonly HashSet<string> _loggedTradeTargets = new();

    public async Task<int> InsertTradesAsync(string slotId, string market, IReadOnlyList<TradeRecord> trades, CancellationToken ct)
    {
        if (trades.Count == 0) return 0;
        var table = TradeTables.TableFor(market);
        var sw = Stopwatch.StartNew();
        try
        {
            var columns = await TradeColumnsAsync(table, ct);
            if (columns.Count == 0)
                throw new DatabaseSetupException($"В базе «{_sources.AnalyticsOrRaw.DatabaseName}» нет таблицы {table}.");
            var (sql, used, hasType) = TradeTables.BuildInsert(table, columns);
            await using var cmd = Analytics.CreateCommand(sql);
            cmd.CommandTimeout = _timeoutSeconds;
            foreach (var c in used)
                cmd.Parameters.Add(new NpgsqlParameter(c.Name, NpgsqlDbType.Array | c.Type) { Value = ToArray(c, trades, slotId) });
            if (hasType) cmd.Parameters.AddWithValue("type", TradeTables.TypeValue(table));
            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            if (_loggedTradeTargets.Add(table + "@" + _sources.AnalyticsOrRaw.DatabaseName))
                _log.LogInformation("Сделки пишутся в базу «{Db}», таблица public.{Table} (колонки: {Cols})", _sources.AnalyticsOrRaw.DatabaseName, table, string.Join(",", used.Select(c => c.Name)));
            AppMetrics.DbWriteSeconds.WithLabels("trades").Observe(sw.Elapsed.TotalSeconds);
            return inserted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppMetrics.DbErrors.WithLabels("trades").Inc();
            lock (_schemaGate) _tradeColumns.Clear();     // возможно, таблицу изменили - колонки определим заново при повторе
            _log.LogError(ex, "Ошибка записи сделок в {Table}: slot={Slot}, rows={Rows}", table, slotId, trades.Count);
            throw;
        }
    }

    private static Array ToArray(TradeTables.Column c, IReadOnlyList<TradeRecord> trades, string slot) => c.Type switch
    {
        NpgsqlDbType.Bigint => trades.Select(t => c.Value(t, slot) is { } v ? Convert.ToInt64(v) : (long?)null).ToArray(),
        NpgsqlDbType.Integer => trades.Select(t => c.Value(t, slot) is { } v ? Convert.ToInt32(v) : (int?)null).ToArray(),
        NpgsqlDbType.Double => trades.Select(t => c.Value(t, slot) is { } v ? Convert.ToDouble(v) : (double?)null).ToArray(),
        NpgsqlDbType.Numeric => trades.Select(t => c.Value(t, slot) is { } v ? Convert.ToDecimal(v) : (decimal?)null).ToArray(),
        NpgsqlDbType.Timestamp or NpgsqlDbType.TimestampTz or NpgsqlDbType.Date =>
            trades.Select(t => c.Value(t, slot) is { } v ? (DateTime?)(DateTime)v : null).ToArray(),
        _ => trades.Select(t => (string?)c.Value(t, slot)).ToArray()
    };

    // ------------------------------------------------------------------ котировки -> atentis (сырые рыночные данные)

    private const string InsertQuotesSql = """
        INSERT INTO atentis.quotes (slot_id, sec_board, sec_code, quote_time, bid, bid_qty, ask, ask_qty, last_price)
        SELECT @slot_id, q.sec_board, q.sec_code, q.quote_time, q.bid, q.bid_qty, q.ask, q.ask_qty, q.last_price
        FROM unnest(@sec_board, @sec_code, @quote_time, @bid, @bid_qty, @ask, @ask_qty, @last_price)
             AS q(sec_board, sec_code, quote_time, bid, bid_qty, ask, ask_qty, last_price)
        """;

    public async Task<int> InsertQuotesAsync(string slotId, IReadOnlyList<QuoteRecord> quotes, CancellationToken ct)
    {
        if (quotes.Count == 0) return 0;
        var sw = Stopwatch.StartNew();
        try
        {
            await using var cmd = Raw.CreateCommand(InsertQuotesSql);
            cmd.CommandTimeout = _timeoutSeconds;
            cmd.Parameters.AddWithValue("slot_id", slotId);
            Arr(cmd, "sec_board", NpgsqlDbType.Text, quotes.Select(q => q.SecBoard).ToArray());
            Arr(cmd, "sec_code", NpgsqlDbType.Text, quotes.Select(q => q.SecCode).ToArray());
            Arr(cmd, "quote_time", NpgsqlDbType.TimestampTz, quotes.Select(q => DateTime.SpecifyKind(q.QuoteTimeUtc, DateTimeKind.Utc)).ToArray());
            Arr(cmd, "bid", NpgsqlDbType.Numeric, quotes.Select(q => q.Bid).ToArray());
            Arr(cmd, "bid_qty", NpgsqlDbType.Numeric, quotes.Select(q => q.BidQty).ToArray());
            Arr(cmd, "ask", NpgsqlDbType.Numeric, quotes.Select(q => q.Ask).ToArray());
            Arr(cmd, "ask_qty", NpgsqlDbType.Numeric, quotes.Select(q => q.AskQty).ToArray());
            Arr(cmd, "last_price", NpgsqlDbType.Numeric, quotes.Select(q => q.Last).ToArray());
            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            AppMetrics.DbWriteSeconds.WithLabels("quotes").Observe(sw.Elapsed.TotalSeconds);
            return inserted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppMetrics.DbErrors.WithLabels("quotes").Inc();
            _log.LogError(ex, "Ошибка записи котировок в БД: slot={Slot}, rows={Rows}", slotId, quotes.Count);
            throw;
        }
    }

    private const string InsertRowsSql = """
        INSERT INTO public.atentis_table_rows (slot_id, table_name, row_key, row_hash, data)
        SELECT @slot_id, @table_name, r.row_key, r.row_hash, r.data::jsonb
        FROM unnest(@row_key, @row_hash, @data) AS r(row_key, row_hash, data)
        ON CONFLICT ON CONSTRAINT atentis_table_rows_uk DO NOTHING
        """;

    public async Task<int> InsertTableRowsAsync(string slotId, string tableName, IReadOnlyList<TableRowRecord> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        var sw = Stopwatch.StartNew();
        try
        {
            await using var cmd = Analytics.CreateCommand(InsertRowsSql);
            cmd.CommandTimeout = _timeoutSeconds;
            cmd.Parameters.AddWithValue("slot_id", slotId);
            cmd.Parameters.AddWithValue("table_name", tableName);
            Arr(cmd, "row_key", NpgsqlDbType.Text, rows.Select(r => r.RowKey).ToArray());
            Arr(cmd, "row_hash", NpgsqlDbType.Text, rows.Select(r => r.RowHash).ToArray());
            Arr(cmd, "data", NpgsqlDbType.Text, rows.Select(r => r.Json).ToArray());
            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            AppMetrics.DbWriteSeconds.WithLabels("table_rows").Observe(sw.Elapsed.TotalSeconds);
            return inserted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppMetrics.DbErrors.WithLabels("table_rows").Inc();
            _log.LogError(ex, "Ошибка записи строк таблицы {Table} в БД: slot={Slot}, rows={Rows}", tableName, slotId, rows.Count);
            throw;
        }
    }

    public async Task<Dictionary<string, string>> LoadLatestRowHashesAsync(string slotId, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT DISTINCT ON (row_key) row_key, row_hash
            FROM public.atentis_table_rows
            WHERE slot_id = @slot_id AND table_name = @table_name
            ORDER BY row_key, collected_at DESC, id DESC
            """;
        await using var cmd = Analytics.CreateCommand(sql);
        cmd.CommandTimeout = _timeoutSeconds;
        cmd.Parameters.AddWithValue("slot_id", slotId);
        cmd.Parameters.AddWithValue("table_name", tableName);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    public async Task UpsertStatusAsync(SlotStatus s, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO atentis.collector_status
                (slot_id, market, state, connected, last_connected_at, last_table_update_at, reconnects, last_error, app_version, host, updated_at)
            VALUES (@slot_id, @market, @state, @connected, @last_connected_at, @last_table_update_at, @reconnects, @last_error, @app_version, @host, now())
            ON CONFLICT (slot_id) DO UPDATE SET
                market = EXCLUDED.market, state = EXCLUDED.state, connected = EXCLUDED.connected,
                last_connected_at = EXCLUDED.last_connected_at, last_table_update_at = EXCLUDED.last_table_update_at,
                reconnects = EXCLUDED.reconnects, last_error = EXCLUDED.last_error,
                app_version = EXCLUDED.app_version, host = EXCLUDED.host, updated_at = now()
            """;
        await using var cmd = Raw.CreateCommand(sql);
        cmd.CommandTimeout = _timeoutSeconds;
        cmd.Parameters.AddWithValue("slot_id", s.SlotId);
        cmd.Parameters.AddWithValue("market", s.Market);
        cmd.Parameters.AddWithValue("state", s.State);
        cmd.Parameters.AddWithValue("connected", s.Connected);
        cmd.Parameters.Add(new NpgsqlParameter("last_connected_at", NpgsqlDbType.TimestampTz) { Value = Utc(s.LastConnectedUtc) });
        cmd.Parameters.Add(new NpgsqlParameter("last_table_update_at", NpgsqlDbType.TimestampTz) { Value = Utc(s.LastTableUpdateUtc) });
        cmd.Parameters.AddWithValue("reconnects", s.Reconnects);
        cmd.Parameters.Add(new NpgsqlParameter("last_error", NpgsqlDbType.Text) { Value = (object?)Truncate(s.LastError, 1000) ?? DBNull.Value });
        cmd.Parameters.AddWithValue("app_version", AppInfo.Version);
        cmd.Parameters.AddWithValue("host", Environment.MachineName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            foreach (var source in new[] { Raw, Analytics }.Distinct())
            {
                await using var cmd = source.CreateCommand("SELECT 1");
                cmd.CommandTimeout = 5;
                await cmd.ExecuteScalarAsync(ct);
            }
            return true;
        }
        catch (DatabaseNotConfiguredException) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "PostgreSQL недоступен");
            return false;
        }
    }

    private static void Arr<T>(NpgsqlCommand cmd, string name, NpgsqlDbType elementType, T[] values) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Array | elementType) { Value = values });

    private static object Utc(DateTime? dt) =>
        dt is null ? DBNull.Value : DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc);

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
