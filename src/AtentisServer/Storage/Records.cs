namespace AtentisServer.Storage;

public sealed record TradeRecord(
    long TradeNo,
    long RealTradeNo,
    long OrderNo,
    DateTime TradeTimeUtc,
    DateTime TradeTimeLocal,
    string SecBoard,
    string SecCode,
    char BuySell,
    long Quantity,
    decimal Price,
    decimal Value,
    decimal Commission,
    decimal ClearingCommission,
    decimal ExchangeCommission,
    string Account,
    string? BrokerRef,
    string? FirmId,
    string? UserId,
    string? TradeType,
    string? Period,
    string? ExtRef,
    long? SysTime = null,
    int? Microseconds = null,
    string? BrokerId = null,
    int? SecId = null,
    decimal? RepoValue = null,
    decimal? Repo2Value = null,
    string? SettleCode = null,
    DateTime? SettleDate = null,
    string? TradeStatus = null,
    decimal? TradingSystemComm = null,
    string? MakerFlag = null,
    int? SessionId = null,
    DateTime? TradeSessionDate = null)
{
    /// <summary>Время сделки с микросекундами (tradetime + microseconds), по Москве.</summary>
    public DateTime TradeTimeUs => TradeTimeLocal.AddTicks((Microseconds ?? 0) * 10L);

    /// <summary>SYSTIME Atentis - Windows FILETIME (100 нс от 1601-01-01 UTC) - в обычное время UTC.</summary>
    public DateTime? SysTimeUtc
    {
        get
        {
            if (SysTime is not > 0) return null;
            try { return DateTime.SpecifyKind(DateTime.FromFileTimeUtc(SysTime.Value), DateTimeKind.Utc); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
    }

    /// <summary>Ключ идемпотентности - совпадает с UNIQUE-ограничением trades_uk (без slot_id).</summary>
    public (long RealTradeNo, char BuySell, string Account) Key => (RealTradeNo, BuySell, Account);
}

public sealed record QuoteRecord(
    string SecBoard,
    string SecCode,
    DateTime QuoteTimeUtc,
    decimal? Bid,
    decimal? BidQty,
    decimal? Ask,
    decimal? AskQty,
    decimal? Last);

public sealed record TableRowRecord(string RowKey, string RowHash, string Json);

public sealed record SlotStatus(
    string SlotId,
    string Market,
    string State,
    bool Connected,
    DateTime? LastConnectedUtc,
    DateTime? LastTableUpdateUtc,
    long Reconnects,
    string? LastError);
