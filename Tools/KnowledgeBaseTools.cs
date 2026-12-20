using Ascon.Pilot.DataClasses;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;

namespace PilotMCP;

/// <summary>
/// Файлы Pilot в базе знаний EzRag. Регистрируются только если заданы EZRAG_URL и EZRAG_KEY (см. Program.cs), поэтому атрибута
/// <c>[McpServerToolType]</c> у класса нет: иначе WithToolsFromAssembly добавил бы его всем. Поиск и чтение найденного делает сам
/// EzRag через свой MCP-сервер, а здесь только то, что требует доступа к Pilot: положить файлы объектов в базу, посмотреть, как
/// они проиндексировались, и убрать их. Имя файла в EzRag — <c>pilot/&lt;GUID объекта&gt;/&lt;файл&gt;</c> (см. <see cref="KnowledgeBaseNames"/>).
/// </summary>
public class KnowledgeBaseTools
{
    private const int MaxObjectsScanned = 20000;
    private const int GetObjectsBatchSize = 500;
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "pilot-mcp");

    private readonly PilotConnection _connection;
    private readonly EzRagClient _ezrag;

    public KnowledgeBaseTools(PilotConnection connection, EzRagClient ezrag)
    {
        _connection = connection;
        _ezrag = ezrag;
    }

    [McpServerTool, Description(
        "Положить файлы объекта Pilot в базу знаний EzRag и запустить индексацию. Имя файла в базе: pilot/<GUID объекта>/<файл>, так что в результатах " +
        "поиска EzRag по имени видно, какому объекту Pilot принадлежит фрагмент (GUID годится для GetObject). Повторный вызов обновляет изменённые файлы " +
        "и пропускает те, что уже в базе с тем же размером (force=true загружает все заново; EzRag не создаёт дубликатов). " +
        "Файлы, которые EzRag не читает (архивы, исполняемые файлы, звук и видео, XPS и т. п., а также то, на чём EzRag уже споткнулся: статус unsupported или error), " +
        "пропускаются и в лимит maxFiles не входят: ответ перечисляет их отдельно. Индексация идёт на стороне EzRag и занимает время: прогресс покажет KnowledgeBaseStatus. " +
        "Не работает при PILOT_READONLY.")]
    public Task<string> KnowledgeBaseIndexObject(
        [Description("GUID объекта Pilot (документа или папки)")] string objectId,
        [Description("true: взять и файлы всех вложенных объектов (папка с документами). По умолчанию только файлы самого объекта")] bool recursive = false,
        [Description("Сколько файлов взять за один вызов (1-300). Если файлов больше, повторите вызов: загруженное пропускается")] int maxFiles = 30,
        [Description("Только файлы с этими расширениями, через запятую, например pdf,docx,xlsx. Пусто: все файлы, кроме тех форматов, которые EzRag не читает. Названное здесь расширение отправляется всегда")] string extensions = "",
        [Description("true: загрузить заново даже то, что уже есть в базе с тем же размером (и то, что EzRag не смог прочитать)")] bool force = false,
        [Description("true: ещё раз попробовать файлы, которые EzRag уже не смог прочитать (unsupported или error), например после запуска Docling или модели. Такие файлы тратят лимит maxFiles как обычные")] bool retryUnreadable = false)
    {
        return ToolRunner.RunWriteAsync(_connection, "KnowledgeBaseIndexObject",
            $"obj={objectId}, recursive={recursive}, max={maxFiles}, ext={extensions}, force={force}, retry={retryUnreadable}", async () =>
        {
            if (!Guid.TryParse(objectId, out var root))
                return ToolResult.Error($"Некорректный GUID: {objectId}");
            maxFiles = Math.Clamp(maxFiles, 1, 300);
            var wanted = KnowledgeBaseNames.ParseExtensions(extensions);

            var rootObjects = await _connection.ServerApi.GetObjectsAsync(new[] { root });
            if (rootObjects == null || rootObjects.Count == 0)
                return ToolResult.Error($"Объект {objectId} не найден.");
            if (rootObjects[0].StateInfo?.State == ObjectState.InRecycleBin)
                return ToolResult.Error($"Объект {objectId} в корзине.");

            // Что уже в базе, нужно знать до обхода: лимит maxFiles считает только то, что надо загрузить, а уже загруженное и нечитаемое
            // в него не входит (KnowledgeBaseQuota). Явно названные расширения отправляются даже из списка нечитаемых форматов.
            var before = (await _ezrag.ListFilesAsync()).ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
            var quota = new KnowledgeBaseQuota(before, maxFiles, force, retryUnreadable, skipKnownUnreadable: wanted.Count == 0);
            var found = await CollectAsync(rootObjects[0], recursive, maxFiles, wanted, quota: quota);
            var unreadable = KnowledgeBaseSkipReport.Describe(quota.Skipped, found.Truncated);
            if (found.Files.Count == 0)
                return ToolResult.Ok(KnowledgeBaseSkipReport.NothingToUpload(found.Objects, wanted, quota.UpToDate, quota.Skipped, found.Truncated));

            var report = new List<string>();
            var uploadedIds = new List<long>();
            int added = 0, replaced = 0, skipped = 0, failed = 0;
            foreach (var item in found.Files)
            {
                var name = KnowledgeBaseNames.For(item.ObjectId, item.File.Name);
                var temp = Path.Combine(TempDir, $"doc_kb_{Guid.NewGuid():N}{Path.GetExtension(item.File.Name)}");
                try
                {
                    Helpers.DownloadToFile(_connection.FileApi, item.File.Body.Id, temp);
                    await using var stream = File.OpenRead(temp);
                    var result = await _ezrag.UploadAsync(name, stream);
                    if (!result.Ok)
                    {
                        failed++;
                        report.Add($"  - {item.File.Name}: {result.Error}");
                        continue;
                    }
                    uploadedIds.Add(result.Id);
                    if (result.Replaced) replaced++;
                    else if (before.ContainsKey(result.Name)) skipped++;
                    else added++;
                }
                catch (EzRagException)
                {
                    throw; // EzRag недоступен или не принял ключ: дальше идти нет смысла, текст ошибки уже понятный
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    failed++;
                    report.Add($"  - {item.File.Name}: {ex.Message}");
                }
                finally
                {
                    TryDelete(temp);
                }
            }

            // Всё, что EzRag ещё не взял в очередь (новое, заменённое, прежняя ошибка), ставим на индексацию.
            var queued = 0;
            if (uploadedIds.Count > 0)
            {
                var ids = new HashSet<long>(uploadedIds);
                var toIndex = (await _ezrag.ListFilesAsync()).Where(f => ids.Contains(f.Id) && (f.Status is "uploaded" or "error")).Select(f => f.Id).ToList();
                queued = await _ezrag.IndexAsync(toIndex);
            }

            var sb = new StringBuilder();
            sb.Append($"Файлов в выборке: {found.Files.Count}{(found.Truncated ? " (выборка обрезана, повторите вызов, чтобы взять остальные)" : "")}. ");
            sb.Append($"Добавлено: {added}, заменено: {replaced}, пропущено как уже загруженные: {skipped + quota.UpToDate}, ошибок: {failed}. ");
            sb.Append(queued > 0 ? $"На индексацию поставлено: {queued}. " : "Индексировать нечего. ");
            if (uploadedIds.Count > 0) sb.Append($"Состояние: KnowledgeBaseStatus(objectId=\"{root}\"). Искать по базе нужно через MCP-сервер EzRag.");
            if (report.Count > 0) sb.Append("\nНе загружены:\n" + string.Join("\n", report));
            if (unreadable.Length > 0) sb.Append("\n" + unreadable);
            return ToolResult.Ok(sb.ToString().Trim(), new
            {
                objectId, added, replaced, skipped = skipped + quota.UpToDate, failed, queued, found.Truncated
            });
        });
    }

    [McpServerTool, Description(
        "Показать, как файлы Pilot проиндексировались в базе знаний EzRag: состояние каждого файла (indexed, queued, error, unsupported), " +
        "число фрагментов и страниц, ошибки. Без objectId: сводка по всем файлам Pilot в базе. Объекты, которых уже нет в Pilot, помечены.")]
    public Task<string> KnowledgeBaseStatus(
        [Description("GUID объекта Pilot. Пусто: все файлы Pilot в базе знаний")] string objectId = "")
    {
        return ToolRunner.RunAsync(_connection, "KnowledgeBaseStatus", $"obj={objectId}", async () =>
        {
            Guid? only = null;
            if (!string.IsNullOrWhiteSpace(objectId))
            {
                if (!Guid.TryParse(objectId, out var g)) return ToolResult.Error($"Некорректный GUID: {objectId}");
                only = g;
            }

            var mine = new List<(Guid Object, EzRagFile File)>();
            foreach (var f in await _ezrag.ListFilesAsync())
            {
                if (!KnowledgeBaseNames.TryParse(f.Name, out var id, out _)) continue;
                if (only is { } wanted && wanted != id) continue;
                mine.Add((id, f));
            }
            if (CodeModeTools.Enabled)
                return ToolResult.Items(mine.Select(item => new
                {
                    objectId = item.Object, item.File.Name, item.File.Status, item.File.Stage,
                    item.File.Chunks, item.File.Pages, item.File.Error
                }));
            if (mine.Count == 0)
                return ToolResult.Ok(only == null ? "Файлов Pilot в базе знаний нет." : $"Файлов объекта {only} в базе знаний нет. Загрузить: KnowledgeBaseIndexObject.");

            var names = await ObjectNamesAsync(mine.Select(m => m.Object).Distinct().Take(100).ToArray());
            var sb = new StringBuilder();
            var byStatus = mine.GroupBy(m => m.File.Status).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}");
            sb.AppendLine($"Файлов Pilot в базе знаний: {mine.Count} ({string.Join(", ", byStatus)}).");
            foreach (var group in mine.GroupBy(m => m.Object).Take(50))
            {
                sb.AppendLine();
                sb.AppendLine($"Объект {group.Key}: {names.GetValueOrDefault(group.Key, "—")}");
                foreach (var (_, f) in group.OrderBy(x => x.File.Name))
                {
                    KnowledgeBaseNames.TryParse(f.Name, out _, out var fileName);
                    var detail = f.Status is "error" or "unsupported" ? (f.Error.Length > 0 ? $" — {f.Error}" : "")
                        : f.Status == "indexed" ? $" ({f.Chunks} фрагм." + (f.Pages > 0 ? $", {f.Pages} стр." : "") + ")"
                        : f.Stage.Length > 0 ? $" ({f.Stage})" : "";
                    sb.AppendLine($"  - {fileName}: {f.Status}{detail}");
                }
            }
            if (mine.Select(m => m.Object).Distinct().Count() > 50) sb.AppendLine("\n… показаны первые 50 объектов.");
            return ToolResult.Ok(sb.ToString().TrimEnd());
        });
    }

    [McpServerTool, Description(
        "Убрать файлы объекта Pilot из базы знаний EzRag (в Pilot ничего не меняется). recursive=true убирает и файлы вложенных объектов. " +
        "Если объект уже удалён из Pilot, его файлы всё равно можно убрать по GUID (recursive тогда не нужен). Не работает при PILOT_READONLY.")]
    public Task<string> KnowledgeBaseRemoveObject(
        [Description("GUID объекта Pilot")] string objectId,
        [Description("true: убрать и файлы всех вложенных объектов")] bool recursive = false)
    {
        return ToolRunner.RunWriteAsync(_connection, "KnowledgeBaseRemoveObject", $"obj={objectId}, recursive={recursive}", async () =>
        {
            if (!Guid.TryParse(objectId, out var root))
                return ToolResult.Error($"Некорректный GUID: {objectId}");

            var targets = new HashSet<Guid> { root };
            if (recursive)
            {
                var rootObjects = await _connection.ServerApi.GetObjectsAsync(new[] { root });
                if (rootObjects == null || rootObjects.Count == 0)
                    return ToolResult.Error($"Объект {objectId} не найден в Pilot, обход вложенных невозможен. Уберите его файлы без recursive.");
                var found = await CollectAsync(rootObjects[0], true, int.MaxValue, new HashSet<string>(), includeRecycled: true);
                foreach (var id in found.ObjectIds) targets.Add(id);
            }

            var ids = (await _ezrag.ListFilesAsync())
                .Where(f => KnowledgeBaseNames.TryParse(f.Name, out var owner, out _) && targets.Contains(owner))
                .Select(f => f.Id).ToList();
            if (ids.Count == 0)
                return ToolResult.Ok("В базе знаний нет файлов этого объекта.", new { objectId, deleted = 0 });
            var deleted = await _ezrag.DeleteAsync(ids);
            return ToolResult.Ok($"Убрано из базы знаний файлов: {deleted}" + (recursive ? $" (объектов проверено: {targets.Count})" : "") + ". В Pilot ничего не изменено.", new { objectId, deleted });
        });
    }

    // ---- обход объектов ----

    private sealed record Candidate(Guid ObjectId, DFile File);

    private sealed record Collected(List<Candidate> Files, List<Guid> ObjectIds, int Objects, bool Truncated);

    /// <summary>Файлы объекта и (при recursive) всех вложенных, не больше <paramref name="maxFiles"/>. Удалённые файлы и объекты из корзины пропускаются.</summary>
    private async Task<Collected> CollectAsync(DObject root, bool recursive, int maxFiles, HashSet<string> extensions, bool includeRecycled = false, KnowledgeBaseQuota? quota = null)
    {
        var files = new List<Candidate>();
        var objectIds = new List<Guid>();
        var seen = new HashSet<Guid> { root.Id };
        var queue = new Queue<DObject>();
        queue.Enqueue(root);
        var scanned = 0;
        var truncated = false;

        while (queue.Count > 0 && !truncated)
        {
            var obj = queue.Dequeue();
            if (!includeRecycled && obj.StateInfo?.State == ObjectState.InRecycleBin) continue;
            scanned++;
            objectIds.Add(obj.Id);

            foreach (var file in obj.ActualFileSnapshot.Files)
            {
                if (file.IsDeleted || file.Body.Size == 0) continue;
                if (extensions.Count > 0 && !extensions.Contains(Path.GetExtension(file.Name).TrimStart('.').ToLowerInvariant())) continue;
                if (quota != null)
                {
                    // Уже загруженные и нечитаемые файлы пропускаем, не тратя на них лимит; остановка, когда набралось maxFiles нужных.
                    var verdict = quota.Offer(KnowledgeBaseNames.For(obj.Id, file.Name), file.Body.Size);
                    if (verdict is KnowledgeBaseVerdict.UpToDate or KnowledgeBaseVerdict.Unreadable) continue;
                    if (verdict == KnowledgeBaseVerdict.Full) { truncated = true; break; }
                }
                else if (files.Count >= maxFiles) { truncated = true; break; }
                files.Add(new Candidate(obj.Id, file));
            }
            if (truncated || !recursive) continue;
            if (scanned >= MaxObjectsScanned) { truncated = true; break; }

            var childIds = obj.Children.Select(c => c.ObjectId).Where(seen.Add).ToArray();
            foreach (var batch in childIds.Chunk(GetObjectsBatchSize))
            {
                var children = await _connection.ServerApi.GetObjectsAsync(batch);
                if (children == null) continue;
                foreach (var child in children) queue.Enqueue(child);
            }
        }
        return new Collected(files, objectIds, scanned, truncated);
    }

    private async Task<Dictionary<Guid, string>> ObjectNamesAsync(Guid[] ids)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var batch in ids.Chunk(GetObjectsBatchSize))
        {
            var objects = await _connection.ServerApi.GetObjectsAsync(batch);
            if (objects == null) continue;
            foreach (var obj in objects)
            {
                var title = Helpers.GetDisplayName(obj, _connection.Metadata);
                result[obj.Id] = obj.StateInfo?.State == ObjectState.InRecycleBin ? $"{title} [в корзине Pilot]" : title;
            }
        }
        foreach (var id in ids)
            result.TryAdd(id, "[объект не найден в Pilot: удалён или нет доступа]");
        return result;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".part")) File.Delete(path + ".part");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ToolLogger.Log("KnowledgeBaseTools", "temp", $"Не удалось удалить {path}: {ex.Message}");
        }
    }
}
