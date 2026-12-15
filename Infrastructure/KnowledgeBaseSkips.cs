using System.Text;

namespace PilotMCP;

/// <summary>Почему файл не пошёл в базу знаний как нечитаемый.</summary>
public enum KnowledgeBaseSkipReason
{
    /// <summary>Расширение из списка <see cref="KnowledgeBaseReadability"/>: EzRag такой формат не читает, файл даже не отправлялся.</summary>
    KnownBinary,

    /// <summary>EzRag уже получал этот файл и ответил <c>unsupported</c> (не знает формат, не нашёл текста, нет Docling или LibreOffice).</summary>
    EzRagUnsupported,

    /// <summary>EzRag уже получал этот файл и не смог его прочитать (<c>error</c>: битый файл, не ответила модель и т. п.).</summary>
    EzRagError,
}

/// <summary>Нечитаемый файл, пропущенный до подсчёта в лимит <c>maxFiles</c>. <see cref="Detail"/> — текст ошибки EzRag (для <see cref="KnowledgeBaseSkipReason.KnownBinary"/> пусто).</summary>
public sealed record KnowledgeBaseSkipped(string Name, KnowledgeBaseSkipReason Reason, string Detail);

/// <summary>
/// Форматы, которые EzRag не прочитает ни в какой настройке: контейнеры и бинарные данные без текста. Файлы с такими расширениями
/// <c>KnowledgeBaseIndexObject</c> даже не скачивает из Pilot: они не должны тратить ни лимит <c>maxFiles</c>, ни время.
/// Список короткий и осторожный: то, что EzRag читает (текст, код, Office, PDF, картинки, DXF/DWG, отчёты .repx/.frx),
/// сюда не попадает. Всё остальное решает сам EzRag: файл, который он не смог прочитать, получает статус <c>unsupported</c> или
/// <c>error</c> и при повторных вызовах тоже пропускается (см. <see cref="KnowledgeBaseQuota"/>).
/// Явное <c>extensions</c> в вызове (например <c>xps</c>) отправляет такие файлы всё равно.
/// </summary>
public static class KnowledgeBaseReadability
{
    private static readonly HashSet<string> Binary = new(StringComparer.OrdinalIgnoreCase)
    {
        // исполняемые файлы и библиотеки
        "exe", "dll", "msi", "sys", "ocx", "so", "dylib", "pdb", "apk",
        // архивы и образы дисков
        "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "cab", "iso", "img", "dmg", "jar", "war",
        // звук и видео
        "mp3", "wav", "flac", "aac", "ogg", "oga", "m4a", "wma", "mid", "midi",
        "mp4", "m4v", "avi", "mov", "mkv", "wmv", "webm", "mpg", "mpeg", "flv",
        // шрифты
        "ttf", "otf", "woff", "woff2",
        // базы данных
        "mdb", "accdb", "sqlite", "sqlite3",
        // бинарные форматы моделей и чертежей, у которых нет ни текстового слоя, ни читалки (DXF, DWG и IFC EzRag берёт сам)
        "rvt", "rfa", "nwd", "nwc", "skp", "3dm",
        // XPS: текст из него умеет доставать сам PilotMCP (GetDocumentText), а EzRag XPS не читает
        "xps",
    };

    /// <summary>Расширение (с точкой или без, любой регистр) из списка форматов, которые EzRag не читает.</summary>
    public static bool IsKnownUnreadable(string? extension)
    {
        var ext = (extension ?? "").TrimStart('.');
        return ext.Length > 0 && Binary.Contains(ext);
    }
}

/// <summary>Текст про пропущенные нечитаемые файлы для ответа <c>KnowledgeBaseIndexObject</c>.</summary>
public static class KnowledgeBaseSkipReport
{
    private const int MaxDetailLines = 10;

    /// <summary>
    /// Пустая строка, если пропущенных нет. <paramref name="truncated"/>: сбор остановился на лимите, и в отчёте только просмотренные
    /// до остановки файлы.
    /// </summary>
    public static string Describe(IReadOnlyList<KnowledgeBaseSkipped> skipped, bool truncated = false)
    {
        if (skipped.Count == 0) return "";

        var sb = new StringBuilder();
        sb.Append($"Нечитаемые файлы пропущены и в лимит maxFiles не входят: {skipped.Count}");
        sb.AppendLine(truncated ? " (среди просмотренных до остановки)." : ".");

        var binary = skipped.Where(s => s.Reason == KnowledgeBaseSkipReason.KnownBinary).ToList();
        if (binary.Count > 0)
        {
            var byExt = binary
                .GroupBy(s => Path.GetExtension(FileNameOf(s.Name)).TrimStart('.').ToLowerInvariant())
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key}: {g.Count()}");
            sb.AppendLine($"  - формат, который EzRag не читает, не отправлялись ({binary.Count}): {string.Join(", ", byExt)}.");
        }

        var failed = skipped.Where(s => s.Reason != KnowledgeBaseSkipReason.KnownBinary).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine($"  - EzRag уже пробовал их и не смог прочитать ({failed.Count}):");
            foreach (var s in failed.Take(MaxDetailLines))
            {
                var status = s.Reason == KnowledgeBaseSkipReason.EzRagUnsupported ? "unsupported" : "error";
                sb.AppendLine($"      - {FileNameOf(s.Name)}: {status}" + (s.Detail.Length > 0 ? $" — {Clip(s.Detail)}" : ""));
            }
            if (failed.Count > MaxDetailLines) sb.AppendLine($"      … и ещё {failed.Count - MaxDetailLines}.");
        }

        if (failed.Count > 0)
            sb.Append("Попробовать ещё раз то, что EzRag не смог прочитать (например, после запуска Docling или модели): retryUnreadable=true. ");
        if (binary.Count > 0)
            sb.Append("Формат из первого списка можно отправить всё равно, назвав его в extensions.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Ответ <c>KnowledgeBaseIndexObject</c>, когда загружать нечего: что из этого «уже в базе», что «нечитаемое», а что «ничего подходящего».
    /// </summary>
    /// <param name="objects">Сколько объектов просмотрено.</param>
    /// <param name="wanted">Расширения из параметра <c>extensions</c> (пусто: любые).</param>
    /// <param name="upToDate">Сколько файлов уже в базе без изменений.</param>
    public static string NothingToUpload(int objects, IReadOnlyCollection<string> wanted, int upToDate, IReadOnlyList<KnowledgeBaseSkipped> skipped, bool truncated = false)
    {
        string head;
        if (upToDate > 0 && skipped.Count > 0)
            head = $"Загружать нечего: без изменений уже в базе знаний {upToDate}, остальные подходящие файлы нечитаемые. Чтобы загрузить заново, вызовите с force=true.";
        else if (upToDate > 0)
            head = $"Все файлы уже в базе знаний (без изменений: {upToDate}), загружать нечего. Чтобы загрузить заново, вызовите с force=true.";
        else if (skipped.Count > 0)
            head = "Загружать нечего: все подходящие файлы нечитаемые.";
        else
            head = objects == 0 ? "Нечего загружать." : $"В объектах ({objects}) нет подходящих файлов" +
                (wanted.Count > 0 ? $" с расширениями {string.Join(", ", wanted)}." : ".");

        var report = Describe(skipped, truncated);
        return report.Length > 0 ? head + "\n" + report : head;
    }

    private static string FileNameOf(string name) =>
        KnowledgeBaseNames.TryParse(name, out _, out var file) && file.Length > 0 ? file : name;

    private static string Clip(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 160 ? line : line[..160] + "…";
    }
}
