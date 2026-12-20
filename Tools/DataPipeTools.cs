using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace PilotMCP;

// =====================================================
// Transform-инструменты (файл → файл)
// =====================================================

[McpServerToolType]
public class TransformTools
{
    /// <summary>Вход не JSONL: закрываем и удаляем недописанный выход, возвращаем понятную ошибку.</summary>
    private static string BadJsonl(string inputFile, string outPath, StreamWriter writer, JsonException ex)
    {
        writer.Dispose();
        File.Delete(outPath);
        return ToolResult.Error($"Файл {inputFile} не является JSONL (одна JSON-запись на строку): {ex.Message}");
    }

    [McpServerTool, Description("Извлечь указанные поля из файла результатов. Создаёт новый файл только с выбранными колонками.")]
    public string ExtractFields(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile,
        [Description("Имена полей через запятую, например: name,id,created")] string fields,
        [Description("Путь к выходному файлу. Если пусто — создаётся автоматически.")] string? outputFile = null)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        var fieldNames = fields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fieldNames.Length == 0)
            return ToolResult.Error("Не указаны поля для извлечения.");

        if (outputFile != null && ResultTables.IsParquet(outputFile))
            return ToolResult.Error("Для этой операции укажите выходной файл JSONL.");
        var outPath = outputFile ?? TempFiles.NewPath("extract");
        if (QueryHelpers.PrepareOutput(inputFile, outPath) is { } pathError)
            return ToolResult.Error(pathError);
        int count = 0;

        using var writer = new StreamWriter(outPath, false, new UTF8Encoding(false));
        try
        {
            foreach (var row in TempFiles.ReadRows(inputFile, fieldNames))
            {
                // Поле, которого нет в записи, пишем как null: у всех строк один и тот же набор ключей.
                var extracted = new Dictionary<string, object?>();
                foreach (var f in fieldNames)
                    extracted[f] = row.TryGetValue(f, out var val) ? val : null;
                writer.WriteLine(JsonSerializer.Serialize(extracted));
                count++;
            }
        }
        catch (JsonException ex)
        {
            return BadJsonl(inputFile, outPath, writer, ex);
        }

        return ToolResult.File(outPath, count, fieldNames,
            $"Извлечено {fieldNames.Length} полей из {count} записей");
    }

    [McpServerTool, Description("Отфильтровать записи из файла результатов по значению поля. Создаёт новый файл с подходящими записями.")]
    public string FilterObjects(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile,
        [Description("Имя поля для фильтрации")] string field,
        [Description("Значение для сравнения (строковое сравнение, содержит)")] string value,
        [Description("Путь к выходному файлу. Если пусто — создаётся автоматически.")] string? outputFile = null)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        if (outputFile != null && ResultTables.IsParquet(outputFile))
            return ToolResult.Error("Для этой операции укажите выходной файл JSONL.");
        var outPath = outputFile ?? TempFiles.NewPath("filter");
        if (QueryHelpers.PrepareOutput(inputFile, outPath) is { } pathError)
            return ToolResult.Error(pathError);
        int count = 0;
        string[]? columns = null;

        using var writer = new StreamWriter(outPath, false, new UTF8Encoding(false));
        try
        {
            foreach (var row in TempFiles.ReadRows(inputFile))
            {
                columns ??= row.Keys.ToArray();
                if (row.TryGetValue(field, out var fieldVal))
                {
                    var strVal = fieldVal.ToString();
                    if (strVal.Contains(value, StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteLine(JsonSerializer.Serialize(row));
                        count++;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            return BadJsonl(inputFile, outPath, writer, ex);
        }

        return ToolResult.File(outPath, count, columns ?? Array.Empty<string>(),
            $"Найдено {count} записей где {field} содержит \"{value}\"");
    }

    [McpServerTool, Description("Извлечь значения одного поля из файла результатов и записать построчно в текстовый файл.")]
    public string ExtractFieldToText(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile,
        [Description("Имя поля")] string field,
        [Description("Путь к выходному текстовому файлу")] string outputFile)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        if (QueryHelpers.PrepareOutput(inputFile, outputFile) is { } pathError)
            return ToolResult.Error(pathError);
        int count = 0;
        using var writer = new StreamWriter(outputFile, false, new UTF8Encoding(false));
        try
        {
            foreach (var row in TempFiles.ReadRows(inputFile, new[] { field }))
            {
                if (row.TryGetValue(field, out var val))
                {
                    writer.WriteLine(val.ToString());
                    count++;
                }
            }
        }
        catch (JsonException ex)
        {
            return BadJsonl(inputFile, outputFile, writer, ex);
        }

        return ToolResult.Ok($"Записано {count} значений поля \"{field}\" в {outputFile}", new { field, count, outputFile });
    }
}

// =====================================================
// Inspect-инструменты (файл → маленький текст для модели)
// =====================================================

[McpServerToolType]
public class InspectTools
{
    [McpServerTool, Description("Читать страницы resultFile (GetChildren, GetObjectsToFile, GetTypes). Укажите inputFile, skip и take до 20. Для чтения таблиц используйте PreviewFile.")]
    public string PreviewFile(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile,
        [Description("Пропустить первых N записей")] int skip = 0,
        [Description("Показать N записей (макс 20)")] int take = 10,
        [Description("Имена полей верхнего уровня, например ['id','typeId','childrenCount']. По умолчанию все поля.")] string[]? fields = null)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        var selected = fields?.ToHashSet(StringComparer.Ordinal);
        if (selected != null && (selected.Count == 0 || selected.Any(string.IsNullOrWhiteSpace)))
            return ToolResult.Error("Укажите непустые имена полей или опустите fields.");

        take = Math.Clamp(take, 1, 20);
        int total;
        if (CodeModeTools.Enabled)
        {
            if (skip < 0) return ToolResult.Error("skip должен быть неотрицательным.");
            var items = new List<Dictionary<string, JsonElement>>(take);
            if (ResultTables.IsParquet(inputFile))
            {
                try
                {
                    var stored = ResultTables.Read(inputFile, skip, take, selected);
                    total = stored.Total;
                    items.AddRange(ResultTables.Records(stored));
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    return ToolResult.Error(ex.Message);
                }
            }
            else
            {
                total = TempFiles.CountLines(inputFile);
                foreach (var line in File.ReadLines(inputFile).Where(l => !string.IsNullOrWhiteSpace(l)).Skip(skip).Take(take))
                {
                    try
                    {
                        var row = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line);
                        if (row == null)
                            return ToolResult.Error($"Ожидается объект JSON в записи {skip + items.Count + 1}.");
                        items.Add(SelectFields(row, selected));
                    }
                    catch (JsonException)
                    {
                        return ToolResult.Error($"Некорректный JSON в записи {skip + items.Count + 1}.");
                    }
                }
            }
            return FitPage(items, total, skip);
        }
        total = TempFiles.CountLines(inputFile);
        skip = Math.Max(0, skip);
        if (skip >= total)
            return $"Записей в файле: {total}. skip={skip} за пределами файла.";
        var sb = new StringBuilder();
        sb.AppendLine($"Записей в файле: {total}. Показано {skip + 1}–{Math.Min(skip + take, total)}:");
        sb.AppendLine();

        int index = 0;
        try
        {
            foreach (var row in TempFiles.ReadRows(inputFile))
            {
                if (index < skip) { index++; continue; }
                if (index >= skip + take) break;

                sb.AppendLine($"[{index}] {JsonSerializer.Serialize(SelectFields(row, selected))}");
                index++;
            }
        }
        catch (JsonException ex)
        {
            return ToolResult.Error($"Файл {inputFile} не является JSONL: {ex.Message}");
        }

        if (skip + take < total)
            sb.AppendLine($"\n--- Ещё {total - skip - take} записей. Используйте skip={skip + take} ---");

        return sb.ToString();
    }

    [McpServerTool(ReadOnly = true), Description(
        "Отфильтровать и сгруппировать временный resultFile без чтения всех страниц в модель. " +
        "Пример steps: [{where:[{column:'childrenCount',op:'gt',value:0}]},{group:{by:['typeId'],aggs:[{op:'count'},{op:'sum',column:'childrenCount',as:'children'}]}}]. " +
        "Результат items, count, total, nextSkip.")]
    public string QueryFile(
        [Description("Исходный resultFile PilotMCP")] string inputFile,
        [Description("Массив шагов where (И), whereAny (ИЛИ), select (список полей), затем необязательный group. " +
            "Условия eq ne gt ge lt le contains startsWith endsWith in empty notEmpty. Агрегаты count countDistinct sum avg min max first list. Без by одна группа.")] JsonElement[] steps,
        [Description("Смещение результата, для следующей страницы используйте nextSkip")] int skip = 0,
        [Description("Число строк результата. Страница ограничена 20 строками.")] int take = 20)
    {
        if (skip < 0 || take < 1) return ToolResult.Error("Нужны skip >= 0 и take >= 1.");
        take = Math.Min(take, 20);
        if (steps == null || steps.Length == 0) return ToolResult.Error("Укажите steps.");
        try
        {
            return ResultTables.Query(inputFile, steps, skip, take);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or InvalidCastException
            or Newtonsoft.Json.JsonException or JsonException or NetIntelligentChat.Core.Tools.ToolFailure or OverflowException or FormatException)
        {
            return ToolResult.Error(ex.Message);
        }
    }

    internal static string FitPage(List<Dictionary<string, JsonElement>> items, int total, int skip)
    {
        while (true)
        {
            var page = ToolResult.Page(items.ToArray(), total, skip);
            if (page.Length <= CodeModeTools.MaxToolResultChars) return page;
            if (items.Count <= 1)
                return ToolResult.Error("Запись превышает лимит Code Mode. Выберите меньше полей через fields в PreviewFile или select в QueryFile.");
            items.RemoveRange(items.Count / 2, items.Count - items.Count / 2);
        }
    }

    private static Dictionary<string, JsonElement> SelectFields(Dictionary<string, JsonElement> row, HashSet<string>? fields) =>
        fields == null ? row : row.Where(p => fields.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);

    [McpServerTool, Description(
        "Прочитать текстовый файл (или его часть). Для resultFile используйте PreviewFile или QueryFile. Используйте для чтения файлов сохранённых другими инструментами " +
        "(GetAttribute, GetReport, ExportCsv и др.). Поддерживает пагинацию через offset/limit.")]
    public string ReadFile(
        [Description("Путь к файлу")] string filePath,
        [Description("Смещение в символах от начала (0 = с начала)")] int offset = 0,
        [Description("Макс. символов для чтения (0 = весь файл, по умолчанию 10000)")] int limit = 10000)
    {
        if (!File.Exists(filePath))
            return ToolResult.Error($"Файл не найден: {filePath}");

        if (ResultTables.IsParquet(filePath))
            return ToolResult.Error("Для Parquet используйте PreviewFile.");
        if (!CodeModeTools.Enabled) offset = Math.Max(0, offset);
        var content = File.ReadAllText(filePath, Encoding.UTF8);
        var totalLength = content.Length;
        if (CodeModeTools.Enabled)
        {
            if (offset < 0 || limit < 0) return ToolResult.Error("offset и limit должны быть неотрицательными.");
            var length = Math.Min(Math.Max(0, totalLength - offset), limit == 0 ? totalLength : limit);
            return ToolResult.Data(new
            {
                filePath, totalLength, offset, text = length == 0 ? "" : content.Substring(offset, length),
                nextOffset = offset + length < totalLength ? offset + length : (int?)null
            });
        }

        if (offset >= totalLength)
            return ToolResult.Ok($"Файл {totalLength} символов, смещение {offset} за пределами файла.");

        var chunk = limit > 0
            ? content.Substring(offset, Math.Min(limit, totalLength - offset))
            : content.Substring(offset);

        var sb = new StringBuilder();
        sb.AppendLine($"Файл: {Path.GetFileName(filePath)} ({totalLength} символов)");
        if (offset > 0 || (limit > 0 && offset + limit < totalLength))
            sb.AppendLine($"Показано: {offset}–{offset + chunk.Length} из {totalLength}");
        sb.AppendLine();
        sb.Append(chunk);

        if (limit > 0 && offset + limit < totalLength)
            sb.AppendLine($"\n\n--- Ещё {totalLength - offset - chunk.Length} символов. Используйте offset={offset + chunk.Length} ---");

        return ToolResult.Ok(sb.ToString());
    }

    [McpServerTool, Description("Посчитать количество записей в файле результатов.")]
    public string CountFile(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        var count = TempFiles.CountLines(inputFile);
        return ToolResult.Ok($"В файле {count} записей.", new { inputFile, count });
    }
}

// =====================================================
// Export-инструменты (файл → итоговый формат)
// =====================================================

[McpServerToolType]
public class ExportTools
{
    [McpServerTool, Description("Экспортировать файл результатов в CSV.")]
    public string ExportCsv(
        [Description("Файл результатов (JSONL или Parquet)")] string inputFile,
        [Description("Путь к выходному CSV файлу")] string outputFile,
        [Description("Колонки через запятую. Если пусто — все колонки.")] string? columns = null,
        [Description("Разделитель (по умолчанию ;)")] string separator = ";")
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        if (QueryHelpers.PrepareOutput(inputFile, outputFile) is { } pathError)
            return ToolResult.Error(pathError);
        if (string.IsNullOrEmpty(separator))
            return ToolResult.Error("Разделитель не может быть пустым.");

        string[]? columnNames = columns?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int count = 0;

        using var writer = new StreamWriter(outputFile, false, new UTF8Encoding(true));
        try
        {
            if (columnNames == null || columnNames.Length == 0)
            {
                // Колонки — объединение ключей всех записей: ExtractFields/FilterObjects дают строки с разными наборами полей.
                var keys = new List<string>();
                var seen = new HashSet<string>();
                foreach (var row in TempFiles.ReadRows(inputFile))
                    foreach (var k in row.Keys)
                        if (seen.Add(k)) keys.Add(k);
                columnNames = keys.ToArray();
            }

            if (columnNames.Length > 0)
            {
                writer.WriteLine(string.Join(separator, columnNames.Select(c => QueryHelpers.CsvEscape(c, separator))));
                foreach (var row in TempFiles.ReadRows(inputFile, columnNames))
                {
                    var values = columnNames.Select(c =>
                        row.TryGetValue(c, out var val) ? QueryHelpers.CsvEscape(val.ToString(), separator) : "");
                    writer.WriteLine(string.Join(separator, values));
                    count++;
                }
            }
        }
        catch (JsonException ex)
        {
            writer.Dispose();
            File.Delete(outputFile);
            return ToolResult.Error($"Файл {inputFile} не является JSONL (одна JSON-запись на строку): {ex.Message}");
        }

        return ToolResult.Ok($"Экспортировано {count} записей в CSV: {outputFile}", new { count, outputFile });
    }

    [McpServerTool, Description("Скопировать файл результатов в указанное место (переименовать/сохранить).")]
    public string SaveResult(
        [Description("Путь к файлу результатов")] string inputFile,
        [Description("Путь для сохранения")] string outputFile)
    {
        if (!File.Exists(inputFile))
            return ToolResult.Error($"Файл не найден: {inputFile}");

        var dir = Path.GetDirectoryName(outputFile);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.Copy(inputFile, outputFile, overwrite: true);
        return ToolResult.Ok($"Файл сохранён: {outputFile}", new { outputFile });
    }
}
