namespace PilotMCP;

/// <summary>Что делать с очередным файлом при сборе выборки для <c>KnowledgeBaseIndexObject</c>.</summary>
public enum KnowledgeBaseVerdict
{
    /// <summary>Файл нужно загрузить (нового нет в базе, размер изменился или прошлая попытка кончилась ошибкой).</summary>
    Take,

    /// <summary>Файл уже в базе с тем же размером: пропустить, в лимит файлов за вызов он не входит.</summary>
    UpToDate,

    /// <summary>Лимит файлов за вызов исчерпан: сбор останавливается, остальное заберёт повторный вызов.</summary>
    Full,
}

/// <summary>
/// Лимит <c>maxFiles</c> считает только то, что действительно нужно загрузить. Уже загруженные файлы в него не входят: иначе повторный
/// вызов каждый раз упирался бы в одни и те же первые файлы и «повторите вызов, чтобы взять остальные» не работало бы.
/// Чистый класс без обращений к Pilot и EzRag, чтобы проверять его тестами.
/// </summary>
public sealed class KnowledgeBaseQuota
{
    private readonly IReadOnlyDictionary<string, EzRagFile> _inBase;
    private readonly int _maxFiles;
    private readonly bool _force;

    public KnowledgeBaseQuota(IReadOnlyDictionary<string, EzRagFile> inBase, int maxFiles, bool force)
    {
        _inBase = inBase ?? throw new ArgumentNullException(nameof(inBase));
        _maxFiles = maxFiles;
        _force = force;
    }

    /// <summary>Сколько файлов выбрано к загрузке.</summary>
    public int Taken { get; private set; }

    /// <summary>Сколько файлов пропущено как уже загруженные (среди просмотренных до остановки сбора).</summary>
    public int UpToDate { get; private set; }

    /// <summary>Решает судьбу файла. <paramref name="name"/> — имя в базе (<see cref="KnowledgeBaseNames.For"/>), <paramref name="size"/> — размер файла в Pilot.</summary>
    public KnowledgeBaseVerdict Offer(string name, long size)
    {
        if (!_force && _inBase.TryGetValue(name, out var existing) && existing.Size == size && existing.Status != "error")
        {
            UpToDate++;
            return KnowledgeBaseVerdict.UpToDate;
        }

        if (Taken >= _maxFiles) return KnowledgeBaseVerdict.Full;
        Taken++;
        return KnowledgeBaseVerdict.Take;
    }
}
