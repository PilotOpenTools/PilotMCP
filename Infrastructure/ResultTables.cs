using System.Text.Json;
using NetIntelligentChat.Parquet;
using NetIntelligentChat.Core.Data;
using Newtonsoft.Json.Linq;

namespace PilotMCP;

internal static class ResultTables
{
    private static readonly string? Storage = Environment.GetEnvironmentVariable("PILOT_PARQUET");

    public static bool ShouldStore(int count) => CodeModeTools.Enabled && ParquetTable.ShouldStore(Storage, count);

    public static bool IsParquet(string path) =>
        string.Equals(Path.GetExtension(path), ".parquet", StringComparison.OrdinalIgnoreCase);

    public static (string path, int count) Write<T>(IEnumerable<T> items,
        Func<T, Dictionary<string, object>> map, string prefix)
    {
        if (!ShouldStore(items.TryGetNonEnumeratedCount(out var count) ? count : int.MaxValue))
            return TempFiles.WriteJsonl(items, map, prefix);
        var rows = items.Select(map).ToList();
        if (!ShouldStore(rows.Count))
            return TempFiles.WriteJsonl(rows, r => r, prefix);
        var columns = rows[0].Keys.ToArray();
        if (columns.Length == 0 || rows.Any(r => r.Count != columns.Length || !columns.All(r.ContainsKey)))
            return TempFiles.WriteJsonl(rows, r => r, prefix);
        return (WriteParquet(columns, rows.Select(r => columns.Select(c => Cell(r[c])).ToArray()).ToList(), prefix), rows.Count);
    }

    public static string? TryWriteList(JsonElement items, string[] columns)
    {
        if (!ShouldStore(items.GetArrayLength()) || columns.Length == 0) return null;
        var rows = new List<object?[]>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != columns.Length ||
                !columns.All(name => item.TryGetProperty(name, out _)))
                return null;
            rows.Add(columns.Select(c => Cell(item.GetProperty(c))).ToArray());
        }
        return WriteParquet(columns, rows, "items");
    }

    private static object? Cell(object? value)
    {
        if (value is null or string or int or long or double or bool) return value;
        var element = value is JsonElement json ? json : JsonSerializer.SerializeToElement(value);
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var number) => number,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => new JRaw(element.GetRawText())
        };
    }

    private static string WriteParquet(string[] columns, List<object?[]> rows, string prefix)
    {
        var path = Path.ChangeExtension(TempFiles.NewPath(prefix), ".parquet");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            ParquetTable.Write(stream, columns, rows);
            return path;
        }
        catch
        {
            stream.Dispose();
            File.Delete(path);
            throw;
        }
    }

    internal static bool IsTemporaryTable(string path) =>
        Path.GetDirectoryName(Path.GetFullPath(path)) == TempFiles.TempDir &&
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path).Split('_').Last(), "N", out _);

    public static IEnumerable<Dictionary<string, JsonElement>> ReadRows(string path, ISet<string>? fields)
    {
        for (int skip = 0; ; )
        {
            var page = Read(path, skip, ParquetTable.GroupSize, fields);
            foreach (var row in Records(page)) yield return row;
            skip += page.Rows.Count;
            if (skip >= page.Total) yield break;
        }
    }

    public static ParquetTable.Page Read(string path, int skip, int take, ISet<string>? fields = null)
    {
        if (!IsTemporaryTable(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Укажите временный resultFile PilotMCP.");
        using var stream = File.OpenRead(path);
        return ParquetTable.ReadFields(stream, skip, take, fields);
    }

    internal static string Query(string path, JsonElement[] steps, int skip, int take)
    {
        if (!IsTemporaryTable(path) || (!IsParquet(path) && !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Укажите временный resultFile PilotMCP.");

        using var json = new Newtonsoft.Json.JsonTextReader(new StringReader(JsonSerializer.Serialize(steps)))
            { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
        var plan = JArray.Load(json);
        using var stream = IsParquet(path) ? File.OpenRead(path) : null;
        var columns = stream == null ? TempFiles.ReadJsonl(path).FirstOrDefault()?.Keys.ToArray() ?? Array.Empty<string>()
            : ParquetTable.Read(stream, 0, 0).Columns;

        IEnumerable<object[]> Scan(string[] fields)
        {
            if (stream != null)
            {
                stream.Position = 0;
                foreach (var row in ParquetTable.Scan(stream, fields)) yield return row;
                yield break;
            }
            foreach (var row in TempFiles.ReadJsonl(path))
            {
                if (row.Count != columns.Length || !columns.All(row.ContainsKey))
                    throw new InvalidDataException("Для QueryFile нужны одинаковые поля во всех строках.");
                yield return fields.Select(c => Cell(row[c])!).ToArray();
            }
        }

        var table = DataSetOps.Query(columns, Scan, plan, out var total, skip, take);
        if (table.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != table.Columns.Length)
            throw new InvalidDataException("Укажите разные имена результатов через as.");
        return InspectTools.FitPage(Records(table.Columns, table.Rows).ToList(), total, skip);
    }

    public static IEnumerable<Dictionary<string, JsonElement>> Records(ParquetTable.Page page) =>
        Records(page.Columns, page.Rows);

    private static IEnumerable<Dictionary<string, JsonElement>> Records(string[] columns, IEnumerable<object[]> rows)
    {
        foreach (var row in rows)
        {
            var record = new Dictionary<string, JsonElement>();
            for (int i = 0; i < columns.Length; i++)
                record[columns[i]] = row[i] is JToken token
                    ? JsonSerializer.Deserialize<JsonElement>(token.ToString(Newtonsoft.Json.Formatting.None))
                    : JsonSerializer.SerializeToElement(row[i]);
            yield return record;
        }
    }
}
