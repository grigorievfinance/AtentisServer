using System.Data;
using System.Globalization;
using System.Text;
using AtentisServer.Configuration;
using Microsoft.Extensions.Options;

namespace AtentisServer.Storage;

/// <summary>Приёмник «сырых» данных Atentis в CSV-файлы (для просмотра и проверки: что именно прислал Atentis).</summary>
public interface IRawCsvSink
{
    /// <summary>Дописывает в файл строки снимка таблицы Atentis, которых там ещё нет. Никогда не бросает исключений.</summary>
    void Append(string table, string slot, DataTable snapshot);
}

/// <summary>
/// Каждая строка таблицы Atentis со ВСЕМИ полями, как пришла (без преобразований и фильтров). Файл на слот и день:
/// trades-FORTS-20261217.csv. Строка, которая уже есть в файле, повторно не пишется (в том числе после перезапуска службы);
/// если строка изменилась (например, обновился статус заявки), дописывается новая версия. Формат: UTF-8 с BOM, разделитель «;»
/// (открывается в русском Excel двойным щелчком), числа с точкой, время «гггг-мм-дд чч:мм:сс.мкс».
/// </summary>
public sealed class RawCsvSink : IRawCsvSink
{
    private sealed class FileState
    {
        public required string Path { get; init; }
        public required HashSet<string> Lines { get; init; }
    }

    private readonly IOptionsMonitor<CollectorOptions> _options;
    private readonly string _defaultDirectory;
    private readonly Func<DateTime> _now;
    private readonly ILogger<RawCsvSink>? _log;
    private readonly Dictionary<string, FileState> _files = new();
    private readonly Dictionary<string, DateTime> _warnedAt = new();
    private string _cleanedForDate = "";
    private readonly object _gate = new();

    public RawCsvSink(IOptionsMonitor<CollectorOptions> options, string defaultDirectory, ILogger<RawCsvSink>? log = null, Func<DateTime>? now = null)
    {
        _options = options;
        _defaultDirectory = defaultDirectory;
        _log = log;
        _now = now ?? (() => DateTime.Now);
    }

    public void Append(string table, string slot, DataTable snapshot)
    {
        try
        {
            var cfg = _options.CurrentValue.RawCsv;
            if (!cfg.Enabled || snapshot.Rows.Count == 0) return;
            if (!cfg.Tables.Any(t => string.Equals(t, table, StringComparison.OrdinalIgnoreCase))) return;

            var dir = string.IsNullOrWhiteSpace(cfg.Directory) ? _defaultDirectory : cfg.Directory;
            var header = string.Join(';', snapshot.Columns.Cast<DataColumn>().Select(c => Escape(c.ColumnName)));
            var lines = new List<string>(snapshot.Rows.Count);
            foreach (DataRow row in snapshot.Rows)
            {
                if (row.RowState == DataRowState.Deleted) continue;
                lines.Add(string.Join(';', snapshot.Columns.Cast<DataColumn>().Select(c => Escape(Format(row[c])))));
            }

            lock (_gate)
            {
                var date = _now().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                Directory.CreateDirectory(dir);
                if (_cleanedForDate != date) { _cleanedForDate = date; DropStale(date); Cleanup(dir, table, cfg.RetainDays); }

                var state = Open(dir, table, slot, date, header);
                var fresh = lines.Where(l => !state.Lines.Contains(l)).Distinct().ToList();
                if (fresh.Count == 0) return;

                var isNew = !File.Exists(state.Path);
                using (var fs = new FileStream(state.Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var w = new StreamWriter(fs, new UTF8Encoding(isNew)))
                {
                    w.NewLine = "\r\n";
                    if (isNew || fs.Length == 0) w.WriteLine(header);
                    foreach (var l in fresh) w.WriteLine(l);
                }
                foreach (var l in fresh) state.Lines.Add(l);   // помечаем только после успешной записи
            }
        }
        catch (Exception ex)
        {
            Warn("write", $"Не удалось записать CSV ({table}, слот {slot}): {ex.Message}. Повторю при следующем обновлении таблицы.", ex);
        }
    }

    // Файл слота за день; если в нём другой набор колонок - отдельный файл с суффиксом -2, -3...
    private FileState Open(string dir, string table, string slot, string date, string header)
    {
        var baseName = $"{table.ToLowerInvariant()}-{Sanitize(slot)}-{date}";
        var cacheKey = baseName + "|" + header;
        if (_files.TryGetValue(cacheKey, out var cached) && Directory.Exists(dir)) return cached;

        for (var i = 1; ; i++)
        {
            var path = Path.Combine(dir, i == 1 ? baseName + ".csv" : $"{baseName}-{i}.csv");
            if (!File.Exists(path))
                return _files[cacheKey] = new FileState { Path = path, Lines = new HashSet<string>(StringComparer.Ordinal) };

            string[] existing;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8, true))
            {
                var all = new List<string>();
                string? line;
                while ((line = r.ReadLine()) is not null) all.Add(line);
                existing = all.ToArray();
            }
            if (existing.Length > 0 && existing[0] == header)
                return _files[cacheKey] = new FileState { Path = path, Lines = new HashSet<string>(existing.Skip(1), StringComparer.Ordinal) };
        }
    }

    private void DropStale(string date)
    {
        foreach (var k in _files.Keys.Where(k => !k.Contains("-" + date)).ToList()) _files.Remove(k);
    }

    private void Cleanup(string dir, string table, int retainDays)
    {
        if (retainDays <= 0) return;
        try
        {
            var limit = _now().AddDays(-retainDays);
            foreach (var f in Directory.EnumerateFiles(dir, table.ToLowerInvariant() + "-*.csv"))
                if (File.GetLastWriteTime(f) < limit) File.Delete(f);
        }
        catch (Exception ex) { Warn("cleanup", "Не удалось удалить старые CSV: " + ex.Message, ex); }
    }

    private void Warn(string key, string message, Exception ex)
    {
        lock (_gate)
        {
            if (_warnedAt.TryGetValue(key, out var t) && (_now() - t).TotalMinutes < 5) return;   // не засорять лог
            _warnedAt[key] = _now();
        }
        _log?.LogWarning(ex, "{Message}", message);
    }

    internal static string Format(object value) => value switch
    {
        null or DBNull => "",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss.ffffff zzz", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    internal static string Escape(string s) =>
        s.IndexOfAny(new[] { ';', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
