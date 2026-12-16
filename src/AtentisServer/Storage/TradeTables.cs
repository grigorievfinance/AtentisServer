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

    internal sealed record Column(string Name, NpgsqlDbType Type, bool Required, Func<TradeRecord, object?> Value, string Description);

    // Порядок как в прежнем приложении (Id, TradeNo, OrderNo, TimeDeal, Symbol, SecSymbol, Price, Quantity, Commission, ClearingCom, ExchangeCom, Side, Type).
    public static readonly Column[] Columns =
    {
        new("tradeno", NpgsqlDbType.Bigint, true, t => t.RealTradeNo, "номер сделки"),
        new("orderno", NpgsqlDbType.Bigint, true, t => t.OrderNo, "номер заявки"),
        new("timedeal", NpgsqlDbType.Timestamp, true, t => t.TradeTimeLocal, "время сделки"),
        new("symbol", NpgsqlDbType.Text, true, t => t.SecCode, "тикер"),
        new("secsymbol", NpgsqlDbType.Text, true, t => t.SecBoard, "режим торгов"),
        new("price", NpgsqlDbType.Double, true, t => (double)t.Price, "цена"),
        new("quantity", NpgsqlDbType.Bigint, true, t => t.Quantity, "количество"),
        new("commission", NpgsqlDbType.Double, true, t => (double)t.Commission, "комиссия"),
        new("clearingcom", NpgsqlDbType.Double, true, t => (double)t.ClearingCommission, "клиринговая комиссия"),
        new("exchangecom", NpgsqlDbType.Double, true, t => (double)t.ExchangeCommission, "биржевая комиссия"),
        new("side", NpgsqlDbType.Text, true, t => t.BuySell.ToString(), "направление сделки (B/S)"),
        // Необязательные: пишутся, только если колонка есть.
        new("value", NpgsqlDbType.Double, false, t => (double)t.Value, "объём в рублях"),
        new("accountno", NpgsqlDbType.Text, false, t => t.Account, "торговый счёт"),
        new("trade_time_utc", NpgsqlDbType.TimestampTz, false, t => DateTime.SpecifyKind(t.TradeTimeUtc, DateTimeKind.Utc), "время сделки в UTC"),
    };

    /// <summary>Колонка type есть в прежних таблицах (SPOT/FUT) - значение зависит от таблицы.</summary>
    public const string TypeColumn = "type";

    public static string TypeValue(string table) => table == Micex ? "SPOT" : "FUT";

    /// <summary>INSERT ... SELECT FROM unnest(...) WHERE NOT EXISTS: дубли не добавляются и без уникального индекса. Имена - только из констант выше.</summary>
    public static (string Sql, IReadOnlyList<Column> Used, bool HasType) BuildInsert(string table, ISet<string> existing)
    {
        var used = Columns.Where(c => existing.Contains(c.Name)).ToList();
        var hasType = existing.Contains(TypeColumn);
        var names = used.Select(c => c.Name).ToList();
        if (hasType) names.Add(TypeColumn);

        var q = (string n) => "\"" + n + "\"";
        var cols = string.Join(", ", names.Select(q));
        var selectList = string.Join(", ", used.Select(c => "u." + q(c.Name)).Concat(hasType ? new[] { "@type" } : Array.Empty<string>()));
        var unnestArgs = string.Join(", ", used.Select(c => "@" + c.Name));
        var unnestCols = string.Join(", ", used.Select(c => q(c.Name)));
        var dedup = "e.\"tradeno\" = u.\"tradeno\" AND e.\"side\" = u.\"side\"" +
                    (existing.Contains("accountno") ? " AND e.\"accountno\" = u.\"accountno\"" : "");

        var sql = $"INSERT INTO public.\"{table}\" ({cols}) SELECT {selectList} FROM unnest({unnestArgs}) AS u({unnestCols}) " +
                  $"WHERE NOT EXISTS (SELECT 1 FROM public.\"{table}\" e WHERE {dedup}) ON CONFLICT DO NOTHING";
        return (sql, used, hasType);
    }
}
