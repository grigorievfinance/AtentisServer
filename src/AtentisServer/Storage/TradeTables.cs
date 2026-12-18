using Npgsql;
using NpgsqlTypes;

namespace AtentisServer.Storage;

/// <summary>
/// Таблицы сделок в базе «analytics»: atentis_trade_micex (SPOT) и atentis_trade_forts (FUT). Порядок и имена колонок - как в прежнем
/// приложении. Запись ADAPTIVE: используются только колонки, которые реально есть в таблице (она могла быть создана раньше другим
/// способом), а обязательные колонки проверяются заранее с понятным сообщением.
/// </summary>
internal static class TradeTables
{
    public const string Micex = "atentis_trade_micex";
    public const string Forts = "atentis_trade_forts";
    public static readonly string[] All = { Micex, Forts };

    public static string TableFor(string market) => market.ToUpperInvariant() switch
    {
        "SPOT" => Micex,
        "FUT" => Forts,
        _ => throw new InvalidOperationException($"Неизвестный рынок «{market}»: сделки можно писать только для SPOT и FUT.")
    };

    internal sealed record Column(string Name, NpgsqlDbType Type, bool Required, Func<TradeRecord, string, object?> Value, string Description);

    // Порядок как в прежнем приложении (Id, TradeNo, OrderNo, TimeDeal, Symbol, SecSymbol, Price, Quantity, Commission, ClearingCom, ExchangeCom, Side, Type).
    public static readonly Column[] Columns =
    {
        new("tradeno", NpgsqlDbType.Bigint, true, (t, _) => t.RealTradeNo, "номер сделки"),
        new("orderno", NpgsqlDbType.Bigint, true, (t, _) => t.OrderNo, "номер заявки"),
        new("timedeal", NpgsqlDbType.Timestamp, true, (t, _) => t.TradeTimeLocal, "время сделки"),
        new("symbol", NpgsqlDbType.Text, true, (t, _) => t.SecCode, "тикер"),
        new("secsymbol", NpgsqlDbType.Text, true, (t, _) => t.SecBoard, "режим торгов"),
        new("price", NpgsqlDbType.Double, true, (t, _) => (double)t.Price, "цена"),
        new("quantity", NpgsqlDbType.Bigint, true, (t, _) => t.Quantity, "количество"),
        new("commission", NpgsqlDbType.Double, true, (t, _) => (double)t.Commission, "комиссия"),
        new("clearingcom", NpgsqlDbType.Double, true, (t, _) => (double)t.ClearingCommission, "клиринговая комиссия"),
        new("exchangecom", NpgsqlDbType.Double, true, (t, _) => (double)t.ExchangeCommission, "биржевая комиссия"),
        new("side", NpgsqlDbType.Text, true, (t, _) => t.BuySell.ToString(), "направление сделки (B/S)"),
        // Необязательные: пишутся, только если колонка есть.
        new("value", NpgsqlDbType.Double, false, (t, _) => (double)t.Value, "объём в рублях"),
        new("accountno", NpgsqlDbType.Text, false, (t, _) => t.Account, "торговый счёт"),
        new("trade_time_utc", NpgsqlDbType.TimestampTz, false, (t, _) => DateTime.SpecifyKind(t.TradeTimeUtc, DateTimeKind.Utc), "время сделки в UTC"),
    };


    /// <summary>
    /// «Родная» схема Atentis: таблица повторяет поля таблицы TRADES из Atentis (tradetime, seccode, buysell, realtradeno, ...).
    /// Такие таблицы уже были созданы и заполнены другим приложением; в них приложение пишет по именам их колонок.
    /// </summary>
    public static readonly Column[] NativeColumns =
    {
        new("slotid", NpgsqlDbType.Text, false, (_, slot) => slot, "слот Atentis"),
        new("tradeno", NpgsqlDbType.Bigint, true, (t, _) => t.TradeNo, "номер сделки"),
        new("realtradeno", NpgsqlDbType.Bigint, true, (t, _) => t.RealTradeNo, "номер сделки на бирже"),
        new("orderno", NpgsqlDbType.Bigint, false, (t, _) => t.OrderNo, "номер заявки"),
        new("tradetime", NpgsqlDbType.Timestamp, true, (t, _) => t.TradeTimeLocal, "время сделки"),
        new("buysell", NpgsqlDbType.Text, false, (t, _) => t.BuySell.ToString(), "направление сделки (B/S)"),
        new("brokerref", NpgsqlDbType.Text, false, (t, _) => t.BrokerRef ?? "", "BrokerRef"),
        new("userid", NpgsqlDbType.Text, false, (t, _) => t.UserId ?? "", "UserID"),
        new("firmid", NpgsqlDbType.Text, false, (t, _) => t.FirmId ?? "", "FirmID"),
        new("account", NpgsqlDbType.Text, false, (t, _) => t.Account, "торговый счёт"),
        new("secboard", NpgsqlDbType.Text, false, (t, _) => t.SecBoard, "режим торгов"),
        new("seccode", NpgsqlDbType.Text, true, (t, _) => t.SecCode, "тикер"),
        new("price", NpgsqlDbType.Numeric, false, (t, _) => t.Price, "цена"),
        new("quantity", NpgsqlDbType.Bigint, false, (t, _) => t.Quantity, "количество"),
        new("value", NpgsqlDbType.Numeric, false, (t, _) => t.Value, "объём"),
        new("period", NpgsqlDbType.Text, false, (t, _) => t.Period ?? "", "Period"),
        new("tradetype", NpgsqlDbType.Text, false, (t, _) => t.TradeType ?? "", "TradeType"),
        new("commission", NpgsqlDbType.Numeric, false, (t, _) => t.Commission, "комиссия"),
        new("clearingcentercomm", NpgsqlDbType.Numeric, false, (t, _) => t.ClearingCommission, "клиринговая комиссия"),
        new("exchangecomm", NpgsqlDbType.Numeric, false, (t, _) => t.ExchangeCommission, "биржевая комиссия"),
        new("extref", NpgsqlDbType.Text, false, (t, _) => t.ExtRef ?? "", "ExtRef"),
        // Остальные поля TRADES Atentis: их заполняло и прежнее приложение; пишутся, только если колонка есть. Пустое значение = NULL.
        new("systime", NpgsqlDbType.Bigint, false, (t, _) => t.SysTime, "SysTime"),
        new("microseconds", NpgsqlDbType.Integer, false, (t, _) => t.Microseconds, "Microseconds"),
        new("brokerid", NpgsqlDbType.Text, false, (t, _) => t.BrokerId, "BrokerID"),
        new("secid", NpgsqlDbType.Integer, false, (t, _) => t.SecId, "SecID"),
        new("repovalue", NpgsqlDbType.Numeric, false, (t, _) => t.RepoValue, "RepoValue"),
        new("repo2value", NpgsqlDbType.Numeric, false, (t, _) => t.Repo2Value, "Repo2Value"),
        new("settlecode", NpgsqlDbType.Text, false, (t, _) => t.SettleCode, "SettleCode"),
        new("settledate", NpgsqlDbType.Date, false, (t, _) => t.SettleDate, "SettleDate"),
        new("tradestatus", NpgsqlDbType.Text, false, (t, _) => t.TradeStatus, "TradeStatus"),
        new("tradingsystemcomm", NpgsqlDbType.Numeric, false, (t, _) => t.TradingSystemComm, "TradingSystemComm"),
        new("makerflag", NpgsqlDbType.Text, false, (t, _) => t.MakerFlag, "MakerFlag"),
        new("sessionid", NpgsqlDbType.Integer, false, (t, _) => t.SessionId, "SessionID"),
        new("tradesessiondate", NpgsqlDbType.Date, false, (t, _) => t.TradeSessionDate, "TradeSessionDate"),
        new("trade_time_us", NpgsqlDbType.Timestamp, false, (t, _) => t.TradeTimeUs, "время сделки с микросекундами"),
        new("systime_utc", NpgsqlDbType.TimestampTz, false, (t, _) => t.SysTimeUtc, "SysTime в UTC"),
    };

    /// <summary>Колонки таблицы «родные» (как поля Atentis), а не колонки прежнего приложения AtentisConnector.</summary>
    public static bool IsNative(ISet<string> existing) => existing.Contains("seccode") && existing.Contains("buysell");

    public static IReadOnlyList<Column> LayoutFor(ISet<string> existing) => IsNative(existing) ? NativeColumns : Columns;

    /// <summary>Колонка type есть в прежних таблицах (SPOT/FUT) - значение зависит от таблицы.</summary>
    public const string TypeColumn = "type";

    public static string TypeValue(string table) => table == Micex ? "SPOT" : "FUT";

    /// <summary>INSERT ... SELECT FROM unnest(...) WHERE NOT EXISTS: дубли не добавляются и без уникального индекса. Имена - только из констант выше.</summary>
    public static (string Sql, IReadOnlyList<Column> Used, bool HasType) BuildInsert(string table, ISet<string> existing)
    {
        var native = IsNative(existing);
        var used = LayoutFor(existing).Where(c => existing.Contains(c.Name)).ToList();
        var hasType = !native && existing.Contains(TypeColumn);
        var names = used.Select(c => c.Name).ToList();
        if (hasType) names.Add(TypeColumn);

        var q = (string n) => "\"" + n + "\"";
        var cols = string.Join(", ", names.Select(q));
        var selectList = string.Join(", ", used.Select(c => "u." + q(c.Name)).Concat(hasType ? new[] { "@type" } : Array.Empty<string>()));
        var unnestArgs = string.Join(", ", used.Select(c => "@" + c.Name));
        var unnestCols = string.Join(", ", used.Select(c => q(c.Name)));
        var dedup = native
            ? "e.\"realtradeno\" = u.\"realtradeno\" AND e.\"buysell\" = u.\"buysell\"" +
              (existing.Contains("account") ? " AND e.\"account\" = u.\"account\"" : "")
            : "e.\"tradeno\" = u.\"tradeno\" AND e.\"side\" = u.\"side\"" +
              (existing.Contains("accountno") ? " AND e.\"accountno\" = u.\"accountno\"" : "");

        var sql = $"INSERT INTO public.\"{table}\" ({cols}) SELECT {selectList} FROM unnest({unnestArgs}) AS u({unnestCols}) " +
                  $"WHERE NOT EXISTS (SELECT 1 FROM public.\"{table}\" e WHERE {dedup}) ON CONFLICT DO NOTHING";
        return (sql, used, hasType);
    }
}
