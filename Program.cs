using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PilotMCP;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var connection = new PilotConnection();
builder.Services.AddSingleton(connection);

// Автоподключение из переменных окружения
var serverUrl = Environment.GetEnvironmentVariable("PILOT_SERVER_URL");
var login = Environment.GetEnvironmentVariable("PILOT_LOGIN");
var password = Environment.GetEnvironmentVariable("PILOT_PASSWORD");
var database = Environment.GetEnvironmentVariable("PILOT_DATABASE");
var licenseStr = Environment.GetEnvironmentVariable("PILOT_LICENSE_TYPE");
int licenseType = 100;
if (!string.IsNullOrEmpty(licenseStr))
    int.TryParse(licenseStr, out licenseType);

var readonlyStr = Environment.GetEnvironmentVariable("PILOT_READONLY");
bool isReadOnly = string.Equals(readonlyStr, "true", StringComparison.OrdinalIgnoreCase)
                || readonlyStr == "1";
connection.IsReadOnly = isReadOnly;

// База знаний EzRag (необязательно): EZRAG_URL + EZRAG_KEY. Без обеих переменных инструменты KnowledgeBase* не регистрируются.
var ezrag = EzRagSettings.FromEnvironment(out var ezragProblem);
if (ezragProblem != null)
    Console.Error.WriteLine($"[PilotMCP] База знаний EzRag отключена: {ezragProblem}");
if (ezrag != null)
    builder.Services.AddSingleton(new EzRagClient(ezrag));

var serverInstructions = isReadOnly
    ? "РЕЖИМ ТОЛЬКО ЧТЕНИЯ АКТИВЕН (PILOT_READONLY=true). " +
      "Все операции записи, создания, удаления и изменения данных заблокированы. " +
      "Таблицы resultFile читай через PreviewFile({inputFile,skip,take:20}) или QueryFile. " +
      "Доступны только инструменты чтения: GetObject, Search, GetChildren, GetDocumentText, GetHistory и т.д. " +
      "Если пользователь просит что-то изменить/создать/удалить — сообщи ему, что сервер работает в режиме только чтения " +
      "и попроси отключить PILOT_READONLY для выполнения операций записи."
    : null;
if (ezrag != null)
{
    // Правила организации из базы кладём в инструкции сразу: модель должна знать их до первого действия. Не вышло — не беда:
    // инструкции просят её вызвать get_rules у EzRag, а сам PilotMCP продолжает работать.
    EzRagRules? rules = null;
    try
    {
        using var rulesClient = new EzRagClient(ezrag, new HttpClient { Timeout = TimeSpan.FromSeconds(8) });
        rules = await rulesClient.GetRulesAsync(KnowledgeBaseInstructions.RulesBudget);
        Console.Error.WriteLine(rules.HasRules
            ? $"[PilotMCP] Правила организации из EzRag: файлов {rules.Count}{(rules.Truncated ? ", не все поместились" : "")}."
            : "[PilotMCP] В EzRag нет правил организации.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[PilotMCP] Правила организации из EzRag не загружены: {ex.Message}");
    }

    serverInstructions += (serverInstructions == null ? "" : "\n\n") + KnowledgeBaseInstructions.Build(rules);
}

var codeMode = CodeModeTools.Enabled;
var mcp = builder.Services.AddMcpServer(options =>
    {
        options.ServerInstructions = codeMode
            ? CodeModeTools.Instructions + (serverInstructions == null ? "" : "\n\n" + serverInstructions)
            : serverInstructions;
    })
    .WithStdioServerTransport();

if (codeMode)
{
    builder.Services.AddSingleton<PilotCatalog>();
    mcp.WithTools<CodeModeTools>();
}
else
{
    mcp.WithToolsFromAssembly();
    if (ezrag != null)
        mcp.WithTools<KnowledgeBaseTools>();
}

if (!string.IsNullOrEmpty(serverUrl) && !string.IsNullOrEmpty(login) && !string.IsNullOrEmpty(password))
{
    try
    {
        var msg = connection.Connect(serverUrl, login, password, database, licenseType);
        Console.Error.WriteLine($"[PilotMCP] {msg}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[PilotMCP] Ошибка автоподключения: {ex.Message}");
    }
}

await builder.Build().RunAsync();
