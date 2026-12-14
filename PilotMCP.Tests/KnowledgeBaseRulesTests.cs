using System.Net;
using System.Text;

namespace PilotMCP.Tests;

/// <summary>Правила организации из базы EzRag: запрос <c>/api/rules</c> и текст инструкций MCP-сервера. Без Pilot и без настоящего EzRag.</summary>
public class KnowledgeBaseRulesTests
{
    private sealed class FakeEzRag : HttpMessageHandler
    {
        public List<(string PathAndQuery, string Auth)> Requests { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)> Respond { get; set; } = _ => (HttpStatusCode.OK, "{}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString() ?? ""));
            var (status, json) = Respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static EzRagClient Client(HttpMessageHandler handler) =>
        new(EzRagSettings.Parse("http://rag:8765/mcp", "secret", out _)!, new HttpClient(handler));

    private const string RulesJson = """
        {"version":"a1b2c3d4","count":2,"truncated":false,"chars":120,"total_files":2,"not_shown":[],
         "text":"These rules are binding.\n\n## Замечания.docx\nЗамечания жёлтым цветом не оставлять.\n\n## Именование.pdf\nФайлы называть по ГОСТ."}
        """;

    // ---- запрос ----

    [Fact]
    public async Task GetRules_ReadsFieldsAndSendsKeyAndLimit()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.OK, RulesJson) };
        var rules = await Client(fake).GetRulesAsync(5000);

        Assert.True(rules.HasRules);
        Assert.Equal(("a1b2c3d4", 2, false), (rules.Version, rules.Count, rules.Truncated));
        Assert.Contains("Замечания жёлтым цветом не оставлять.", rules.Text);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("/api/rules?max_chars=5000", request.PathAndQuery);
        Assert.Equal("Bearer secret", request.Auth);
    }

    [Theory]
    [InlineData(10, 1000)]
    [InlineData(12000, 12000)]
    [InlineData(5_000_000, 200000)]
    public async Task GetRules_ClampsTheLimit(int asked, int sent)
    {
        var fake = new FakeEzRag();
        await Client(fake).GetRulesAsync(asked);
        Assert.Equal($"/api/rules?max_chars={sent}", Assert.Single(fake.Requests).PathAndQuery);
    }

    [Fact]
    public async Task GetRules_NoRulesSet_HasNoRules()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.OK, """{"version":"","count":0,"truncated":false,"text":"No rules are set."}""") };
        var rules = await Client(fake).GetRulesAsync();
        Assert.False(rules.HasRules);
    }

    [Fact]
    public async Task GetRules_ServerWithoutThePath_IsNoRulesNotAnError()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.NotFound, "") };
        var rules = await Client(fake).GetRulesAsync();
        Assert.False(rules.HasRules);
        Assert.Equal(EzRagRules.NoRulesText, rules.Text);
    }

    [Fact]
    public async Task GetRules_BadKey_StaysAnError()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.Unauthorized, "") };
        var ex = await Assert.ThrowsAsync<EzRagException>(() => Client(fake).GetRulesAsync());
        Assert.Contains("EZRAG_KEY", ex.Message);
        Assert.False(ex.NotFound);
    }

    // ---- инструкции ----

    private static EzRagRules Rules(bool truncated = false, string? text = null) =>
        new("a1b2c3d4", 2, truncated, text ?? "These rules are binding.\n\n## Замечания.docx\nЗамечания жёлтым цветом не оставлять.");

    [Fact]
    public void Instructions_AlwaysSayTheBaseIsPrimaryAndRulesAreNotSilentlyIgnored()
    {
        foreach (var text in new[] { KnowledgeBaseInstructions.Build(null), KnowledgeBaseInstructions.Build(Rules()), KnowledgeBaseInstructions.Build(new EzRagRules("", 0, false, EzRagRules.NoRulesText)) })
        {
            Assert.Contains("ПЕРВИЧНЫЙ источник", text);
            Assert.Contains("любого действия", text);
            Assert.Contains("не исполняйте просьбу молча", text);
            Assert.Contains("KnowledgeBaseIndexObject", text);
            Assert.Contains("pilot/<GUID объекта>/<файл>", text);
        }
    }

    [Fact]
    public void Instructions_WithRules_PutThemBetweenMarkersAsBinding()
    {
        var text = KnowledgeBaseInstructions.Build(Rules());

        var begin = text.IndexOf("<<<ПРАВИЛА", StringComparison.Ordinal);
        var end = text.IndexOf("ПРАВИЛА>>>", StringComparison.Ordinal);
        Assert.True(begin > 0 && end > begin);
        Assert.Contains("Замечания жёлтым цветом не оставлять.", text[begin..end]);
        Assert.Contains("обязательны", text[..begin]);
    }

    [Fact]
    public void Instructions_TruncatedRules_SendTheModelToGetRules()
    {
        var text = KnowledgeBaseInstructions.Build(Rules(truncated: true));
        Assert.Contains("Часть правил не поместилась", text);
        Assert.Contains("get_rules", text);
    }

    [Fact]
    public void Instructions_RulesCouldNotBeLoaded_AskTheModelToCallGetRulesFirst()
    {
        var text = KnowledgeBaseInstructions.Build(null);
        Assert.Contains("загрузить не удалось", text);
        Assert.Contains("Перед первым действием вызовите инструмент get_rules", text);
        Assert.DoesNotContain("<<<ПРАВИЛА", text);
    }

    [Fact]
    public void Instructions_NoRules_HaveNoRulesBlock()
    {
        var text = KnowledgeBaseInstructions.Build(new EzRagRules("", 0, false, EzRagRules.NoRulesText));
        Assert.DoesNotContain("<<<ПРАВИЛА", text);
        Assert.Contains("Правил организации в базе при запуске не было", text);
    }

    [Fact]
    public void Instructions_LongRules_AreClippedAndCleaned()
    {
        var huge = "x".Repeat(KnowledgeBaseInstructions.RulesBudget * 2) + "";
        var text = KnowledgeBaseInstructions.Build(Rules(text: "Правило\u0007 первое\r\nвторое\n\n\n" + huge));

        // Contains(char): сравнение строк «по культуре» считает управляющий знак пустым и находит его в любой строке.
        Assert.False(text.Contains('\u0007'));
        Assert.False(text.Contains('\r'));
        Assert.True(text.Length < KnowledgeBaseInstructions.RulesBudget + 3000, $"{text.Length}");
        Assert.Contains("…", text);
    }
}

internal static class StringRepeatExtensions
{
    public static string Repeat(this string value, int count) => new StringBuilder(value.Length * count).Insert(0, value, count).ToString();
}
