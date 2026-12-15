namespace PilotMCP.Tests;

/// <summary>Лимит <c>maxFiles</c> у <c>KnowledgeBaseIndexObject</c>: считает только то, что надо загрузить, иначе повторный вызов не доходит до остальных файлов.</summary>
public class KnowledgeBaseQuotaTests
{
    private static EzRagFile InBase(string name, long size, string status = "indexed", string error = "") =>
        new(1, name, status, "", error, 1, 1, size);

    private static Dictionary<string, EzRagFile> Base(params EzRagFile[] files) =>
        files.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Files = { "pilot/o/a.pdf", "pilot/o/b.pdf", "pilot/o/c.pdf" };

    /// <summary>Один вызов: идёт по трём файлам по порядку, как CollectAsync, и возвращает взятое.</summary>
    private static (List<string> Taken, int UpToDate) Run(Dictionary<string, EzRagFile> inBase, int maxFiles, bool force = false, bool retryUnreadable = false)
    {
        var (taken, upToDate, _) = RunWith(Files, inBase, maxFiles, force, retryUnreadable);
        return (taken, upToDate);
    }

    private static (List<string> Taken, int UpToDate, IReadOnlyList<KnowledgeBaseSkipped> Skipped) RunWith(
        IEnumerable<string> names, Dictionary<string, EzRagFile> inBase, int maxFiles, bool force = false,
        bool retryUnreadable = false, bool skipKnownUnreadable = true)
    {
        var quota = new KnowledgeBaseQuota(inBase, maxFiles, force, retryUnreadable, skipKnownUnreadable);
        var taken = new List<string>();
        foreach (var name in names)
        {
            var verdict = quota.Offer(name, 10);
            if (verdict is KnowledgeBaseVerdict.UpToDate or KnowledgeBaseVerdict.Unreadable) continue;
            if (verdict == KnowledgeBaseVerdict.Full) break;
            taken.Add(name);
        }
        return (taken, quota.UpToDate, quota.Skipped);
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
    public void ChangedSize_IsTakenAgain_EvenAfterAnError()
    {
        var inBase = Base(InBase(Files[0], 99), InBase(Files[1], 99, status: "error", error: "boom"), InBase(Files[2], 10));
        var (taken, upToDate) = Run(inBase, maxFiles: 10);
        Assert.Equal(new[] { Files[0], Files[1] }, taken);
        Assert.Equal(1, upToDate);
    }

    [Fact]
    public void FilesEzRagCouldNotRead_AreSkippedWithoutUsingTheLimit_AndReportedSeparately()
    {
        var inBase = Base(
            InBase(Files[0], 10, status: "error", error: "The PDF is broken."),
            InBase(Files[1], 10, status: "unsupported", error: "Unsupported file type .xyz."));

        var (taken, upToDate, skipped) = RunWith(Files, inBase, maxFiles: 1);

        Assert.Equal(new[] { Files[2] }, taken);
        Assert.Equal(0, upToDate);
        Assert.Collection(skipped,
            s => { Assert.Equal(Files[0], s.Name); Assert.Equal(KnowledgeBaseSkipReason.EzRagError, s.Reason); Assert.Equal("The PDF is broken.", s.Detail); },
            s => { Assert.Equal(Files[1], s.Name); Assert.Equal(KnowledgeBaseSkipReason.EzRagUnsupported, s.Reason); Assert.Equal("Unsupported file type .xyz.", s.Detail); });
    }

    [Fact]
    public void ManyBrokenFiles_DoNotStopRepeatedCallsFromReachingTheRest()
    {
        // До исправления сорок «битых» файлов с прошлой ошибкой каждый вызов занимали весь лимит, и остальное не загружалось никогда.
        var names = Enumerable.Range(0, 40).Select(i => $"pilot/o/broken{i}.pdf")
            .Concat(Enumerable.Range(0, 7).Select(i => $"pilot/o/new{i}.pdf")).ToList();
        var inBase = Base(names.Take(40).Select(n => InBase(n, 10, status: "error", error: "bad")).ToArray());

        var seen = new List<string>();
        for (var call = 1; call <= 10; call++)
        {
            var (taken, _, skipped) = RunWith(names, inBase, maxFiles: 3);
            Assert.Equal(40, skipped.Count);
            if (taken.Count == 0) break;
            seen.AddRange(taken);
            foreach (var name in taken) inBase[name] = InBase(name, 10);
        }

        Assert.Equal(names.Skip(40), seen);
    }

    [Fact]
    public void RetryUnreadable_TakesThemAgain_AndTheyUseTheLimit()
    {
        var inBase = Base(
            InBase(Files[0], 10, status: "error", error: "model down"),
            InBase(Files[1], 10, status: "unsupported", error: "Docling is not configured."),
            InBase(Files[2], 10));

        var (taken, upToDate, skipped) = RunWith(Files, inBase, maxFiles: 1, retryUnreadable: true);

        Assert.Equal(new[] { Files[0] }, taken); // лимит 1: второй уже не влез, сбор остановился
        Assert.Equal(0, upToDate);
        Assert.Empty(skipped);

        var (all, _, _) = RunWith(Files, inBase, maxFiles: 10, retryUnreadable: true);
        Assert.Equal(new[] { Files[0], Files[1] }, all); // Files[2] уже загружен
    }

    [Fact]
    public void Force_TakesUnreadableToo()
    {
        var inBase = Base(InBase(Files[0], 10, status: "error"), InBase(Files[1], 10, status: "unsupported"));
        var (taken, _, skipped) = RunWith(Files, inBase, maxFiles: 10, force: true);
        Assert.Equal(Files, taken);
        Assert.Empty(skipped);
    }

    [Fact]
    public void InProgressStatuses_AreUpToDate_NotUnreadable()
    {
        var inBase = Base(InBase(Files[0], 10, status: "uploaded"), InBase(Files[1], 10, status: "queued"), InBase(Files[2], 10, status: "working"));
        var (taken, upToDate, skipped) = RunWith(Files, inBase, maxFiles: 10);
        Assert.Empty(taken);
        Assert.Equal(3, upToDate);
        Assert.Empty(skipped);
    }

    [Theory]
    [InlineData("pilot/o/archive.zip")]
    [InlineData("pilot/o/Setup.EXE")]
    [InlineData("pilot/o/план.xps")]
    [InlineData("pilot/o/model.rvt")]
    [InlineData("pilot/o/video.mp4")]
    public void KnownUnreadableFormats_AreSkippedBeforeCounting_EvenWithForce(string name)
    {
        foreach (var force in new[] { false, true })
        {
            var (taken, upToDate, skipped) = RunWith(new[] { name, Files[0] }, Base(), maxFiles: 1, force: force);
            Assert.Equal(new[] { Files[0] }, taken); // лимит 1 достался настоящему файлу, а не архиву перед ним
            Assert.Equal(0, upToDate);
            var one = Assert.Single(skipped);
            Assert.Equal(name, one.Name);
            Assert.Equal(KnowledgeBaseSkipReason.KnownBinary, one.Reason);
        }
    }

    [Fact]
    public void KnownUnreadableFormat_NamedInExtensions_IsSent()
    {
        var (taken, _, skipped) = RunWith(new[] { "pilot/o/план.xps" }, Base(), maxFiles: 5, skipKnownUnreadable: false);
        Assert.Equal(new[] { "pilot/o/план.xps" }, taken);
        Assert.Empty(skipped);
    }

    [Fact]
    public void ReadableFormats_AreNeverInTheKnownUnreadableList()
    {
        // Страховка от опечатки в списке: всё, что EzRag читает (README EzRag, FileKinds), должно проходить.
        foreach (var ext in new[] { "pdf", "docx", "doc", "xlsx", "xls", "pptx", "rtf", "txt", "md", "csv", "json", "xml", "cs", "py",
                     "png", "jpg", "jpeg", "tif", "tiff", "bmp", "gif", "webp", "dxf", "dwg", "repx", "frx", "html", "epub", "ifc" })
            Assert.False(KnowledgeBaseReadability.IsKnownUnreadable(ext), ext);

        Assert.True(KnowledgeBaseReadability.IsKnownUnreadable(".ZIP"));
        Assert.False(KnowledgeBaseReadability.IsKnownUnreadable(""));
        Assert.False(KnowledgeBaseReadability.IsKnownUnreadable(null));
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

    // ---- текст отчёта ----

    private static KnowledgeBaseSkipped Skip(string file, KnowledgeBaseSkipReason reason, string detail = "") =>
        new($"pilot/{Guid.Parse("11111111-2222-3333-4444-555555555555"):D}/{file}", reason, detail);

    [Fact]
    public void Report_IsEmpty_WhenNothingWasSkipped() =>
        Assert.Equal("", KnowledgeBaseSkipReport.Describe(Array.Empty<KnowledgeBaseSkipped>()));

    [Fact]
    public void Report_GroupsKnownFormatsByExtension_AndListsEzRagFailuresWithReason()
    {
        var text = KnowledgeBaseSkipReport.Describe(new[]
        {
            Skip("a.zip", KnowledgeBaseSkipReason.KnownBinary),
            Skip("b.zip", KnowledgeBaseSkipReason.KnownBinary),
            Skip("c.xps", KnowledgeBaseSkipReason.KnownBinary),
            Skip("broken.pdf", KnowledgeBaseSkipReason.EzRagError, "The PDF is broken."),
            Skip("data.xyz", KnowledgeBaseSkipReason.EzRagUnsupported, "Unsupported file type .xyz."),
        });

        Assert.Contains("не входят: 5.", text);
        Assert.Contains("zip: 2, xps: 1", text);
        Assert.Contains("broken.pdf: error — The PDF is broken.", text);
        Assert.Contains("data.xyz: unsupported — Unsupported file type .xyz.", text);
        Assert.Contains("retryUnreadable=true", text);
        Assert.Contains("extensions", text);
        Assert.DoesNotContain("pilot/", text); // имя файла без служебного префикса
    }

    [Fact]
    public void Report_WithOnlyKnownFormats_DoesNotOfferRetry()
    {
        var text = KnowledgeBaseSkipReport.Describe(new[] { Skip("a.zip", KnowledgeBaseSkipReason.KnownBinary) });
        Assert.DoesNotContain("retryUnreadable", text);
        Assert.Contains("extensions", text);
    }

    [Fact]
    public void Report_CutsLongListsAndLongReasons_AndNotesTruncation()
    {
        var many = Enumerable.Range(0, 25).Select(i => Skip($"f{i}.pdf", KnowledgeBaseSkipReason.EzRagError, new string('x', 400))).ToList();
        var text = KnowledgeBaseSkipReport.Describe(many, truncated: true);

        Assert.Contains("среди просмотренных до остановки", text);
        Assert.Contains("… и ещё 15.", text);
        Assert.Contains("f9.pdf", text);
        Assert.DoesNotContain("f10.pdf", text);
        Assert.DoesNotContain(new string('x', 200), text);
    }

    [Theory]
    [InlineData(0, 0, 0, "Нечего загружать.")]
    [InlineData(4, 0, 0, "В объектах (4) нет подходящих файлов.")]
    [InlineData(4, 3, 0, "Все файлы уже в базе знаний (без изменений: 3)")]
    [InlineData(4, 0, 2, "Загружать нечего: все подходящие файлы нечитаемые.")]
    [InlineData(4, 3, 2, "остальные подходящие файлы нечитаемые")]
    public void NothingToUpload_SaysWhy(int objects, int upToDate, int unreadable, string expected)
    {
        var skipped = Enumerable.Range(0, unreadable).Select(i => Skip($"f{i}.zip", KnowledgeBaseSkipReason.KnownBinary)).ToList();
        var text = KnowledgeBaseSkipReport.NothingToUpload(objects, new HashSet<string>(), upToDate, skipped);
        Assert.Contains(expected, text);
        Assert.Equal(unreadable > 0, text.Contains("не входят"));
    }

    [Fact]
    public void NothingToUpload_NamesTheWantedExtensions()
    {
        var text = KnowledgeBaseSkipReport.NothingToUpload(2, new HashSet<string> { "dwg" }, 0, Array.Empty<KnowledgeBaseSkipped>());
        Assert.Equal("В объектах (2) нет подходящих файлов с расширениями dwg.", text);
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
