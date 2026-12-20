using System.Text.Json;
using System.Text.Json.Serialization;

namespace PilotMCP;

/// <summary>
/// Стандартизированный результат работы инструмента.
/// Для массовых выборок возвращаются метаданные файла результатов.
/// </summary>
public class ToolResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("resultFile")]
    public string? ResultFile { get; set; }

    [JsonPropertyName("format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Format { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("columns")]
    public string[]? Columns { get; set; }

    public override string ToString() => JsonSerializer.Serialize(this, JsonCtx.Default.ToolResult);

    public static string Ok(string message) =>
        new ToolResult { Message = message }.ToString();

    // Классический MCP сохраняет прежнюю форму ответа. В скриптах поля доступны напрямую.
    private static readonly JsonSerializerOptions DataOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static string Data(object fields, string? message = null)
    {
        var result = JsonSerializer.SerializeToNode(fields, DataOptions)!.AsObject();
        result.Add("status", "ok");
        if (message != null) result.Add("message", message);
        return result.ToJsonString();
    }

    internal static string Ok(string message, object fields) =>
        CodeModeTools.Enabled ? Data(fields, message) : Ok(message);

    internal static string Items<T>(IEnumerable<T> values)
    {
        var items = values.ToArray();
        var result = JsonSerializer.SerializeToElement(new { status = "ok", count = items.Length, items }, DataOptions);
        var json = result.GetRawText();
        if (json.Length <= CodeModeTools.MaxToolResultChars) return json;

        // Длинный список читается так же, как массовый запрос, без потери строк.
        var list = result.GetProperty("items");
        if (ResultTables.ShouldStore(list.GetArrayLength()) && list[0].ValueKind == JsonValueKind.Object)
        {
            var names = list[0].EnumerateObject().Select(p => p.Name).ToArray();
            var file = ResultTables.TryWriteList(list, names);
            if (file != null) return File(file, items.Length, names, "Большой список. Читайте через PreviewFile.");
        }

        var path = TempFiles.NewPath("items");
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using var writer = new StreamWriter(path, false, System.Text.Encoding.UTF8);
        foreach (var item in list.EnumerateArray())
        {
            var row = item.ValueKind == JsonValueKind.Object
                ? item : JsonSerializer.SerializeToElement(new { value = item });
            foreach (var property in row.EnumerateObject()) columns.Add(property.Name);
            writer.WriteLine(row.GetRawText());
        }
        return File(path, items.Length, columns.ToArray(), "Большой список. Читайте через PreviewFile.");
    }

    internal static string Page<T>(T[] items, int total, int skip) =>
        Data(new { items, count = items.Length, total, skip,
            nextSkip = items.Length > 0 && skip < total - items.Length ? skip + items.Length : (int?)null });


    public static string Error(string message) =>
        new ToolResult { Status = "error", Message = message }.ToString();

    public static string File(string path, int count, string[] columns, string message) =>
        new ToolResult
        {
            ResultFile = path,
            Format = CodeModeTools.Enabled ? (ResultTables.IsParquet(path) ? "parquet" : "jsonl") : null,
            Count = count,
            Columns = columns,
            Message = message
        }.ToString();
}

/// <summary>
/// Управление временными файлами результатов.
/// Поддерживает JSONL и внутренние таблицы Parquet.
/// </summary>
public static class TempFiles
{
    internal static readonly string TempDir = Path.Combine(Path.GetTempPath(), "pilot-mcp");

    private static readonly TimeSpan MaxFileAge = TimeSpan.FromHours(24);

    static TempFiles()
    {
        Directory.CreateDirectory(TempDir);
        CleanupOldFiles();
    }

    /// <summary>
    /// Удаляет временные файлы старше MaxFileAge.
    /// </summary>
    private static void CleanupOldFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow - MaxFileAge;
            foreach (var file in Directory.EnumerateFiles(TempDir, "*.jsonl")
                .Concat(Directory.EnumerateFiles(TempDir, "*.parquet").Where(ResultTables.IsTemporaryTable)))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* файл может быть занят */ }
            }
        }
        catch { /* не критично — очистка best-effort */ }
    }

    public static string NewPath(string prefix = "result")
    {
        return Path.Combine(TempDir, $"{prefix}_{Guid.NewGuid():N}.jsonl");
    }

    /// <summary>
    /// Пишет коллекцию объектов в JSONL-файл.
    /// objectMapper преобразует каждый объект в Dictionary для сериализации.
    /// Возвращает (путь, количество записей).
    /// </summary>
    public static (string path, int count) WriteJsonl<T>(
        IEnumerable<T> items,
        Func<T, Dictionary<string, object>> objectMapper,
        string prefix = "result")
    {
        var path = NewPath(prefix);
        int count = 0;

        using var writer = new StreamWriter(path, false, System.Text.Encoding.UTF8);
        foreach (var item in items)
        {
            var dict = objectMapper(item);
            var json = JsonSerializer.Serialize(dict, JsonCtx.Default.DictionaryStringObject);
            writer.WriteLine(json);
            count++;
        }

        return (path, count);
    }

    internal static IEnumerable<Dictionary<string, JsonElement>> ReadRows(string path, string[]? fields = null)
    {
        if (!ResultTables.IsParquet(path)) return ReadJsonl(path);
        return ResultTables.ReadRows(path, fields?.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Читает JSONL-файл построчно, возвращая Dictionary на каждую строку.
    /// </summary>
    public static IEnumerable<Dictionary<string, JsonElement>> ReadJsonl(string path)
    {
        foreach (var line in System.IO.File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line);
            if (dict != null)
                yield return dict;
        }
    }

    /// <summary>
    /// Считает количество строк в файле результатов.
    /// </summary>
    public static int CountLines(string path)
    {
        if (!System.IO.File.Exists(path)) return 0;
        if (ResultTables.IsParquet(path)) return ResultTables.Read(path, 0, 0).Total;
        int count = 0;
        foreach (var line in System.IO.File.ReadLines(path))
        {
            if (!string.IsNullOrWhiteSpace(line)) count++;
        }
        return count;
    }
}

[JsonSerializable(typeof(ToolResult))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(Guid))]
internal partial class JsonCtx : JsonSerializerContext
{
}
