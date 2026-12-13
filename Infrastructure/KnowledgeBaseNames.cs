using System.Text.RegularExpressions;

namespace PilotMCP;

/// <summary>
/// Имена файлов Pilot в базе знаний EzRag: <c>pilot/&lt;GUID объекта&gt;/&lt;имя файла&gt;</c>. По имени в результате поиска сразу видно,
/// какому объекту Pilot принадлежит найденный фрагмент (GUID можно передать в GetObject), а повторная загрузка того же файла
/// обновляет запись, а не создаёт дубликат.
/// </summary>
public static partial class KnowledgeBaseNames
{
    public const string Prefix = "pilot";

    /// <summary>Имя файла объекта в EzRag (папки через «/»).</summary>
    public static string For(Guid objectId, string fileName)
    {
        var clean = fileName.Replace('\\', '_').Replace('/', '_').Trim();
        return ObjectPrefix(objectId) + (clean.Length == 0 ? "file" : clean);
    }

    /// <summary>Начало имён всех файлов одного объекта.</summary>
    public static string ObjectPrefix(Guid objectId) => $"{Prefix}/{objectId:D}/";

    /// <summary>Файл принадлежит объекту <paramref name="objectId"/>?</summary>
    public static bool Belongs(string ezragName, Guid objectId) =>
        ezragName.StartsWith(ObjectPrefix(objectId), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Достаёт GUID объекта и имя файла из имени в EzRag или из строки результата поиска («pilot/…/файл.pdf, p. 5 · …»).
    /// </summary>
    public static bool TryParse(string? text, out Guid objectId, out string fileName)
    {
        objectId = Guid.Empty;
        fileName = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = NameRx().Match(text);
        if (!m.Success || !Guid.TryParse(m.Groups["guid"].Value, out objectId)) return false;
        fileName = m.Groups["file"].Value.Trim();
        return true;
    }

    /// <summary>Расширения из параметра инструмента («pdf, .docx;*.xps») в нижнем регистре без точки. Пусто: любые файлы.</summary>
    public static HashSet<string> ParseExtensions(string? text) =>
        (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.TrimStart('.', '*').ToLowerInvariant()).Where(e => e.Length > 0).ToHashSet();

    [GeneratedRegex(@"(?<![\w])pilot/(?<guid>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/(?<file>[^\r\n·]*?)(?:,\s*(?:p\.|стр\.)|\s+·|\r|\n|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NameRx();
}
