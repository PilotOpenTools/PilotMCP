using System.Text.Json.Nodes;

namespace PilotMCP.Tests;

public class CodeModeTests
{
    private static JsonObject Script(string code) => new() { ["code"] = code };

    [Fact]
    public async Task Default_publishes_two_tools_and_the_catalog_matches_classic_MCP()
    {
        await using var classic = await McpTestClient.CreateOfflineAsync(codeMode: "false");
        await using var client = await McpTestClient.CreateOfflineAsync();
        var direct = await classic.ListToolsAsync();
        var tools = await client.ListToolsAsync();
        Assert.Equal(new[] { "execute", "search" }, tools.Select(t => t!["name"]!.GetValue<string>()).Order());
        Assert.All(tools, t => Assert.Equal(new[] { "code" }, t!["inputSchema"]!["properties"]!.AsObject().Select(p => p.Key)));
        Assert.True(tools.ToJsonString().Length * 10 < direct.ToJsonString().Length);

        Assert.DoesNotContain(direct, tool => tool!["name"]!.GetValue<string>().StartsWith("KnowledgeBase", StringComparison.Ordinal));
        var names = direct.Select(t => t!["name"]!.GetValue<string>()).ToArray();
        var result = await client.CallToolAsync("search", Script(
            $"async () => {System.Text.Json.JsonSerializer.Serialize(names)}.filter(n => describe(n)?.name !== n)"));
        Assert.Equal("[]", result.RawText);
        var disabled = await client.CallToolAsync("search", Script("async () => [describe('KnowledgeBaseStatus')]"));
        Assert.Equal("[null]", disabled.RawText);
        var write = await client.CallToolAsync("search", Script("async () => describe('SetAttribute')"));
        Assert.False(write.Json?["readOnly"]?.GetValue<bool>(), write.RawText);
        Assert.True((await client.CallToolAsync("GetObject")).IsError);
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData(" FALSE ", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("", true)]
    public async Task Mode_switch_selects_one_catalog(string setting, bool codeMode)
    {
        await using var client = await McpTestClient.CreateOfflineAsync(codeMode: setting);
        var names = (await client.ListToolsAsync()).Select(t => t!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(codeMode, names.Contains("execute"));
        Assert.Equal(codeMode, names.Contains("search"));
        Assert.Equal(!codeMode, names.Contains("GetObject"));
        Assert.Equal(!codeMode, names.Contains("Search"));
    }

    [Fact]
    public async Task Search_includes_parameters_and_batches_only_visible_schemas()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var result = await client.CallToolAsync("search", Script(
            "async () => [search('get_object', 1)[0], describe(['GetObject','GetType','SetAttribute'])]"));
        Assert.False(result.IsError, result.RawText);
        var rows = JsonNode.Parse(result.RawText)!;
        Assert.Equal("GetObject", rows[0]!["name"]!.GetValue<string>());
        Assert.Contains("objectId: string", rows[0]!["args"]!.GetValue<string>());
        Assert.Contains("brief?", rows[0]!["args"]!.GetValue<string>());
        Assert.Equal("objectId", rows[1]![0]!["inputSchema"]!["required"]![0]!.GetValue<string>());
        Assert.Equal("typeName", rows[1]![1]!["inputSchema"]!["required"]![0]!.GetValue<string>());
        Assert.Null(rows[1]![2]);
        var aliases = await client.CallToolAsync("execute", Script(
            "const a=await tools.describe(['GetTypeSchema','SetAttribute']); const b=await tools.call('describe',{names:['QueryFile']}); return [a[0].name,a[1],b[0].name];"));
        Assert.Equal("[\"GetTypeSchema\",null,\"QueryFile\"]", aliases.RawText);
    }

    [Fact]
    public async Task Discovery_and_execution_respect_read_only_and_report_failures()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var result = await client.CallToolAsync("search", Script(
            "async () => [describe('SetAttribute'), describe('SaveResult'), describe('GetObject')?.readOnly]"));
        Assert.Equal("[null,null,true]", result.RawText);
        Assert.True((await client.CallToolAsync("execute", Script("async () => tools.SetAttribute({})"))).IsError);
        Assert.True((await client.CallToolAsync("search", Script("async () => tools.ListReportSamples({})"))).IsError);
        var failure = await client.CallToolAsync("execute", Script(
            "async () => { await tools.BuildAnnotationXml({shape:'invalid', color:'red', x:1, y:2}); return 'ignored'; }"));
        Assert.True(failure.IsError, failure.RawText);
        Assert.Contains("Неизвестная фигура", failure.RawText);
    }

    [Fact]
    public async Task Execution_budget_and_output_limit_are_enforced()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var excess = await client.CallToolAsync("execute", Script(
            "async () => { for (let i=0; i<33; i++) await tools.BuildAnnotationXml({shape:'point',color:'red',x:1,y:2}); }"));
        Assert.True(excess.IsError, excess.RawText);
        Assert.Contains("budget exceeded", excess.RawText);
        var large = await client.CallToolAsync("execute", Script("async () => 'a'.repeat(17000)"));
        Assert.False(large.IsError, large.RawText);
        Assert.Contains("truncated", large.RawText);
        Assert.True(large.RawText.Length < 17000);
        var structured = await client.CallToolAsync("execute", Script("async () => ({rows: 'a'.repeat(17000)})"));
        Assert.True(structured.IsError, structured.RawText);
        Assert.Contains("JSON result exceeds 16000", structured.RawText);
    }

    [Fact]
    public async Task Type_schema_is_read_only_and_rejects_invalid_ids_before_connecting()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var schema = await client.CallToolAsync("search", Script(
            "return await describe('GetTypeSchema')"));
        Assert.False(schema.IsError, schema.RawText);
        Assert.True(schema.Json!["readOnly"]!.GetValue<bool>());
        Assert.Equal("objectId", schema.Json["inputSchema"]!["required"]![0]!.GetValue<string>());
        foreach (var id in new[] { "invalid", Guid.Empty.ToString() })
        {
            var result = await client.CallToolAsync("execute", Script(
                $"async () => await tools.GetTypeSchema({{objectId:'{id}'}})"));
            Assert.True(result.IsError, result.RawText);
            Assert.Contains("GUID", result.RawText);
        }
    }

    [Theory]
    [InlineData("let names = []; for (const t of search('GetTypeSchema', 1)) names.push(t.name); return names;")]
    [InlineData("var t = describe('GetTypeSchema'); return [t.name];")]
    [InlineData("return await search('GetTypeSchema', 1).map(x => x.name)")]
    [InlineData("  const t = describe('GetTypeSchema'); return [t.name];")]
    [InlineData("async () => [describe('GetTypeSchema').name]")]
    public async Task Discovery_accepts_function_and_explicit_statement_bodies(string code)
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var result = await client.CallToolAsync("search", Script(code));
        Assert.False(result.IsError, result.RawText);
        Assert.Equal("[\"GetTypeSchema\"]", result.RawText);
    }

    [Fact]
    public async Task Execute_body_uses_the_same_catalog_and_preserves_failures()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var ok = await client.CallToolAsync("execute", Script(
            "const r = await tools.call('ListReportSamples', {}); return [r.status, describe('SetAttribute')];"));
        Assert.Equal("[\"ok\",null]", ok.RawText);
        var denied = await client.CallToolAsync("execute", Script("return await tools.call('SetAttribute', {})"));
        Assert.True(denied.IsError);
        var invalid = await client.CallToolAsync("search", Script("const x = ; return x;"));
        Assert.True(invalid.IsError);
    }

    [Fact]
    public async Task Preview_pages_preserve_json_types_and_classic_text()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, Enumerable.Range(0, 21).Select(i =>
                System.Text.Json.JsonSerializer.Serialize(new { i, nested = new { name = "Ёж", flag = false, value = (int?)null } })));
            await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
            var file = System.Text.Json.JsonSerializer.Serialize(path);
            var result = await client.CallToolAsync("execute", Script($$"""
                async () => {
                  const inputFile = {{file}};
                  const p = await tools.PreviewFile({inputFile, take:99});
                  const q = await tools.PreviewFile({inputFile, skip:p.nextSkip});
                  const end = await tools.PreviewFile({inputFile, skip:21});
                  const n = await tools.CountFile({inputFile});
                  const row = p.items[0];
                  return [p.count, p.total, n.count, p.nextSkip, row.i, row.nested.name === "Ёж",
                          row.nested.flag, row.nested.value === null, q.items[0].i, q.nextSkip, end.count, end.nextSkip];
                }
                """));
            Assert.False(result.IsError, result.RawText);
            Assert.Equal("[20,21,21,20,0,true,false,true,20,null,0,null]", result.RawText);

            await using var classic = await McpTestClient.CreateOfflineAsync(codeMode: "false");
            var preview = await classic.CallToolAsync("PreviewFile", new JsonObject { ["inputFile"] = path, ["take"] = 1 });
            Assert.StartsWith("Записей в файле: 21.", preview.RawText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Oversized_pages_resume_at_the_first_omitted_row_and_support_projection()
    {
        var path = Path.GetTempFileName();
        try
        {
            await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
            File.WriteAllLines(path, new[] { 1, 2, 3 }.Select(id =>
                System.Text.Json.JsonSerializer.Serialize(new { id, text = new string('x', id == 3 ? 260000 : 130000) })));
            var file = System.Text.Json.JsonSerializer.Serialize(path);
            var result = await client.CallToolAsync("execute", Script($$"""
                async () => {
                  const inputFile = {{file}};
                  const a = await tools.PreviewFile({inputFile, take:2});
                  const b = await tools.PreviewFile({inputFile, skip:a.nextSkip, take:1});
                  const p = await tools.PreviewFile({inputFile, fields:['id']});
                  return [a.count, a.items[0].id, b.items[0].id, b.nextSkip, p.items, p.nextSkip];
                }
                """));
            Assert.False(result.IsError, result.RawText);
            Assert.Equal("""[1,1,2,2,[{"id":1},{"id":2},{"id":3}],null]""", result.RawText);
            var large = await client.CallToolAsync("execute", Script(
                $"async () => tools.PreviewFile({{inputFile:{file},skip:2}})"));
            Assert.True(large.IsError, large.RawText);
            Assert.Contains("fields", large.RawText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Invalid_identifiers_are_rejected_before_the_sdk_with_actionable_errors()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        foreach (var invalid in new[] { "[]", "[42]", "['bad']", "['00000001-0001-0001-0001-000000000001','bad']" })
        {
            var result = await client.CallToolAsync("execute", Script(
                $"async () => tools.GetObjectsToFile({{objectIds:{invalid}}})"));
            Assert.True(result.IsError, result.RawText);
            Assert.Contains("objectIds", result.RawText);
        }
        var wrong = await client.CallToolAsync("execute", Script("async () => tools.GetTypeSchema({objectId:42})"));
        Assert.True(wrong.IsError);
        Assert.Contains("GetType({typeName:obj.typeName})", wrong.RawText);
    }

    [Fact]
    public async Task QueryFile_filters_pages_and_validates_the_input_in_read_only_mode()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pilot-mcp"));
        var path = Path.Combine(directory.FullName, $"query_{Guid.NewGuid():N}.jsonl");
        try
        {
            await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
            File.WriteAllLines(path, Enumerable.Range(0, 25).Select(i =>
                System.Text.Json.JsonSerializer.Serialize(new { id = i, flag = i % 2 == 0, nested = new[] { i } })));
            var file = System.Text.Json.JsonSerializer.Serialize(path);
            var result = await client.CallToolAsync("execute", Script($$$"""
                async () => {
                    const inputFile = {{{file}}};
                    const p = await tools.QueryFile({inputFile, steps:[{where:{column:'flag',value:true}},
                        {select:['id','nested']}], skip:10, take:2});
                    const g = await tools.QueryFile({inputFile, steps:[{group:{by:['flag'],
                        aggs:[{op:'count'},{op:'sum',column:'id',as:'s'}]}}]});
                    return [p.total,p.items[0].id,p.items[1].nested[0],p.nextSkip,g.items[0].count,g.items[0].s];
                }
                """));
            Assert.False(result.IsError, result.RawText);
            Assert.Equal("[13,20,22,12,13,156]", result.RawText);
            var wide = await client.CallToolAsync("execute", Script(
                $"let p=await tools.QueryFile({{inputFile:{file},steps:[{{select:['id']}}],take:50}});return [p.count,p.total,p.nextSkip];"));
            Assert.Equal("[20,25,20]", wide.RawText);
            foreach (var invalid in new[] { "steps:[]", "steps:[{select:['bad']}]", "steps:[{group:{by:'flag'}}]",
                "steps:[{group:{}}],skip:-1", "steps:[{group:{}}],take:0" })
            {
                var error = await client.CallToolAsync("execute", Script(
                    $"async () => tools.QueryFile({{inputFile:{file},{invalid}}})"));
                Assert.True(error.IsError, error.RawText);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task File_reads_report_offsets_and_reject_invalid_pages()
    {
        var path = Path.GetTempFileName();
        try
        {
            await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
            var file = System.Text.Json.JsonSerializer.Serialize(path);
            File.WriteAllText(path, "абвг");
            var read = await client.CallToolAsync("execute", Script($$"""
                async () => {
                  const filePath = {{file}};
                  const a = await tools.ReadFile({filePath, limit:2});
                  const b = await tools.ReadFile({filePath, offset:a.nextOffset, limit:0});
                  const c = await tools.ReadFile({filePath, offset:a.totalLength});
                  return [a.totalLength, a.nextOffset, b.offset, a.text+b.text === 'абвг', b.nextOffset, c.text, c.nextOffset];
                }
                """));
            Assert.Equal("[4,2,2,true,null,\"\",null]", read.RawText);
            foreach (var invalid in new[] { "null", "[]", "{invalid" })
            {
                File.WriteAllText(path, invalid);
                var result = await client.CallToolAsync("execute", Script(
                    $"async () => tools.PreviewFile({{inputFile:{file}}})"));
                Assert.True(result.IsError, result.RawText);
            }
            File.WriteAllText(path, "{}");
            Assert.True((await client.CallToolAsync("execute", Script(
                $"async () => tools.PreviewFile({{inputFile:{file},skip:-1}})"))).IsError);
            Assert.True((await client.CallToolAsync("execute", Script(
                $"async () => tools.ReadFile({{filePath:{file},offset:-1}})"))).IsError);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Script_combines_calls_and_returns_only_selected_fields()
    {
        await using var client = await McpTestClient.CreateOfflineAsync(readOnly: true);
        var result = await client.CallToolAsync("execute", Script("""
            async () => {
              const r = await tools.ListReportSamples({});
              const xml = await tools.call('BuildAnnotationXml', {shape:'rectangle',color:'red',x:1,y:2});
              return [r.status, xml.status, r.count === r.items.length && xml.xml.length > 0 && xml.message.includes(xml.xml)];
            }
            """));
        Assert.False(result.IsError, result.RawText);
        Assert.Equal("[\"ok\",\"ok\",true]", result.RawText);
    }
}

[CollectionDefinition("Structured reads", DisableParallelization = true)]
public class StructuredReadCollection { }

[Collection("Structured reads")]
[Trait("Category", "Integration")]
public class StructuredReadTests
{
    [Fact]
    public async Task Cards_schemas_and_file_rows_agree_on_the_live_root()
    {
        await using var client = await McpTestClient.CreateReadOnlyAsync();
        var result = await client.CallToolAsync("execute", new JsonObject
        {
            ["code"] = """
                async () => {
                  const objectId = "00000001-0001-0001-0001-000000000001";
                  const obj = await tools.GetObject({objectId});
                  const schema = await tools.GetTypeSchema({objectId});
                  const file = await tools.GetObjectsToFile({objectIds:objectId});
                  const batch = await tools.GetObjectsToFile({objectIds:[objectId]});
                  const page = await tools.PreviewFile({inputFile:file.resultFile, fields:["id","typeId","childrenCount"]});
                  const types = await tools.GetTypes({});
                  const list = await tools.PreviewFile({inputFile:types.resultFile, take:1, fields:["attributeNames"]});
                  const grouped = await tools.QueryFile({inputFile:types.resultFile,steps:[
                    {where:{column:'id',op:'notEmpty'}},{group:{by:['hasFiles'],aggs:[{op:'count'}]}}]});
                  const counted = await tools.CountFile({inputFile:types.resultFile});
                  const last = await tools.PreviewFile({inputFile:types.resultFile, skip:types.count-1, take:2, fields:["unknownColumn","attributeNames"]});
                  const machines = await tools.GetStateMachines({});
                  const m = machines.resultFile
                    ? await tools.PreviewFile({inputFile:machines.resultFile, take:1})
                    : machines;
                  return [file.format, types.format, types.count, batch.count === file.count, counted.count === types.count,
                          grouped.items.reduce((n,g)=>n+g.count,0) === types.count,
                          last.count === 1 && Object.keys(last.items[0]).length === 1 && last.nextSkip === null && Array.isArray(last.items[0].attributeNames),
                          m.count === 0 || Array.isArray(m.items[0].transitions),
                          (m.total ?? m.count) === machines.count,
                          obj.id === objectId, obj.typeId === schema.typeId, Array.isArray(schema.attributes),
                          obj.children.length === Math.min(20, obj.childrenCount), page.count === 1,
                          page.items[0].id === obj.id, page.items[0].typeId === obj.typeId,
                          page.items[0].childrenCount === obj.childrenCount, Array.isArray(list.items[0].attributeNames)];
                }
                """
        });
        Assert.False(result.IsError, result.RawText);
        var values = JsonNode.Parse(result.RawText)!.AsArray();
        var mode = Environment.GetEnvironmentVariable("PILOT_PARQUET")?.Trim().ToLowerInvariant();
        string Format(int count) => (mode is "true" or "1" || (mode is null or "" or "auto" && count >= 1024))
            ? "parquet" : "jsonl";
        Assert.Equal(Format(1), values[0]!.GetValue<string>());
        Assert.Equal(Format(values[2]!.GetValue<int>()), values[1]!.GetValue<string>());
        Assert.All(values.Skip(3), item => Assert.True(item!.GetValue<bool>(), result.RawText));
    }
}
