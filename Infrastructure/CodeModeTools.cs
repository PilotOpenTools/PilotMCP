using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NetIntelligentChat.Core.Mcp;
using NetIntelligentChat.Core.Tools;
using Newtonsoft.Json.Linq;

namespace PilotMCP;

// Регистрация только через WithTools<CodeModeTools>. В обычном режиме WithToolsFromAssembly
// находит только классы с McpServerToolType, включая исходный инструмент Search.
internal sealed class CodeModeTools(PilotCatalog catalog)
{
    internal static readonly int MaxToolResultChars = new CodeModeOptions().MaxToolResultChars;
    internal static bool Enabled { get; } = Environment.GetEnvironmentVariable("PILOT_CODE_MODE")?.Trim().ToLowerInvariant() switch
    {
        null or "" or "true" or "1" => true,
        "false" or "0" => false,
        _ => throw new ArgumentException("PILOT_CODE_MODE должен быть true, false, 1 или 0.")
    };

    public const string Instructions =
        "Pilot Code Mode. Сразу вызывай execute, если знаешь параметры. code — функция async () => { ... }. " +
        "Для схемы типа по GUID объекта сразу используй async () => { const s = await tools.GetTypeSchema({objectId:'GUID'}); return s; }. " +
        "s.typeName — системное имя, s.attributes — массив, у каждого атрибута есть name, title, type, obligatory, service. Обрабатывай его в том же скрипте. " +
        "Инструменты возвращают объекты JSON со status:'ok'. GetObject({objectId,brief:true}) даёт id, name, typeId, typeName, parentId, childrenCount, filesCount. " +
        "Без brief добавляются attributes, files, children, relations и access. Для карточки obj используй GetType({typeName:obj.typeName}) либо GetTypeSchema({objectId:obj.id}). Число typeId не является GUID. " +
        "GetObjectsToFile({objectIds:ids}) принимает массив GUID или строку через запятую. Переменные JavaScript живут один вызов execute. " +
        "Короткие списки: items, count. Длинные списки и массовые выборки (Search, GetChildren, GetObjectsToFile и др.): count и resultFile. " +
        "Читай const page = await tools.PreviewFile({inputFile:r.resultFile,skip,take:20,fields:['id','typeId','childrenCount']}). Выбирай нужные поля. Используй page.items и page.nextSkip (null в конце), размер страницы может уменьшиться. " +
        "Для анализа всего файла: await tools.QueryFile({inputFile:r.resultFile,steps:[{where:[{column:'childrenCount',op:'gt',value:0}]},{group:{by:['typeId'],aggs:[{op:'count'},{op:'sum',column:'childrenCount',as:'total'}]}}]}). В ответе items, nextSkip. " +
        "Возвращай только нужные поля. Ошибка прерывает скрипт, выполненные операции не откатываются. " +
        "Подтверждения внутри сервера нет. Запись выполняй только по явному запросу пользователя.";

    [McpServerTool(Name = "search", ReadOnly = true), Description(
        "Каталог без выполнения. async () => search('документ', 3) возвращает name, args (параметры, ? — необязательные), summary, readOnly. " +
        "Объединяй запросы в одном скрипте. Только для полных схем используй async () => describe(['имя1','имя2']) или describe('имя').")]
    public Task<CallToolResponse> Search(
        [Description("Функция JavaScript, например async () => describe('GetTypeSchema'). В каталоге используй search(...) и describe(...) без tools.")] string code,
        IMcpServer server, IServiceProvider services, CancellationToken cancellation) =>
        RunAsync("search", code, server, services, cancellation);

    [McpServerTool(Name = "execute"), Description(
        "JavaScript async () => { const r = await tools.call('имя', {}); return r; }. " +
        "Каталог: search(...) и describe(...) без tools. Ответы инструментов — объекты JSON, ошибки выбрасывают Error. " +
        "До 32 последовательных вызовов, 200000 инструкций и 16000 символов ответа. Для большого JSON верни меньше строк или полей. Запись применяется сразу.")]
    public Task<CallToolResponse> Execute(
        [Description("Функция JavaScript, например async () => { const s = await tools.GetTypeSchema({objectId:'GUID'}); return s.typeName; }")] string code,
        IMcpServer server, IServiceProvider services, CancellationToken cancellation) =>
        RunAsync("execute", code, server, services, cancellation);

    private async Task<CallToolResponse> RunAsync(string name, string code, IMcpServer server,
        IServiceProvider services, CancellationToken cancellation)
    {
        using var gateway = new Source(catalog, server, services)
            .UseCodeMode(new CodeModeOptions { MaxToolCalls = 32, MaxResultChars = 16000 });
        var result = await gateway.CallAsync(name, new JObject { ["code"] = code }, cancellation);
        var content = new List<Content> { new() { Type = "text", Text = result.Text } };
        foreach (var image in result.Images)
            content.Add(new Content { Type = "image", MimeType = image.MimeType, Data = Convert.ToBase64String(image.Data) });
        return new CallToolResponse { IsError = result.IsError, Content = content };
    }

    // Схемы общие для процесса. Сервисы и отмена относятся к конкретному запросу MCP.
    private sealed class Source(PilotCatalog catalog, IMcpServer server, IServiceProvider services) : IMcpToolProvider
    {
        public event EventHandler? ToolsChanged { add { } remove { } } // Каталог неизменяем.
        public IReadOnlyList<McpToolDefinition> ListTools() => catalog.Definitions;

        public async Task<McpToolResult> CallAsync(string name, JObject arguments, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (name == nameof(QueryTools.GetObjectsToFile) && arguments["objectIds"] is JArray ids)
            {
                if (ids.Count == 0 || ids.Any(id => id.Type != JTokenType.String ||
                    !Guid.TryParse((string?)id, out var guid) || guid == Guid.Empty))
                    return McpToolResult.Error("objectIds должен содержать непустые GUID объектов.");
                arguments["objectIds"] = string.Join(",", ids.Values<string>());
            }
            if (name == nameof(ObjectTools.GetTypeSchema) &&
                (arguments["objectId"]?.Type != JTokenType.String ||
                    !Guid.TryParse((string?)arguments["objectId"], out var objectId) || objectId == Guid.Empty))
                return McpToolResult.Error("Нужен GUID объекта. Используйте GetTypeSchema({objectId:obj.id}) или GetType({typeName:obj.typeName}). Числовой typeId сюда не подходит.");

            var tool = catalog.Tools[name];
            var request = new RequestContext<CallToolRequestParams>(server)
            {
                Services = services,
                Params = new CallToolRequestParams
                {
                    Name = name,
                    Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        arguments.ToString(Newtonsoft.Json.Formatting.None))
                }
            };
            var response = await tool.InvokeAsync(request, cancellation);
            var text = string.Join("\n", response.Content.Where(c => c.Type == "text").Select(c => c.Text));
            if (response.IsError == true)
                return McpToolResult.Error(text);

            var images = response.Content.Where(c => c.Type == "image")
                .Select(c => new ToolImage(c.MimeType, Convert.FromBase64String(c.Data!))).ToArray();
            // Ошибка рендеринга приходит как текст без изображения.
            if (name == catalog.PageImageName && images.Length == 0)
                return McpToolResult.Error(text);

            if (!text.StartsWith('{'))
                return McpToolResult.Error($"Инструмент {name} не вернул объект JSON.");
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("status", out var status) || !status.ValueEquals("ok"))
                return McpToolResult.Error(root.TryGetProperty("message", out var message)
                    ? message.GetString() : $"Некорректный статус ответа {name}.");
            return images.Length > 0 ? McpToolResult.OkWithImages(text, images) : McpToolResult.Ok(text);
        }
    }
}

internal sealed class PilotCatalog
{
    public string? PageImageName { get; }
    public IReadOnlyDictionary<string, McpServerTool> Tools { get; }
    public IReadOnlyList<McpToolDefinition> Definitions { get; }

    public PilotCatalog(PilotConnection connection, IServiceProvider services)
    {
        var tools = new Dictionary<string, McpServerTool>(StringComparer.Ordinal);
        var definitions = new List<McpToolDefinition>();
        // Как и в обычном MCP, инструменты базы знаний доступны только при настройке EzRag.
        var types = typeof(PilotCatalog).Assembly.GetTypes().Where(t => t.IsDefined(typeof(McpServerToolTypeAttribute)));
        if (services.GetService<EzRagClient>() != null)
            types = types.Append(typeof(KnowledgeBaseTools));
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods().Where(m => m.IsDefined(typeof(McpServerToolAttribute))))
            {
                var readOnly = Reads.Contains(method.Name);
                if (connection.IsReadOnly && !readOnly)
                    continue;

                var tool = McpServerTool.Create(method, request => ActivatorUtilities.CreateInstance(request.Services!, type),
                    new McpServerToolCreateOptions { Services = services });
                var schema = tool.ProtocolTool;
                tools.Add(schema.Name, tool);
                if (method.Name == nameof(DocumentTools.GetDocumentPageImage))
                    PageImageName = schema.Name;
                definitions.Add(new McpToolDefinition(schema.Name, schema.Description,
                    JObject.Parse(schema.InputSchema.GetRawText()), readOnly));
            }
        }
        Tools = tools;
        Definitions = definitions;
    }

    // Только явно разрешённое чтение. Новая операция и запись в произвольный файл
    // по умолчанию недоступны при PILOT_READONLY. Проверки ToolRunner остаются в силе.
    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        nameof(KnowledgeBaseTools.KnowledgeBaseStatus), nameof(ConnectionTools.GetDatabaseInfo), nameof(ObjectTools.GetObject), nameof(ObjectTools.GetType), nameof(ObjectTools.GetTypeSchema),
        nameof(ObjectTools.GetAttribute), nameof(ObjectTools.GetFileSize), nameof(ObjectTools.ComputeFileMd5),
        nameof(QueryTools.GetAllObjects), nameof(QueryTools.Search), nameof(QueryTools.SearchByText),
        nameof(QueryTools.SearchInContext), nameof(QueryTools.SearchByType), nameof(QueryTools.SearchByAttribute),
        nameof(QueryTools.SearchByState), nameof(QueryTools.SearchByCreator), nameof(QueryTools.SearchByDate),
        nameof(QueryTools.GetChildren), nameof(QueryTools.GetRootObjects), nameof(QueryTools.GetObjectsToFile),
        nameof(QueryTools.GetTypes), nameof(QueryTools.GetPeople), nameof(QueryTools.GetOrganisationUnits),
        nameof(QueryTools.GetUserStates), nameof(QueryTools.GetStateMachines), nameof(QueryTools.GetAutomationConfigs),
        nameof(InspectTools.QueryFile), nameof(InspectTools.PreviewFile), nameof(InspectTools.ReadFile), nameof(InspectTools.CountFile),
        nameof(DocumentTools.FindTextOnPage), nameof(DocumentTools.GetDocumentText),
        nameof(DocumentTools.ExtractPageText), nameof(DocumentTools.GetDocumentPageImage),
        nameof(HistoryTools.GetHistory), nameof(HistoryTools.GetChangesets), nameof(AnnotationTools.BuildAnnotationXml),
        nameof(AccessTools.CheckAccess), nameof(AccessTools.CheckAccessByUnit), nameof(AccessTools.GetSubscribers),
        nameof(AccessTools.GetAccessRecords), nameof(RelationTools.GetObjectsWithRights),
        nameof(PeopleTools.GetPeopleByIds), nameof(PeopleTools.GetOrgUnitsByIds), nameof(PeopleTools.GetPersonOnPosition),
        nameof(MessengerTools.GetChats), nameof(MessengerTools.GetMessages), nameof(MessengerTools.CheckOnline),
        nameof(MessengerTools.GetChat), nameof(MessengerTools.GetPersonalChat), nameof(MessengerTools.GetChatMembers),
        nameof(MessengerTools.GetMessage), nameof(MessengerTools.SearchMessages), nameof(MessengerTools.GetRelatedChats),
        nameof(SettingsTools.GetPersonalSettings), nameof(SettingsTools.GetCommonSettings),
        nameof(ReportTools.FindReports), nameof(ReportTools.GetReport), nameof(ReportTools.ListReportSamples),
        nameof(ReportTools.GetReportSample), nameof(MetadataAdminTools.ValidateAutomationScript)
    };
}
