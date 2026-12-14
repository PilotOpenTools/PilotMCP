using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PilotMCP;

/// <summary>
/// Подключение к серверу EzRag (https://github.com/mahach666/EzRag): адрес и ключ доступа из переменных окружения
/// <c>EZRAG_URL</c> и <c>EZRAG_KEY</c>. Если они не заданы, инструменты базы знаний не регистрируются.
/// </summary>
public sealed record EzRagSettings(Uri BaseUrl, string Key)
{
    public const string UrlVariable = "EZRAG_URL";
    public const string KeyVariable = "EZRAG_KEY";

    /// <summary>
    /// Разбирает адрес и ключ. Адрес можно дать как <c>localhost:8765</c>, <c>http://host:8765</c> или адрес MCP
    /// <c>http://host:8765/mcp</c>: на выходе всегда корень сервера. Без адреса и без ключа настроек нет (это не ошибка).
    /// </summary>
    public static EzRagSettings? Parse(string? url, string? key, out string? problem)
    {
        problem = null;
        var hasUrl = !string.IsNullOrWhiteSpace(url);
        var hasKey = !string.IsNullOrWhiteSpace(key);
        if (!hasUrl && !hasKey) return null;
        if (!hasUrl) { problem = $"{KeyVariable} задан, а {UrlVariable} нет."; return null; }
        if (!hasKey) { problem = $"{UrlVariable} задан, а {KeyVariable} нет: ключ доступа есть на вкладке «Подключение» страницы EzRag."; return null; }

        var text = url!.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))
        {
            problem = $"{UrlVariable}: «{url}» не похоже на веб-адрес, например http://localhost:8765.";
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        var root = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, path.Length == 0 ? "/" : path + "/").Uri;
        return new EzRagSettings(root, key!.Trim());
    }

    public static EzRagSettings? FromEnvironment(out string? problem) =>
        Parse(Environment.GetEnvironmentVariable(UrlVariable), Environment.GetEnvironmentVariable(KeyVariable), out problem);
}

/// <summary>Файл в базе EzRag, как его показывает REST <c>/api/files</c>.</summary>
public sealed record EzRagFile(long Id, string Name, string Status, string Stage, string Error, int Pages, int Chunks, long Size);

/// <summary>
/// Правила организации из базы EzRag: документы, помеченные «правило (всегда)». <see cref="Text"/> готов к вставке в инструкции модели
/// (в нём уже есть вводная фраза, что правила обязательны), <see cref="Count"/> — сколько файлов-правил вошло целиком.
/// </summary>
public sealed record EzRagRules(string Version, int Count, bool Truncated, string Text)
{
    /// <summary>Ответ EzRag, когда правил нет (и текст, который отдаёт его инструмент <c>get_rules</c>).</summary>
    public const string NoRulesText = "No rules are set.";

    public bool HasRules => Count > 0 && !string.IsNullOrWhiteSpace(Text)
        && !string.Equals(Text.Trim(), NoRulesText, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Итог загрузки одного файла в EzRag.</summary>
public sealed record EzRagUpload(string Name, bool Ok, long Id, bool Replaced, string? Error);

/// <summary>Ошибка обращения к EzRag с готовым для пользователя текстом.</summary>
public sealed class EzRagException(string message, bool notFound = false) : Exception(message)
{
    /// <summary>Сервер ответил 404 (адрес без EzRag или старая версия без нужного пути).</summary>
    public bool NotFound { get; } = notFound;
}

/// <summary>
/// Минимальный клиент REST EzRag: список файлов, загрузка, запуск индексации, удаление. Поиск и чтение делает сам EzRag
/// через свой MCP-сервер: здесь только то, что требует доступа к Pilot (положить файлы в базу знаний и убрать их).
/// </summary>
public sealed class EzRagClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly EzRagSettings _settings;

    public EzRagClient(EzRagSettings settings, HttpClient? http = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ownsHttp = http == null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public Uri BaseUrl => _settings.BaseUrl;

    public async Task<List<EzRagFile>> ListFilesAsync(CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, "api/files", null, ct);
        var files = new List<EzRagFile>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            files.Add(new EzRagFile(
                item.GetProperty("id").GetInt64(),
                Str(item, "name"), Str(item, "status"), Str(item, "stage"), Str(item, "error"),
                Int(item, "pages"), Int(item, "chunks"), item.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0));
        }
        return files;
    }

    /// <summary>
    /// Правила организации: <c>GET /api/rules?max_chars=</c>. Сервер без этой возможности (404) даёт «правил нет», а не ошибку:
    /// старый EzRag просто не знает про режим «правило».
    /// </summary>
    public async Task<EzRagRules> GetRulesAsync(int maxChars = 12000, CancellationToken ct = default)
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, $"api/rules?max_chars={Math.Clamp(maxChars, 1000, 200000)}", null, ct);
            var root = doc.RootElement;
            var count = Int(root, "count");
            return new EzRagRules(
                Str(root, "version"), count,
                root.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True,
                Str(root, "text"));
        }
        catch (EzRagException ex) when (ex.NotFound)
        {
            return new EzRagRules("", 0, false, EzRagRules.NoRulesText);
        }
    }

    /// <summary>Кладёт файл в базу под именем-путём <paramref name="name"/> (папки через «/»). Тот же файл повторно не создаёт дубликата, изменённый заменяет прежний.</summary>
    public async Task<EzRagUpload> UploadAsync(string name, Stream content, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var part = new StreamContent(content);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "files", Path.GetFileName(name));
        form.Add(new StringContent(name), "paths");

        using var doc = await SendAsync(HttpMethod.Post, "api/files", form, ct);
        var results = doc.RootElement.GetProperty("results");
        if (results.GetArrayLength() == 0) throw new EzRagException("EzRag не вернул результата загрузки.");
        var r = results[0];
        var ok = r.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
        return new EzRagUpload(
            Str(r, "name") is { Length: > 0 } stored ? stored : name,
            ok,
            r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0,
            r.TryGetProperty("replaced", out var replaced) && replaced.ValueKind == JsonValueKind.True,
            ok ? null : Str(r, "error"));
    }

    /// <summary>Ставит файлы в очередь индексации. Если в EzRag включена автоиндексация, файл уже в очереди и повторная постановка безвредна.</summary>
    public async Task<int> IndexAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        using var content = Json(new { ids });
        using var doc = await SendAsync(HttpMethod.Post, "api/index", content, ct);
        return doc.RootElement.TryGetProperty("queued", out var queued) && queued.ValueKind == JsonValueKind.Number ? queued.GetInt32() : ids.Count;
    }

    public async Task<int> DeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        using var content = Json(new { ids });
        using var doc = await SendAsync(HttpMethod.Post, "api/files/delete", content, ct);
        return doc.RootElement.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.Number ? deleted.GetInt32() : ids.Count;
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json");

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_settings.BaseUrl, relative)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.Key);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (HttpRequestException ex)
        {
            Exception inner = ex;
            while (inner.InnerException != null) inner = inner.InnerException;
            throw new EzRagException($"EzRag недоступен по адресу {_settings.BaseUrl}: {inner.Message.TrimEnd('.', ' ')}. Проверьте {EzRagSettings.UrlVariable} и что сервер запущен.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new EzRagException($"EzRag не ответил вовремя ({_settings.BaseUrl}).");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new EzRagException(Describe(response.StatusCode, body), response.StatusCode == HttpStatusCode.NotFound);
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
    }

    private string Describe(HttpStatusCode status, string body)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return $"EzRag не принял ключ доступа ({(int)status}). Скопируйте ключ ещё раз со страницы EzRag (вкладка «Подключение») в {EzRagSettings.KeyVariable}.";
        if (status == HttpStatusCode.NotFound)
            return $"По адресу {_settings.BaseUrl} нет сервера EzRag (404). Адрес — корень сервера, например http://localhost:8765.";
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) detail = Str(doc.RootElement, "detail");
        }
        catch (JsonException)
        {
            // Тело не JSON: покажем код.
        }
        return $"EzRag ответил ошибкой {(int)status}" + (detail.Length > 0 ? ": " + detail : ".");
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
