using System.Net;
using System.Text;

namespace PilotMCP.Tests;

/// <summary>Чистые unit-тесты склейки с EzRag (адрес, имена файлов, REST-клиент на подставном HTTP): без сервера Pilot и без EzRag.</summary>
public class KnowledgeBaseTests
{
    // ---- EzRagSettings ----

    [Theory]
    [InlineData("localhost:8765", "http://localhost:8765/")]
    [InlineData("http://localhost:8765", "http://localhost:8765/")]
    [InlineData("http://localhost:8765/mcp", "http://localhost:8765/")]
    [InlineData("  https://rag.example.com/mcp/ ", "https://rag.example.com/")]
    [InlineData("https://rag.example.com/ezrag/mcp", "https://rag.example.com/ezrag/")]
    [InlineData("10.0.0.5:9000/", "http://10.0.0.5:9000/")]
    public void Settings_Parse_GivesServerRoot(string url, string expected)
    {
        var settings = EzRagSettings.Parse(url, "key", out var problem);
        Assert.Null(problem);
        Assert.NotNull(settings);
        Assert.Equal(expected, settings.BaseUrl.ToString());
        Assert.Equal("key", settings.Key);
    }

    [Fact]
    public void Settings_Parse_BothMissing_IsNotAnError()
    {
        Assert.Null(EzRagSettings.Parse(null, null, out var problem));
        Assert.Null(problem);
        Assert.Null(EzRagSettings.Parse("  ", "", out problem));
        Assert.Null(problem);
    }

    [Theory]
    [InlineData("localhost:8765", null, "EZRAG_KEY")]
    [InlineData(null, "key", "EZRAG_URL")]
    [InlineData("ftp://host", "key", "веб-адрес")]
    [InlineData("http://", "key", "веб-адрес")]
    public void Settings_Parse_OneMissingOrBad_ExplainsWhat(string? url, string? key, string fragment)
    {
        Assert.Null(EzRagSettings.Parse(url, key, out var problem));
        Assert.NotNull(problem);
        Assert.Contains(fragment, problem);
    }

    // ---- имена файлов ----

    [Fact]
    public void Names_RoundTrip()
    {
        var id = Guid.NewGuid();
        var name = KnowledgeBaseNames.For(id, "План этажа 1.pdf");
        Assert.Equal($"pilot/{id:D}/План этажа 1.pdf", name);
        Assert.True(KnowledgeBaseNames.Belongs(name, id));
        Assert.False(KnowledgeBaseNames.Belongs(name, Guid.NewGuid()));
        Assert.True(KnowledgeBaseNames.TryParse(name, out var parsed, out var file));
        Assert.Equal(id, parsed);
        Assert.Equal("План этажа 1.pdf", file);
    }

    [Fact]
    public void Names_For_KeepsFileNameInOneSegment()
    {
        var id = Guid.NewGuid();
        Assert.Equal($"pilot/{id:D}/a_b_c.txt", KnowledgeBaseNames.For(id, "a/b\\c.txt"));
        Assert.Equal($"pilot/{id:D}/file", KnowledgeBaseNames.For(id, "  "));
    }

    [Fact]
    public void Names_TryParse_FindsNameInSearchHitLine()
    {
        var id = Guid.NewGuid();
        Assert.True(KnowledgeBaseNames.TryParse($"1. pilot/{id:D}/СП 63.pdf, p. 5 · score 0.82", out var parsed, out var file));
        Assert.Equal(id, parsed);
        Assert.Equal("СП 63.pdf", file);
        Assert.True(KnowledgeBaseNames.TryParse($"pilot/{id:D}/СП 63.pdf, стр. 5", out parsed, out file));
        Assert.Equal("СП 63.pdf", file);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("docs/instruction.txt")]
    [InlineData("pilot/not-a-guid/file.pdf")]
    [InlineData("notpilot/6f1c2a53-0b7e-4f0e-9d5e-3a8f0c1b2d44/file.pdf")]
    public void Names_TryParse_RejectsOtherNames(string? text)
    {
        Assert.False(KnowledgeBaseNames.TryParse(text, out _, out _));
    }

    [Fact]
    public void ParseExtensions_NormalizesAndIgnoresEmpty()
    {
        Assert.Empty(KnowledgeBaseNames.ParseExtensions(null));
        Assert.Empty(KnowledgeBaseNames.ParseExtensions(" , ;"));
        Assert.Equal(new[] { "docx", "pdf", "xps" }, KnowledgeBaseNames.ParseExtensions("PDF, .docx;*.XPS").OrderBy(e => e));
    }

    // ---- REST-клиент на подставном HTTP ----

    private sealed class FakeEzRag : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Auth, string Body)> Requests { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)> Respond { get; set; } = _ => (HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString() ?? "", body));
            var (status, json) = Respond(request);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused", new System.Net.Sockets.SocketException(111));
    }

    private static EzRagClient Client(HttpMessageHandler handler, string url = "http://rag:8765/mcp") =>
        new(EzRagSettings.Parse(url, "secret", out _)!, new HttpClient(handler));

    [Fact]
    public async Task Client_ListFiles_ReadsFieldsAndSendsKey()
    {
        var fake = new FakeEzRag
        {
            Respond = _ => (HttpStatusCode.OK, """
                [{"id":7,"name":"pilot/6f1c2a53-0b7e-4f0e-9d5e-3a8f0c1b2d44/План.pdf","status":"indexed","stage":"","error":"","pages":3,"chunks":12,"size":1024},
                 {"id":8,"name":"x.txt","status":"error","error":"bad"}]
                """)
        };
        var files = await Client(fake).ListFilesAsync();

        Assert.Equal(2, files.Count);
        Assert.Equal(new EzRagFile(7, "pilot/6f1c2a53-0b7e-4f0e-9d5e-3a8f0c1b2d44/План.pdf", "indexed", "", "", 3, 12, 1024), files[0]);
        Assert.Equal(("error", "bad", 0L), (files[1].Status, files[1].Error, files[1].Size));
        var request = Assert.Single(fake.Requests);
        Assert.Equal("/api/files", request.Path);
        Assert.Equal("Bearer secret", request.Auth);
    }

    [Fact]
    public async Task Client_Upload_SendsFileAndFullPathAndReadsResult()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.OK, """{"results":[{"name":"pilot/g/План.pdf","ok":true,"id":42,"replaced":true}]}""") };
        var result = await Client(fake).UploadAsync("pilot/g/План.pdf", new MemoryStream(Encoding.UTF8.GetBytes("PAYLOAD")));

        Assert.True(result.Ok);
        Assert.Equal(42, result.Id);
        Assert.True(result.Replaced);
        Assert.Equal("pilot/g/План.pdf", result.Name);
        var request = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/files", request.Path);
        Assert.Contains("name=files", request.Body);
        Assert.Contains("name=paths", request.Body);
        Assert.Contains("PAYLOAD", request.Body);
        Assert.Contains("pilot/g/План.pdf", request.Body);
    }

    [Fact]
    public async Task Client_Upload_RejectedFile_ReturnsErrorText()
    {
        var fake = new FakeEzRag { Respond = _ => (HttpStatusCode.OK, """{"results":[{"name":"a.xyz","ok":false,"error":"unsupported type"}]}""") };
        var result = await Client(fake).UploadAsync("a.xyz", new MemoryStream(new byte[] { 1 }));

        Assert.False(result.Ok);
        Assert.Equal("unsupported type", result.Error);
    }

    [Fact]
    public async Task Client_IndexAndDelete_SendIdsAndReadCounts()
    {
        var fake = new FakeEzRag();
        fake.Respond = r => r.RequestUri!.AbsolutePath == "/api/index"
            ? (HttpStatusCode.OK, """{"queued":2}""")
            : (HttpStatusCode.OK, """{"deleted":3}""");
        var client = Client(fake);

        Assert.Equal(2, await client.IndexAsync(new long[] { 1, 2 }));
        Assert.Equal(3, await client.DeleteAsync(new long[] { 1, 2, 3 }));
        Assert.Equal(0, await client.IndexAsync(Array.Empty<long>()));
        Assert.Equal(0, await client.DeleteAsync(Array.Empty<long>()));

        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal("/api/index", fake.Requests[0].Path);
        Assert.Contains("\"ids\":[1,2]", fake.Requests[0].Body);
        Assert.Equal("/api/files/delete", fake.Requests[1].Path);
        Assert.Contains("\"ids\":[1,2,3]", fake.Requests[1].Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "EZRAG_KEY")]
    [InlineData(HttpStatusCode.Forbidden, "EZRAG_KEY")]
    [InlineData(HttpStatusCode.NotFound, "404")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task Client_ServerErrors_AreExplained(HttpStatusCode status, string fragment)
    {
        var client = Client(new FakeEzRag { Respond = _ => (status, """{"detail":"boom"}""") });
        var ex = await Assert.ThrowsAsync<EzRagException>(() => client.ListFilesAsync());
        Assert.Contains(fragment, ex.Message);
    }

    [Fact]
    public async Task Client_ServerErrorWithDetail_ShowsDetail()
    {
        var client = Client(new FakeEzRag { Respond = _ => (HttpStatusCode.BadRequest, """{"detail":"too many files"}""") });
        var ex = await Assert.ThrowsAsync<EzRagException>(() => client.IndexAsync(new long[] { 1 }));
        Assert.Contains("400", ex.Message);
        Assert.Contains("too many files", ex.Message);
    }

    [Fact]
    public async Task Client_Unreachable_NamesAddressAndReason()
    {
        var ex = await Assert.ThrowsAsync<EzRagException>(() => Client(new Unreachable()).ListFilesAsync());
        Assert.Contains("http://rag:8765/", ex.Message);
        Assert.Contains("Connection refused", ex.Message);
        Assert.Contains("EZRAG_URL", ex.Message);
    }
}
