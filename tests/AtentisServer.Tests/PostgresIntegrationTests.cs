using AtentisServer.Configuration;
using AtentisServer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AtentisServer.Tests;

/// <summary>
/// Интеграционные тесты с настоящим PostgreSQL. Запускаются, только если задана переменная окружения
/// ATENTIS_TEST_PG (строка подключения к ПУСТОЙ тестовой БД), иначе помечаются как пропущенные.
/// Необязательно ATENTIS_TEST_PG_ANALYTICS - вторая пустая тестовая БД для данных торговли (иначе используется та же).
/// Пример: ATENTIS_TEST_PG="Host=localhost;Database=atentis_test;Username=atentis_test;Password=..."
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public static readonly string? RawConnection = Environment.GetEnvironmentVariable("ATENTIS_TEST_PG");
    public static readonly string? AnalyticsConnection = Environment.GetEnvironmentVariable("ATENTIS_TEST_PG_ANALYTICS");

    public DataSources? Sources { get; private set; }
    public PostgresStore? Store { get; private set; }
    public SchemaMigrator Migrator { get; } = new(NullLogger<SchemaMigrator>.Instance);

    public NpgsqlDataSource Raw => Sources!.Raw.Require();
    public NpgsqlDataSource Analytics => Sources!.AnalyticsOrRaw.Require();

    public async Task InitializeAsync()
    {
        if (RawConnection is null) return;
        Sources = new DataSources(RawConnection, AnalyticsConnection);
        await Reset();
        Store = new PostgresStore(Sources, Options.Create(new DatabaseOptions()), NullLogger<PostgresStore>.Instance);
    }

    /// <summary>Чистое состояние: пустые базы, затем обычные миграции.</summary>
    public async Task Reset(bool migrate = true)
    {
        Store?.InvalidateSchemaCache();
        await Exec(Raw, "DROP SCHEMA IF EXISTS atentis CASCADE");
        await Exec(Analytics, """
            DROP VIEW  IF EXISTS public.v_atentis_table_rows_latest;
            DROP TABLE IF EXISTS public.atentis_trade_micex, public.atentis_trade_forts, public.atentis_table_rows,
                                 public.atentis_instrument_pairs, public.atentis_schema_migrations CASCADE;
            """);
        if (migrate)
        {
            await Migrator.MigrateAsync(Sources!.Raw, MigrationSet.Raw, default);
            await Migrator.MigrateAsync(Sources.AnalyticsOrRaw, MigrationSet.Analytics, default);
        }
    }

    public static async Task Exec(NpgsqlDataSource ds, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<long> Scalar(NpgsqlDataSource ds, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public Task DisposeAsync() { Sources?.Dispose(); return Task.CompletedTask; }
}

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute() { if (PostgresFixture.RawConnection is null) Skip = "Задайте ATENTIS_TEST_PG, чтобы запустить интеграционные тесты PostgreSQL"; }
}

[CollectionDefinition("pg")]
public sealed class PgCollection : ICollectionFixture<PostgresFixture> { }

[Collection("pg")]
public class PostgresIntegrationTests
{
    private readonly PostgresFixture _fx;
    public PostgresIntegrationTests(PostgresFixture fx) => _fx = fx;

    private static TradeRecord Trade(long real, char side = 'B', string account = "ACC", decimal price = 250.5m, string code = "SBER") =>
        new(real + 1000, real, real + 5000,
            TradeTimeUtc: new DateTime(2026, 11, 11, 7, 0, 0, DateTimeKind.Utc),
            TradeTimeLocal: new DateTime(2026, 11, 11, 10, 0, 0, DateTimeKind.Unspecified),
            "TQBR", code, side, 10, price, 2505m, 1.25m, 0.1m, 0.2m, account, "ref", "firm", "user", "T", "N", null);

    [PostgresFact]
    public async Task Migrations_are_idempotent_for_both_databases()
    {
        await _fx.Reset();
        await _fx.Migrator.MigrateAsync(_fx.Sources!.Raw, MigrationSet.Raw, default);
        await _fx.Migrator.MigrateAsync(_fx.Sources.AnalyticsOrRaw, MigrationSet.Analytics, default);
        Assert.Equal(2, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.schema_migrations"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_schema_migrations"));
    }

    [PostgresFact]
    public async Task Raw_database_holds_market_data_only_and_analytics_holds_account_data()
    {
        await _fx.Reset();
        var raw = await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'atentis' AND table_name IN ('quotes', 'collector_status')");
        Assert.Equal(2, raw);
        // устаревшие пустые таблицы старой версии удалены
        Assert.Equal(0, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'atentis' AND table_name IN ('trades', 'table_rows')"));
        var analytics = await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('atentis_trade_micex', 'atentis_trade_forts', 'atentis_table_rows', 'atentis_instrument_pairs')");
        Assert.Equal(4, analytics);
    }

    [PostgresFact]
    public async Task Legacy_non_empty_trades_table_in_the_raw_database_is_never_dropped()
    {
        await _fx.Reset(migrate: false);
        foreach (var (v, _, sql) in SchemaMigrator.LoadScripts(MigrationSet.Raw).Where(s => s.Version == 1))
            await PostgresFixture.Exec(_fx.Raw, sql);
        await PostgresFixture.Exec(_fx.Raw, "INSERT INTO atentis.trades (slot_id, market, trade_no, real_trade_no, order_no, trade_time, sec_board, sec_code, buy_sell, quantity, price, value) VALUES ('MICEX','SPOT',1,1,1,now(),'TQBR','SBER','B',1,1,1)");

        await _fx.Migrator.MigrateAsync(_fx.Sources!.Raw, MigrationSet.Raw, default);

        Assert.Equal(1, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.trades"));            // данные сохранены
        await _fx.Reset();
    }

    [PostgresFact]
    public async Task Trade_tables_keep_the_column_order_of_the_previous_application()
    {
        await _fx.Reset();
        await using var cmd = _fx.Analytics.CreateCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'atentis_trade_micex' ORDER BY ordinal_position");
        var names = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) names.Add(r.GetString(0));
        Assert.Equal(new[] { "id", "tradeno", "orderno", "timedeal", "symbol", "secsymbol", "price", "quantity", "commission",
                             "clearingcom", "exchangecom", "side", "type" }, names.Take(13).ToArray());
    }

    [PostgresFact]
    public async Task Trades_go_to_the_table_of_their_market_and_duplicates_are_ignored()
    {
        await _fx.Reset();
        var batch = new[] { Trade(1), Trade(2), Trade(3, 'S') };
        Assert.Equal(3, await _fx.Store!.InsertTradesAsync("MICEX", "SPOT", batch, default));
        // повтор того же пакета + одна новая сделка
        Assert.Equal(1, await _fx.Store.InsertTradesAsync("MICEX", "SPOT", batch.Append(Trade(4)).ToArray(), default));
        // та же сделка на срочном рынке - это другая таблица
        Assert.Equal(1, await _fx.Store.InsertTradesAsync("FORTS", "FUT", new[] { Trade(1, code: "SiZ6") }, default));

        Assert.Equal(4, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_forts"));
        Assert.Equal(4, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex WHERE type = 'SPOT'"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_forts WHERE type = 'FUT'"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _fx.Store.InsertTradesAsync("X", "BOND", new[] { Trade(9) }, default));
    }

    [PostgresFact]
    public async Task Trade_values_are_stored_as_the_previous_application_expects()
    {
        await _fx.Reset();
        await _fx.Store!.InsertTradesAsync("MICEX", "SPOT", new[] { Trade(900, price: 123.45m) }, default);
        await using var cmd = _fx.Analytics.CreateCommand(
            "SELECT tradeno, orderno, timedeal, symbol, secsymbol, price, quantity, commission, clearingcom, exchangecom, side, type, value, accountno, trade_time_utc " +
            "FROM public.atentis_trade_micex");
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal(900, r.GetInt64(0));
        Assert.Equal(5900, r.GetInt64(1));
        Assert.Equal(new DateTime(2026, 11, 11, 10, 0, 0), r.GetDateTime(2));          // московское время без пояса, как раньше
        Assert.Equal("SBER", r.GetString(3));
        Assert.Equal("TQBR", r.GetString(4));
        Assert.Equal(123.45, r.GetDouble(5), 6);
        Assert.Equal(10, r.GetInt64(6));
        Assert.Equal(1.25, r.GetDouble(7), 6);
        Assert.Equal(0.1, r.GetDouble(8), 6);
        Assert.Equal(0.2, r.GetDouble(9), 6);
        Assert.Equal("B", r.GetString(10));
        Assert.Equal("SPOT", r.GetString(11));
        Assert.Equal(2505.0, r.GetDouble(12), 6);
        Assert.Equal("ACC", r.GetString(13));
        Assert.Equal(new DateTime(2026, 11, 11, 7, 0, 0, DateTimeKind.Utc), r.GetDateTime(14));
    }

    [PostgresFact]
    public async Task Concurrent_writers_never_create_duplicates()
    {
        await _fx.Reset();
        var batch = Enumerable.Range(100, 50).Select(i => Trade(i)).ToArray();
        // Одна служба пишет последовательно, но параллельные вызовы (повторы после сбоя) тоже не должны плодить дубли в рамках пакета.
        var first = await _fx.Store!.InsertTradesAsync("CONC", "SPOT", batch, default);
        var again = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _fx.Store.InsertTradesAsync("CONC", "SPOT", batch, default)));
        Assert.Equal(50, first);
        Assert.Equal(0, again.Sum());
        Assert.Equal(50, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex"));
    }

    [PostgresFact]
    public async Task Existing_table_with_the_old_application_layout_is_used_as_is()
    {
        // Таблица создана прежним приложением (SQLite-вариант схемы: без value, accountno, trade_time_utc) - ничего не меняем и не ломаем.
        await _fx.Reset(migrate: false);
        await PostgresFixture.Exec(_fx.Analytics, """
            CREATE TABLE public.atentis_trade_micex (
                Id SERIAL PRIMARY KEY, TradeNo BIGINT NOT NULL, OrderNo BIGINT NOT NULL, TimeDeal TIMESTAMP NOT NULL,
                Symbol TEXT NOT NULL, SecSymbol TEXT NOT NULL, Price DOUBLE PRECISION NOT NULL, Quantity INTEGER NOT NULL,
                Commission DOUBLE PRECISION NOT NULL, ClearingCom DOUBLE PRECISION NOT NULL, ExchangeCom DOUBLE PRECISION NOT NULL,
                Side TEXT NOT NULL, Type TEXT NOT NULL);
            INSERT INTO public.atentis_trade_micex (TradeNo, OrderNo, TimeDeal, Symbol, SecSymbol, Price, Quantity, Commission, ClearingCom, ExchangeCom, Side, Type)
                VALUES (1, 5001, '2026-11-11 10:00:00', 'SBER', 'TQBR', 250.5, 10, 1.25, 0.1, 0.2, 'B', 'SPOT');
            """);
        await _fx.Migrator.MigrateAsync(_fx.Sources!.Raw, MigrationSet.Raw, default);
        await _fx.Migrator.MigrateAsync(_fx.Sources.AnalyticsOrRaw, MigrationSet.Analytics, default);   // не падает на существующей таблице
        await _fx.Store!.VerifySchemaAsync(default);                                                    // обязательные колонки на месте

        // сделка №1 уже есть в таблице (tradeno 1, сторона B) - дубль пропускается; сделка №2 добавляется
        Assert.Equal(1, await _fx.Store.InsertTradesAsync("MICEX", "SPOT", new[] { Trade(1), Trade(2) }, default));
        Assert.Equal(2, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex"));
        // колонок, которых не было, не появилось
        Assert.Equal(0, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'atentis_trade_micex' AND column_name = 'accountno'"));
        await _fx.Reset();
    }

    [PostgresFact]
    public async Task Existing_table_with_native_atentis_columns_is_used_by_those_names()
    {
        // Таблица, созданная другим приложением: колонки повторяют поля TRADES из Atentis.
        await _fx.Reset(migrate: false);
        await PostgresFixture.Exec(_fx.Analytics, """
            CREATE TABLE public.atentis_trade_micex (
                id BIGSERIAL PRIMARY KEY, slotid TEXT, systime BIGINT, tradeno BIGINT NOT NULL, realtradeno BIGINT NOT NULL,
                orderno BIGINT, tradetime TIMESTAMP NOT NULL, microseconds INTEGER, buysell TEXT, brokerref TEXT, brokerid TEXT,
                userid TEXT, firmid TEXT, account TEXT, secid INTEGER, secboard TEXT, seccode TEXT NOT NULL, price NUMERIC, price2 NUMERIC,
                quantity BIGINT, value NUMERIC, period TEXT, tradetype TEXT, commission NUMERIC, clearingcentercomm NUMERIC,
                exchangecomm NUMERIC, extref TEXT, tradestatus TEXT, makerflag TEXT, settlecode TEXT, settledate DATE, sessionid INTEGER,
                tradesessiondate DATE, tradingsystemcomm NUMERIC, trade_time_us TIMESTAMP, systime_utc TIMESTAMPTZ, inserted_at TIMESTAMPTZ NOT NULL DEFAULT now(), updated_at TIMESTAMPTZ NOT NULL DEFAULT now());
            CREATE TABLE public.atentis_trade_forts (LIKE public.atentis_trade_micex INCLUDING DEFAULTS);
            INSERT INTO public.atentis_trade_micex (tradeno, realtradeno, tradetime, buysell, account, seccode)
                VALUES (1, 1, '2026-11-11 10:00:00', 'B', 'ACC', 'SBER');
            """);
        await _fx.Migrator.MigrateAsync(_fx.Sources!.AnalyticsOrRaw, MigrationSet.Analytics, default);
        await _fx.Store!.VerifySchemaAsync(default);                       // обязательные колонки родной схемы на месте

        Assert.Equal(1, await _fx.Store.InsertTradesAsync("MICEX", "SPOT", new[] { Trade(1), Trade(2, price: 123.45m) }, default));   // №1 уже есть
        Assert.Equal(2, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics,
            "SELECT count(*) FROM public.atentis_trade_micex WHERE realtradeno = 2 AND slotid = 'MICEX' AND seccode = 'SBER' AND buysell = 'B' AND price = 123.45 AND tradetime = '2026-11-11 10:00:00'"));
        Assert.Equal(1, await _fx.Store.InsertTradesAsync("FORTS", "FUT", new[] { Trade(7, code: "SiZ6") }, default));

        // Остальные поля Atentis тоже заполняются, как у прежнего приложения: микросекунды, SYSTIME -> UTC, статус, сессия; нет даты -> NULL
        var full = Trade(8) with
        {
            SysTime = 134419543369867299, Microseconds = 27474, BrokerId = "75W3069", SecId = 0, TradeStatus = "M", MakerFlag = "M",
            SessionId = 7714, TradingSystemComm = 0m, SettleDate = null, TradeSessionDate = null
        };
        Assert.Equal(1, await _fx.Store.InsertTradesAsync("MICEX", "SPOT", new[] { full }, default));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics,
            "SELECT count(*) FROM public.atentis_trade_micex WHERE realtradeno = 8 AND microseconds = 27474 AND brokerid = '75W3069' AND tradestatus = 'M' " +
            "AND makerflag = 'M' AND sessionid = 7714 AND settledate IS NULL AND trade_time_us = '2026-11-11 10:00:00.027474' " +
            "AND date_trunc('second', systime_utc) = '2026-12-17 04:12:16+00'"));
        await _fx.Reset();
    }

    [PostgresFact]
    public async Task Missing_required_column_is_reported_in_plain_language()
    {
        await _fx.Reset();
        await PostgresFixture.Exec(_fx.Analytics, "ALTER TABLE public.atentis_trade_forts DROP COLUMN exchangecom");
        var ex = await Assert.ThrowsAsync<DatabaseSetupException>(() => _fx.Store.VerifySchemaAsync(default));
        Assert.Contains("atentis_trade_forts", ex.Message);
        Assert.Contains("exchangecom", ex.Message);
        await _fx.Reset();
    }

    [PostgresFact]
    public async Task Missing_trade_table_is_reported_in_plain_language()
    {
        await _fx.Reset(migrate: false);
        await _fx.Migrator.MigrateAsync(_fx.Sources!.Raw, MigrationSet.Raw, default);
        var ex = await Assert.ThrowsAsync<DatabaseSetupException>(() => _fx.Store!.VerifySchemaAsync(default));
        Assert.Contains("нет таблицы atentis_trade_micex", ex.Message);
        await _fx.Reset();
    }

    [PostgresFact]
    public async Task Database_gate_prepares_both_databases_and_names_the_failing_one()
    {
        await _fx.Reset(migrate: false);
        var gate = new PostgresDatabaseGate(_fx.Sources!, _fx.Migrator, _fx.Store!, Options.Create(new DatabaseOptions()));
        await gate.EnsureReadyAsync(default);
        Assert.Equal(4, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM information_schema.tables WHERE table_name IN ('atentis_trade_micex','atentis_trade_forts','atentis_table_rows','atentis_instrument_pairs')"));

        // база торговли недоступна (несуществующая база) -> понятное сообщение с её именем
        var builder = new NpgsqlConnectionStringBuilder(PostgresFixture.RawConnection!) { Database = "no_such_database_xyz", Timeout = 3 };
        using var broken = new DataSources(PostgresFixture.RawConnection, builder.ConnectionString);
        var brokenGate = new PostgresDatabaseGate(broken, _fx.Migrator, _fx.Store, Options.Create(new DatabaseOptions()));
        var ex = await Assert.ThrowsAsync<DatabaseSetupException>(() => brokenGate.EnsureReadyAsync(default));
        Assert.Contains("no_such_database_xyz", ex.Message);
        Assert.Contains("торговли", ex.Message);
    }

    [PostgresFact]
    public async Task Instrument_pairs_reference_is_seeded_from_the_previous_application()
    {
        await _fx.Reset();
        Assert.Equal(57, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_instrument_pairs"));
        Assert.Equal(100, await _fx.Scalar(_fx.Analytics, "SELECT spot_qty_per_contract FROM public.atentis_instrument_pairs WHERE spot_symbol = 'SBER'"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_instrument_pairs WHERE spot_symbol = 'ABIO' AND fut_ticker = 'ISKJ'"));
    }

    [PostgresFact]
    public async Task Table_row_history_lives_in_the_trade_database_and_latest_hashes_are_reloaded()
    {
        await _fx.Reset();
        var rows1 = new[] { new TableRowRecord("1", "h1", "{\"Status\":\"O\"}") };
        Assert.Equal(1, await _fx.Store!.InsertTableRowsAsync("MICEX", "ORDERS", rows1, default));
        Assert.Equal(0, await _fx.Store.InsertTableRowsAsync("MICEX", "ORDERS", rows1, default));   // тот же hash
        Assert.Equal(1, await _fx.Store.InsertTableRowsAsync("MICEX", "ORDERS", new[] { new TableRowRecord("1", "h2", "{\"Status\":\"M\"}") }, default));

        var latest = await _fx.Store.LoadLatestRowHashesAsync("MICEX", "ORDERS", default);
        Assert.Equal("h2", latest["1"]);
        await using var cmd = _fx.Analytics.CreateCommand("SELECT data->>'Status' FROM public.v_atentis_table_rows_latest WHERE table_name='ORDERS' AND row_key='1'");
        Assert.Equal("M", (string?)await cmd.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task Quotes_and_collector_status_live_in_the_raw_database()
    {
        await _fx.Reset();
        var q = new QuoteRecord("TQBR", "SBER", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 100.1m, 5, 100.2m, 7, null);
        Assert.Equal(1, await _fx.Store!.InsertQuotesAsync("MICEX", new[] { q }, default));

        var st = new SlotStatus("MICEX", "SPOT", "Connected", true, DateTime.UtcNow, DateTime.UtcNow, 2, "boom");
        await _fx.Store.UpsertStatusAsync(st, default);
        await _fx.Store.UpsertStatusAsync(st with { Connected = false, State = "Disconnected" }, default);   // upsert, а не вторая строка

        Assert.Equal(1, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.quotes"));
        Assert.Equal(1, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.collector_status WHERE slot_id='MICEX'"));
        Assert.Equal(0, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.v_collector_health WHERE connected AND slot_id='MICEX'"));
        Assert.True(await _fx.Store.PingAsync(default));
    }

    [PostgresFact]
    public async Task Whole_pipeline_micex_and_forts_snapshots_land_in_their_own_tables_and_quotes_in_the_raw_database()
    {
        await _fx.Reset();
        var options = new CollectorOptions
        {
            BatchSize = 100, FullSyncIntervalSeconds = 0,
            Slots =
            {
                new SlotOptions { Name = "MICEX", Market = "SPOT", Server = "h", Port = 1, Login = "l" },
                new SlotOptions { Name = "FORTS", Market = "FUT", Server = "h", Port = 2, Login = "l" }
            },
            Tables =
            {
                new TableOptions { Name = "TRADES" },
                new TableOptions { Name = "ORDERS", KeyFields = { "OrderNo" } },
                new TableOptions { Name = "SECURITIES" }
            }
        };
        var factory = new FakeFactory();
        var state = new AtentisServer.Collection.CollectorState();
        var cred = new AtentisServer.Security.CredentialStore();
        var worker = new AtentisServer.Collection.CollectorWorker(new TestOptionsMonitor<CollectorOptions>(options), factory, _fx.Store!,
            new FakeDatabaseGate(), cred, state, NullLogger<AtentisServer.Collection.CollectorWorker>.Instance, fatalExit: _ => { });
        foreach (var slot in options.Slots)
        {
            var rt = new AtentisServer.Collection.SlotRuntime(slot.Name, slot.Market);
            state.Slots.Add(rt);
            cred.Set(slot.Name, "pw");
            await worker.SuperviseSlotAsync(slot, rt, default);
        }
        var micex = factory.Created.Single(x => x.Name == "MICEX");
        var forts = factory.Created.Single(x => x.Name == "FORTS");

        var mt = TestData.Trades(); TestData.AddTrade(mt, 1, code: "SBER"); TestData.AddTrade(mt, 2, code: "GAZP", side: "S");
        var ft = TestData.Trades(); TestData.AddTrade(ft, 3, code: "SiZ6"); 
        micex.Tables["TRADES"] = mt; forts.Tables["TRADES"] = ft;

        var orders = new System.Data.DataTable();
        orders.Columns.Add("OrderNo", typeof(long)); orders.Columns.Add("Status", typeof(string)); orders.Rows.Add(77L, "O");
        micex.Tables["ORDERS"] = orders;

        var sec = new System.Data.DataTable();
        sec.Columns.Add("SecBoard", typeof(string)); sec.Columns.Add("SecCode", typeof(string));
        foreach (var c in new[] { "Bid", "BidDepth", "Offer", "OfferDepth" }) sec.Columns.Add(c, typeof(double));
        sec.Rows.Add("TQBR", "SBER", 250.1, 100.0, 250.2, 50.0);
        micex.Tables["SECURITIES"] = sec;

        foreach (var table in new[] { "TRADES", "ORDERS", "SECURITIES" })
            foreach (var rt in state.Slots) if (((FakeSource)rt.Source!).Tables.ContainsKey(table)) await worker.ProcessTableAsync(rt, table, default);

        Assert.Equal(2, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_micex"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_trade_forts WHERE symbol = 'SiZ6' AND type = 'FUT'"));
        Assert.Equal(1, await _fx.Scalar(_fx.Analytics, "SELECT count(*) FROM public.atentis_table_rows WHERE table_name = 'ORDERS' AND row_key = '77'"));
        Assert.Equal(1, await _fx.Scalar(_fx.Raw, "SELECT count(*) FROM atentis.quotes WHERE sec_code = 'SBER'"));
    }
}
