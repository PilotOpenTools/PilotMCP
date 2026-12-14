namespace PilotMCP.Tests;

/// <summary>Лимит <c>maxFiles</c> у <c>KnowledgeBaseIndexObject</c>: считает только то, что надо загрузить, иначе повторный вызов не доходит до остальных файлов.</summary>
public class KnowledgeBaseQuotaTests
{
    private static EzRagFile InBase(string name, long size, string status = "indexed") =>
        new(1, name, status, "", "", 1, 1, size);

    private static Dictionary<string, EzRagFile> Base(params EzRagFile[] files) =>
        files.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Files = { "pilot/o/a.pdf", "pilot/o/b.pdf", "pilot/o/c.pdf" };

    /// <summary>Один вызов: идёт по трём файлам по порядку, как CollectAsync, и возвращает взятое.</summary>
    private static (List<string> Taken, int UpToDate) Run(Dictionary<string, EzRagFile> inBase, int maxFiles, bool force = false)
    {
        var quota = new KnowledgeBaseQuota(inBase, maxFiles, force);
        var taken = new List<string>();
        foreach (var name in Files)
        {
            var verdict = quota.Offer(name, 10);
            if (verdict == KnowledgeBaseVerdict.UpToDate) continue;
            if (verdict == KnowledgeBaseVerdict.Full) break;
            taken.Add(name);
        }
        return (taken, quota.UpToDate);
    }

    [Fact]
    public void RepeatedCalls_WithSmallLimit_ReachEveryFile()
    {
        var inBase = Base();
        var seen = new List<string>();
        for (var call = 1; call <= 4; call++)
        {
            var (taken, _) = Run(inBase, maxFiles: 1);
            if (taken.Count == 0) break;
            Assert.Single(taken);
            seen.AddRange(taken);
            foreach (var name in taken) inBase[name] = InBase(name, 10); // как будто загрузили
        }

        Assert.Equal(Files, seen);
    }

    [Fact]
    public void UpToDateFiles_DoNotUseTheLimit()
    {
        var inBase = Base(InBase(Files[0], 10), InBase(Files[1], 10));

        var (taken, upToDate) = Run(inBase, maxFiles: 1);

        Assert.Equal(new[] { Files[2] }, taken);
        Assert.Equal(2, upToDate);
    }

    [Fact]
    public void EverythingAlreadyInBase_TakesNothing()
    {
        var inBase = Base(Files.Select(f => InBase(f, 10)).ToArray());
        var (taken, upToDate) = Run(inBase, maxFiles: 2);
        Assert.Empty(taken);
        Assert.Equal(3, upToDate);
    }

    [Fact]
    public void ChangedSize_AndPreviousError_AreTakenAgain()
    {
        var inBase = Base(InBase(Files[0], 99), InBase(Files[1], 10, status: "error"), InBase(Files[2], 10));
        var (taken, upToDate) = Run(inBase, maxFiles: 10);
        Assert.Equal(new[] { Files[0], Files[1] }, taken);
        Assert.Equal(1, upToDate);
    }

    [Fact]
    public void Force_TakesEverythingUpToTheLimit()
    {
        var inBase = Base(Files.Select(f => InBase(f, 10)).ToArray());
        var (taken, upToDate) = Run(inBase, maxFiles: 2, force: true);
        Assert.Equal(new[] { Files[0], Files[1] }, taken);
        Assert.Equal(0, upToDate);
    }

    [Fact]
    public void NameLookup_IgnoresCase()
    {
        var inBase = Base(InBase("PILOT/O/A.PDF", 10));
        Assert.Equal(KnowledgeBaseVerdict.UpToDate, new KnowledgeBaseQuota(inBase, 5, false).Offer("pilot/o/a.pdf", 10));
    }

    [Fact]
    public async Task UnreachableMessage_HasNoDoubleDot()
    {
        var client = new EzRagClient(EzRagSettings.Parse("http://rag:8765", "k", out _)!, new HttpClient(new RefusedWithDot()));
        var ex = await Assert.ThrowsAsync<EzRagException>(() => client.ListFilesAsync());
        Assert.DoesNotContain("..", ex.Message);
    }

    private sealed class RefusedWithDot : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("The request failed", new IOException("Connection refused."));
    }
}
