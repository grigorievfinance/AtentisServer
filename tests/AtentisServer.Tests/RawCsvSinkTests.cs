using System.Data;
using AtentisServer.Configuration;
using AtentisServer.Storage;
using Xunit;

namespace AtentisServer.Tests;

public sealed class RawCsvSinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "atentis-csv-" + Guid.NewGuid().ToString("N"));
    private readonly CollectorOptions _o = new();
    private DateTime _now = new(2026, 12, 17, 15, 0, 0);

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private RawCsvSink Sink() => new(new TestOptionsMonitor<CollectorOptions>(_o), _dir, null, () => _now);

    private static DataTable Trades(params (long no, string code)[] rows)
    {
        var t = new DataTable();
        t.Columns.Add("TradeNo", typeof(long)); t.Columns.Add("SecCode", typeof(string));
        t.Columns.Add("Price", typeof(double)); t.Columns.Add("TradeTime", typeof(DateTime)); t.Columns.Add("Note", typeof(string));
        foreach (var (no, code) in rows) t.Rows.Add(no, code, 26674.5, new DateTime(2026, 12, 17, 15, 28, 5), "a;b\"c");
        return t;
    }

    private string[] Lines(string name) => File.ReadAllLines(Path.Combine(_dir, name));

    [Fact]
    public void Writes_header_and_all_raw_fields_and_does_not_repeat_rows()
    {
        var sink = Sink();
        sink.Append("TRADES", "FORTS", Trades((1, "OZON-12.26"), (2, "GOLD-12.26")));
        sink.Append("TRADES", "FORTS", Trades((1, "OZON-12.26"), (2, "GOLD-12.26"), (3, "NASD-12.26")));

        var lines = Lines("trades-FORTS-20261217.csv");
        Assert.Equal("TradeNo;SecCode;Price;TradeTime;Note", lines[0]);
        Assert.Equal(4, lines.Length);                                              // заголовок + 3 строки, без повторов
        Assert.Equal("1;OZON-12.26;26674.5;2026-12-17 15:28:05.000000;\"a;b\"\"c\"", lines[1]);
        Assert.Equal(0xEF, File.ReadAllBytes(Path.Combine(_dir, "trades-FORTS-20261217.csv"))[0]);   // BOM для Excel
    }

    [Fact]
    public void Restart_of_the_service_does_not_duplicate_rows()
    {
        Sink().Append("TRADES", "FORTS", Trades((1, "A"), (2, "B")));
        Sink().Append("TRADES", "FORTS", Trades((1, "A"), (2, "B"), (3, "C")));       // новый экземпляр = перезапуск
        Assert.Equal(4, Lines("trades-FORTS-20261217.csv").Length);
    }

    [Fact]
    public void Different_column_set_goes_to_a_separate_file()
    {
        var sink = Sink();
        sink.Append("TRADES", "FORTS", Trades((1, "A")));
        var t = Trades((2, "B")); t.Columns.Add("NewField", typeof(string));
        sink.Append("TRADES", "FORTS", t);
        Assert.Equal(2, Lines("trades-FORTS-20261217.csv").Length);
        Assert.Equal(2, Lines("trades-FORTS-20261217-2.csv").Length);
    }

    [Fact]
    public void Separate_files_per_slot_and_other_tables_are_ignored_unless_configured()
    {
        var sink = Sink();
        sink.Append("TRADES", "MICEX", Trades((1, "A")));
        sink.Append("ORDERS", "MICEX", Trades((1, "A")));
        Assert.True(File.Exists(Path.Combine(_dir, "trades-MICEX-20261217.csv")));
        Assert.False(File.Exists(Path.Combine(_dir, "orders-MICEX-20261217.csv")));
        _o.RawCsv.Tables.Add("ORDERS");
        sink.Append("ORDERS", "MICEX", Trades((1, "A")));
        Assert.True(File.Exists(Path.Combine(_dir, "orders-MICEX-20261217.csv")));
    }

    [Fact]
    public void Disabled_writes_nothing_and_old_files_are_removed()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "trades-FORTS-20200101.csv");
        File.WriteAllText(old, "x"); File.SetLastWriteTime(old, new DateTime(2020, 1, 1));
        _o.RawCsv.Enabled = false;
        Sink().Append("TRADES", "FORTS", Trades((1, "A")));
        Assert.False(File.Exists(Path.Combine(_dir, "trades-FORTS-20261217.csv")));
        _o.RawCsv.Enabled = true;
        Sink().Append("TRADES", "FORTS", Trades((1, "A")));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void Write_failure_never_throws()
    {
        File.WriteAllText(_dir, "это файл, а не каталог");                        // каталог создать нельзя
        Sink().Append("TRADES", "FORTS", Trades((1, "A")));
        File.Delete(_dir);
    }
}
