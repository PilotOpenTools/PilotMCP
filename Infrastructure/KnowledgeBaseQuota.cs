namespace PilotMCP;

/// <summary>Что делать с очередным файлом при сборе выборки для <c>KnowledgeBaseIndexObject</c>.</summary>
public enum KnowledgeBaseVerdict
{
    /// <summary>Файл нужно загрузить (нового нет в базе, размер изменился, либо его просят повторить).</summary>
    Take,

    /// <summary>Файл уже в базе с тем же размером: пропустить, в лимит файлов за вызов он не входит.</summary>
    UpToDate,

    /// <summary>
    /// Файл нечитаемый: формат, который EzRag не читает, либо EzRag уже пробовал его (<c>unsupported</c> или <c>error</c>) и размер тот же.
    /// Пропустить, в лимит файлов за вызов он не входит; он попадает в отдельный отчёт (<see cref="KnowledgeBaseQuota.Skipped"/>).
    /// </summary>
    Unreadable,

    /// <summary>Лимит файлов за вызов исчерпан: сбор останавливается, остальное заберёт повторный вызов.</summary>
    Full,
}

/// <summary>
/// Лимит <c>maxFiles</c> считает только то, что действительно нужно загрузить. Уже загруженные и нечитаемые файлы в него не входят:
/// иначе повторный вызов каждый раз упирался бы в одни и те же первые файлы и «повторите вызов, чтобы взять остальные» не работало бы.
/// Чистый класс без обращений к Pilot и EzRag, чтобы проверять его тестами.
/// </summary>
public sealed class KnowledgeBaseQuota
{
    private readonly IReadOnlyDictionary<string, EzRagFile> _inBase;
    private readonly int _maxFiles;
    private readonly bool _force;
    private readonly bool _retryUnreadable;
    private readonly bool _skipKnownUnreadable;
    private readonly List<KnowledgeBaseSkipped> _skipped = new();

    /// <param name="inBase">Файлы, которые уже есть в EzRag, по имени в базе.</param>
    /// <param name="maxFiles">Сколько файлов можно взять за вызов.</param>
    /// <param name="force">Брать заново даже то, что уже в базе (в том числе то, что EzRag не смог прочитать).</param>
    /// <param name="retryUnreadable">Брать ещё раз то, что EzRag уже пробовал и не смог прочитать (такие файлы тратят лимит как обычные).</param>
    /// <param name="skipKnownUnreadable">Не брать файлы с расширениями из <see cref="KnowledgeBaseReadability"/>. Выключается, когда расширения названы явно.</param>
    public KnowledgeBaseQuota(IReadOnlyDictionary<string, EzRagFile> inBase, int maxFiles, bool force,
        bool retryUnreadable = false, bool skipKnownUnreadable = true)
    {
        _inBase = inBase ?? throw new ArgumentNullException(nameof(inBase));
        _maxFiles = maxFiles;
        _force = force;
        _retryUnreadable = retryUnreadable;
        _skipKnownUnreadable = skipKnownUnreadable;
    }

    /// <summary>Сколько файлов выбрано к загрузке.</summary>
    public int Taken { get; private set; }

    /// <summary>Сколько файлов пропущено как уже загруженные (среди просмотренных до остановки сбора).</summary>
    public int UpToDate { get; private set; }

    /// <summary>Нечитаемые файлы, пропущенные без траты лимита (среди просмотренных до остановки сбора).</summary>
    public IReadOnlyList<KnowledgeBaseSkipped> Skipped => _skipped;

    /// <summary>Решает судьбу файла. <paramref name="name"/> — имя в базе (<see cref="KnowledgeBaseNames.For"/>), <paramref name="size"/> — размер файла в Pilot.</summary>
    public KnowledgeBaseVerdict Offer(string name, long size)
    {
        // Известный нечитаемый формат: пропускаем раньше всего, даже при force: его нет смысла отправлять и ждать, что EzRag ответит unsupported.
        if (_skipKnownUnreadable && KnowledgeBaseReadability.IsKnownUnreadable(Path.GetExtension(name)))
        {
            _skipped.Add(new KnowledgeBaseSkipped(name, KnowledgeBaseSkipReason.KnownBinary, ""));
            return KnowledgeBaseVerdict.Unreadable;
        }

        if (!_force && _inBase.TryGetValue(name, out var existing) && existing.Size == size)
        {
            var reason = existing.Status switch
            {
                "unsupported" => KnowledgeBaseSkipReason.EzRagUnsupported,
                "error" => KnowledgeBaseSkipReason.EzRagError,
                _ => (KnowledgeBaseSkipReason?)null,
            };
            if (reason is null)
            {
                UpToDate++;
                return KnowledgeBaseVerdict.UpToDate;
            }
            if (!_retryUnreadable)
            {
                _skipped.Add(new KnowledgeBaseSkipped(name, reason.Value, existing.Error));
                return KnowledgeBaseVerdict.Unreadable;
            }
        }

        if (Taken >= _maxFiles) return KnowledgeBaseVerdict.Full;
        Taken++;
        return KnowledgeBaseVerdict.Take;
    }
}
