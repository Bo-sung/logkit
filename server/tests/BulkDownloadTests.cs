using System.IO.Compression;
using System.Text;
using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// 월 일괄 내려받기(ZIP 묶음·통합 CSV)의 HTTP 규약을 검증한다.
/// 프로젝트 열람 키로는 자기 프로젝트 세션만 묶이고, 업로드 키는 읽지 못한다.
/// </summary>
public sealed class BulkDownloadTests
{
    private const string Month = "2024-06";
    private const string AlphaOne = "alpha-one-2024-06";
    private const string AlphaTwo = "alpha-two-2024-06";
    private const string BetaOne = "beta-one-2024-06";
    private const string Mismatch = "mismatch-2024-06";

    private const string SummaryHeader = "session_id,date_utc,duration_sec,ended_cleanly,total,warnings,errors,exceptions,is_editor,platform,app_version,project";
    private const string CsvHeader = "timestamp_utc,level,category,scene,message,data_json,stack_trace";

    private sealed record BytesReply(int Status, byte[] Body, string Disposition, Dictionary<string, string> Headers)
    {
        public string Header(string name) => Headers.TryGetValue(name, out string? value) ? value : string.Empty;
    }

    /// <summary>두 프로젝트 세션과 "요약은 alpha, 메타는 beta"인 어긋난 세션을 배치한다.</summary>
    private static void Seed(string dataRoot)
    {
        ServerOptions options = new() { DataPath = dataRoot };
        CsvSessionStore store = new(options);
        store.EnsureDirectories();

        Save(store, AlphaOne, ServerProcess.ProjectAlpha, "alpha-one-marker");
        Save(store, AlphaTwo, ServerProcess.ProjectAlpha, "alpha-two-marker");
        Save(store, BetaOne, ServerProcess.ProjectBeta, "beta-marker");
        Save(store, Mismatch, ServerProcess.ProjectBeta, "mismatch-marker");

        StringBuilder text = new();
        text.Append(SummaryHeader).Append("\r\n");
        text.Append(AlphaOne).Append(",2024-06-01 10:00:00,300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        text.Append(AlphaTwo).Append(",2024-06-02 10:00:00,300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        text.Append(BetaOne).Append(",2024-06-03 10:00:00,300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectBeta).Append("\r\n");
        text.Append(Mismatch).Append(",2024-06-04 10:00:00,300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        Directory.CreateDirectory(Path.Combine(dataRoot, "summary"));
        File.WriteAllText(Path.Combine(dataRoot, "summary", Month + ".csv"), text.ToString(), TempStore.PlainUtf8);
    }

    private static void Save(CsvSessionStore store, string sessionId, string project, string marker)
    {
        SaveEntries(store, sessionId, project, new[] { TempStore.Entry(marker) }, marker);
    }

    private static void SaveEntries(CsvSessionStore store, string sessionId, string project, LogEntry[] entries, string marker, bool isEditor = false)
    {
        UploadBatch batch = new()
        {
            SessionId = sessionId,
            Project = project,
            StartedAtUtc = "2024-06-01T10:00:00.000Z",
            EndedAtUtc = "2024-06-01T10:05:00.000Z",
            AppVersion = "1.0.0",
            UnityVersion = "2022.3.0f1",
            Platform = isEditor ? "WindowsEditor" : "TestPlayer",
            IsEditor = isEditor,
            EndedCleanly = true,
            Truncated = false,
            PartIndex = 0,
            Metrics = Array.Empty<MetricSample>(),
            Entries = entries,
        };

        store.SavePartFiles(batch, Encoding.UTF8.GetBytes("{\"message\":\"" + marker + "\"}"), rawBodyIsGzip: false);
        store.RebuildSession(sessionId);
    }

    /// <summary>키를 헤더에 넣어 GET 하고 본문을 바이트로 받는다.</summary>
    private static async Task<BytesReply> GetBytesAsync(ServerProcess server, string path, string? apiKey)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, server.BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (apiKey is not null)
        {
            request.Headers.Add("X-Api-Key", apiKey);
        }

        using HttpResponseMessage response = await server.Http.SendAsync(request);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        string disposition = response.Content.Headers.TryGetValues("Content-Disposition", out IEnumerable<string>? values)
            ? string.Join(" ", values)
            : string.Empty;
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, IEnumerable<string> headerValues) in response.Headers)
        {
            headers[name] = string.Join(" ", headerValues);
        }

        foreach ((string name, IEnumerable<string> headerValues) in response.Content.Headers)
        {
            headers[name] = string.Join(" ", headerValues);
        }

        return new BytesReply((int)response.StatusCode, body, disposition, headers);
    }

    private static Dictionary<string, byte[]> Unzip(byte[] bytes)
    {
        using MemoryStream stream = new(bytes);
        using ZipArchive archive = new(stream, ZipArchiveMode.Read);
        Dictionary<string, byte[]> entries = new(StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            using MemoryStream copy = new();
            entry.Open().CopyTo(copy);
            entries[entry.FullName] = copy.ToArray();
        }

        return entries;
    }

    /// <summary>ZIP CSV: 프로젝트 열람 키면 자기 프로젝트 세션 파일만 들어가고 manifest가 붙는다.</summary>
    [Fact]
    public async Task MonthZipCsv_AlphaReadKey_ContainsOnlyAlphaSessions()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        BytesReply reply = await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=csv", ServerProcess.AlphaReadKey);

        Assert.Equal(200, reply.Status);
        Assert.Contains(".zip", reply.Disposition);
        Dictionary<string, byte[]> entries = Unzip(reply.Body);
        Assert.Equal(
            new[] { "_manifest.txt", AlphaOne + ".csv", AlphaTwo + ".csv" }.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        string alphaCsv = Encoding.UTF8.GetString(entries[AlphaOne + ".csv"]);
        Assert.Contains(CsvHeader, alphaCsv);
        Assert.Contains("alpha-one-marker", alphaCsv);
        Assert.Contains("sessions=2", Encoding.UTF8.GetString(entries["_manifest.txt"]));
        Assert.DoesNotContain(entries.Keys, k => k.Contains("beta", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entries.Keys, k => k.Contains("mismatch", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>ZIP RAW: 관리 키면 프로젝트를 가리지 않고 원문 gzip 파트가 들어간다.</summary>
    [Fact]
    public async Task MonthZipRaw_Admin_ContainsRawPartsForAllProjects()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        BytesReply reply = await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=raw", ServerProcess.AdminKey);

        Assert.Equal(200, reply.Status);
        Dictionary<string, byte[]> entries = Unzip(reply.Body);
        Assert.Contains(AlphaOne + ".p0000.jsonl.gz", entries.Keys);
        Assert.Contains(BetaOne + ".p0000.jsonl.gz", entries.Keys);

        using MemoryStream gzip = new(entries[BetaOne + ".p0000.jsonl.gz"]);
        using GZipStream decompress = new(gzip, CompressionMode.Decompress);
        using StreamReader reader = new(decompress, Encoding.UTF8);
        Assert.Contains("beta-marker", reader.ReadToEnd());
    }

    /// <summary>통합 CSV: session_id 열이 붙고 헤더는 한 번만 나오며, 열람 키 범위를 벗어난 세션은 빠진다.</summary>
    [Fact]
    public async Task MonthCsv_AlphaReadKey_MergesWithSessionIdColumn()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        BytesReply reply = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", ServerProcess.AlphaReadKey);

        Assert.Equal(200, reply.Status);
        Assert.Contains(".csv", reply.Disposition);
        string text = Encoding.UTF8.GetString(reply.Body).TrimStart('\ufeff');
        Assert.StartsWith("session_id," + CsvHeader + "\r\n", text);
        Assert.Equal(1, text.Split(CsvHeader).Length - 1);
        Assert.Contains(AlphaOne + ",", text);
        Assert.Contains("alpha-one-marker", text);
        Assert.Contains("alpha-two-marker", text);
        Assert.DoesNotContain("beta-marker", text);
        Assert.DoesNotContain("mismatch-marker", text);
        Assert.DoesNotContain(BetaOne, text);
    }

    /// <summary>다중 행과 인용 개행(스택트레이스)이 있는 세션도 모든 레코드마다 session_id가 정확히 붙는다.</summary>
    [Fact]
    public async Task MonthCsv_MultiRowAndMultilineFields_PrefixesEveryRecordCorrectly()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        ServerOptions options = new() { DataPath = server.DataPath };
        CsvSessionStore store = new(options);
        store.EnsureDirectories();

        LogEntry multiline = TempStore.Entry("second \"quoted\"\nline");
        multiline.StackTrace = "at Foo.Bar()\nat Baz.Qux()";
        SaveEntries(store, AlphaOne, ServerProcess.ProjectAlpha, new[]
        {
            TempStore.Entry("row-1"),
            multiline,
            TempStore.Entry("row-3"),
        }, "alpha-multi");
        SaveEntries(store, AlphaTwo, ServerProcess.ProjectAlpha, new[]
        {
            TempStore.Entry("other-1"),
            TempStore.Entry("other-2"),
        }, "alpha-two-multi");

        StringBuilder summary = new();
        summary.Append(SummaryHeader).Append("\r\n");
        summary.Append(AlphaOne).Append(",2024-06-01 10:00:00,300.0,true,3,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        summary.Append(AlphaTwo).Append(",2024-06-02 10:00:00,300.0,true,2,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        Directory.CreateDirectory(Path.Combine(server.DataPath, "summary"));
        File.WriteAllText(Path.Combine(server.DataPath, "summary", Month + ".csv"), summary.ToString(), TempStore.PlainUtf8);

        BytesReply reply = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", ServerProcess.AlphaReadKey);

        Assert.Equal(200, reply.Status);
        string text = Encoding.UTF8.GetString(reply.Body).TrimStart('\ufeff');
        List<string[]> rows = CsvText.ParseRows(text);
        Assert.Equal(6, rows.Count); // header + 3 + 2
        Assert.Equal("session_id", rows[0][0]);
        Assert.All(rows, r => Assert.Equal(8, r.Length));
        Assert.Equal(AlphaOne, rows[1][0]);
        Assert.Equal("row-1", rows[1][5]);
        Assert.Equal(AlphaOne, rows[2][0]);
        Assert.Equal("second \"quoted\"\nline", rows[2][5]);
        Assert.Equal("at Foo.Bar()\nat Baz.Qux()", rows[2][7]);
        Assert.Equal(AlphaOne, rows[3][0]);
        Assert.Equal("row-3", rows[3][5]);
        Assert.Equal(AlphaTwo, rows[4][0]);
        Assert.Equal("other-1", rows[4][5]);
        Assert.Equal(AlphaTwo, rows[5][0]);
        Assert.Equal("other-2", rows[5][5]);
    }

    /// <summary>형식 오류는 400, 파일이 없는 월은 404, 업로드 키는 읽지 못한다.</summary>
    [Fact]
    public async Task MonthDownloads_InvalidFormatMissingMonthAndUploadKey()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        Assert.Equal(400, (await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=wat", ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetBytesAsync(server, "/api/downloads/months/2024-6.zip?format=csv", ServerProcess.AdminKey)).Status);
        Assert.Equal(404, (await GetBytesAsync(server, "/api/downloads/months/2024-07.zip?format=csv", ServerProcess.AdminKey)).Status);
        Assert.Equal(404, (await GetBytesAsync(server, "/api/downloads/months/2024-07.csv", ServerProcess.AdminKey)).Status);
        Assert.Equal(403, (await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", ServerProcess.AlphaUploadKey)).Status);
        Assert.Equal(401, (await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", apiKey: null)).Status);
    }

    /// <summary>excludeEditor=true면 에디터 세션을 ZIP과 통합 CSV에서 제외하고, 남은 세션이 없으면 404를 돌려준다.</summary>
    [Fact]
    public async Task MonthDownloads_ExcludeEditor_FiltersOutEditorSessions()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        ServerOptions options = new() { DataPath = server.DataPath };
        CsvSessionStore store = new(options);
        store.EnsureDirectories();

        SaveEntries(store, AlphaOne, ServerProcess.ProjectAlpha, new[] { TempStore.Entry("player-row") }, "player-row", isEditor: false);
        SaveEntries(store, AlphaTwo, ServerProcess.ProjectAlpha, new[] { TempStore.Entry("editor-row") }, "editor-row", isEditor: true);
        SaveEntries(store, BetaOne, ServerProcess.ProjectBeta, new[] { TempStore.Entry("beta-editor-only") }, "beta-editor-only", isEditor: true);

        StringBuilder summary = new();
        summary.Append(SummaryHeader).Append("\r\n");
        summary.Append(AlphaOne).Append(",2024-06-01 10:00:00,300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        summary.Append(AlphaTwo).Append(",2024-06-02 10:00:00,300.0,true,1,0,0,0,true,WindowsEditor,1.0.0,").Append(ServerProcess.ProjectAlpha).Append("\r\n");
        summary.Append(BetaOne).Append(",2024-06-03 10:00:00,300.0,true,1,0,0,0,true,WindowsEditor,1.0.0,").Append(ServerProcess.ProjectBeta).Append("\r\n");
        Directory.CreateDirectory(Path.Combine(server.DataPath, "summary"));
        File.WriteAllText(Path.Combine(server.DataPath, "summary", Month + ".csv"), summary.ToString(), TempStore.PlainUtf8);

        BytesReply zip = await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=csv&excludeEditor=true", ServerProcess.AlphaReadKey);
        Assert.Equal(200, zip.Status);
        Assert.Contains("-noeditor.", zip.Disposition);
        Dictionary<string, byte[]> entries = Unzip(zip.Body);
        Assert.Equal(new[] { "_manifest.txt", AlphaOne + ".csv" }.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        string manifest = Encoding.UTF8.GetString(entries["_manifest.txt"]);
        Assert.Contains("excludeEditor=true", manifest);
        Assert.Contains("sessions=1", manifest);

        BytesReply csv = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv?excludeEditor=true", ServerProcess.AlphaReadKey);
        Assert.Equal(200, csv.Status);
        Assert.Contains("-noeditor.csv", csv.Disposition);
        string csvText = Encoding.UTF8.GetString(csv.Body).TrimStart('\ufeff');
        Assert.Contains("player-row", csvText);
        Assert.DoesNotContain("editor-row", csvText);
        Assert.DoesNotContain(AlphaTwo, csvText);

        // 기본값(미지정)은 에디터 세션도 포함한다.
        BytesReply fullCsv = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", ServerProcess.AlphaReadKey);
        Assert.Equal(200, fullCsv.Status);
        Assert.Contains("editor-row", Encoding.UTF8.GetString(fullCsv.Body));

        // 에디터 세션만 있는 프로젝트에서 excludeEditor=true면 404.
        BytesReply emptyBeta = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv?project={ServerProcess.ProjectBeta}&excludeEditor=true", ServerProcess.AdminKey);
        Assert.Equal(404, emptyBeta.Status);
    }

    /// <summary>대시보드에 월 일괄·선택 다운로드 버튼과 실시간 추출 현황 UI가 연결된다.</summary>
    [Fact]
    public void DashboardHtml_HasMonthBulkDownloadButtons()
    {
        Assert.Contains("id=\"dlexcludeeditor\"", DashboardPage.Html);
        Assert.Contains("excludeEditor", DashboardPage.Html);
        Assert.Contains("id=\"dlmonthcsv\"", DashboardPage.Html);
        Assert.Contains("id=\"dlmonthzipcsv\"", DashboardPage.Html);
        Assert.Contains("id=\"dlmonthzipraw\"", DashboardPage.Html);
        Assert.Contains("id=\"dlbox\"", DashboardPage.Html);
        Assert.Contains("id=\"dlbadge\"", DashboardPage.Html);
        Assert.Contains("id=\"dlfill\"", DashboardPage.Html);
        Assert.Contains("id=\"dlcancel\"", DashboardPage.Html);
        Assert.Contains("id=\"dlhist\"", DashboardPage.Html);
        Assert.Contains("id=\"sall\"", DashboardPage.Html);
        Assert.Contains("id=\"dlselcsv\"", DashboardPage.Html);
        Assert.Contains("id=\"dlselzipcsv\"", DashboardPage.Html);
        Assert.Contains("id=\"dlselzipraw\"", DashboardPage.Html);
        Assert.Contains("id=\"selnoeditor\"", DashboardPage.Html);
        Assert.Contains("AbortController", DashboardPage.Html);
        Assert.Contains("X-LogKit-Source-Bytes", DashboardPage.Html);
        Assert.Contains("/api/downloads/sessions", DashboardPage.Html);
        Assert.Contains("downloadFile(\"/api/sessions/\"", DashboardPage.Html);
        Assert.Contains("/api/downloads/months/", DashboardPage.Html);
        Assert.DoesNotContain("download(\"/api/sessions/", DashboardPage.Html);
    }

    /// <summary>월·단일 세션 다운로드 응답은 브라우저 진행률 표시용 X-LogKit-* 헤더를 포함한다.</summary>
    [Fact]
    public async Task Downloads_EmitProgressMetadataHeaders()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        BytesReply zipCsv = await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=csv", ServerProcess.AlphaReadKey);
        Assert.Equal(200, zipCsv.Status);
        Assert.Equal("2", zipCsv.Header("X-LogKit-Sessions"));
        Assert.Equal("2", zipCsv.Header("X-LogKit-Files"));
        Assert.Equal("1", zipCsv.Header("X-LogKit-Compressed"));
        Assert.True(long.Parse(zipCsv.Header("X-LogKit-Source-Bytes")) > 0);

        BytesReply zipRaw = await GetBytesAsync(server, $"/api/downloads/months/{Month}.zip?format=raw", ServerProcess.AlphaReadKey);
        Assert.Equal(200, zipRaw.Status);
        Assert.Equal("2", zipRaw.Header("X-LogKit-Sessions"));
        Assert.Equal("0", zipRaw.Header("X-LogKit-Compressed"));
        Assert.True(long.Parse(zipRaw.Header("X-LogKit-Source-Bytes")) > 0);

        BytesReply monthCsv = await GetBytesAsync(server, $"/api/downloads/months/{Month}.csv", ServerProcess.AlphaReadKey);
        Assert.Equal(200, monthCsv.Status);
        Assert.Equal("2", monthCsv.Header("X-LogKit-Sessions"));
        Assert.Equal("0", monthCsv.Header("X-LogKit-Compressed"));
        Assert.True(long.Parse(monthCsv.Header("X-LogKit-Source-Bytes")) > 0);

        BytesReply singleCsv = await GetBytesAsync(server, $"/api/sessions/{AlphaOne}/csv", ServerProcess.AlphaReadKey);
        Assert.Equal(200, singleCsv.Status);
        Assert.Equal("1", singleCsv.Header("X-LogKit-Sessions"));
        Assert.Equal("0", singleCsv.Header("X-LogKit-Compressed"));
        Assert.True(long.Parse(singleCsv.Header("X-LogKit-Source-Bytes")) > 0);

        BytesReply singleRaw = await GetBytesAsync(server, $"/api/sessions/{AlphaOne}/raw", ServerProcess.AlphaReadKey);
        Assert.Equal(200, singleRaw.Status);
        Assert.Equal("1", singleRaw.Header("X-LogKit-Sessions"));
        Assert.Equal("0", singleRaw.Header("X-LogKit-Compressed"));
        Assert.True(long.Parse(singleRaw.Header("X-LogKit-Source-Bytes")) > 0);
    }

    /// <summary>선택 세션 ZIP/CSV: 지정 세션만 묶이고, 프로젝트 열람 키는 권한 없는 세션을 제외한다.</summary>
    [Fact]
    public async Task SelectedSessionsDownload_EnforcesProjectScopeAndStreamsZipAndCsv()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath);

        // 1) Admin 키로 서로 다른 프로젝트 2개 선택 → CSV ZIP
        BytesReply adminZip = await GetBytesAsync(
            server,
            $"/api/downloads/sessions.zip?ids={AlphaOne},{BetaOne},{AlphaOne}&format=csv&month={Month}",
            ServerProcess.AdminKey);
        Assert.Equal(200, adminZip.Status);
        Assert.Contains($"logkit-{Month}-selected-2sessions.csv.zip", adminZip.Disposition);
        Assert.Equal("2", adminZip.Header("X-LogKit-Sessions"));
        Assert.Equal("2", adminZip.Header("X-LogKit-Requested-Sessions"));
        Assert.Equal("1", adminZip.Header("X-LogKit-Compressed"));
        Dictionary<string, byte[]> adminEntries = Unzip(adminZip.Body);
        Assert.Equal(
            new[] { "_manifest.txt", AlphaOne + ".csv", BetaOne + ".csv" }.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            adminEntries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Contains("mode=selected", Encoding.UTF8.GetString(adminEntries["_manifest.txt"]));

        // 2) 프로젝트 열람 키로 AlphaOne + BetaOne 요청 → BetaOne 자동 제외, AlphaOne만 포함
        BytesReply scopedZip = await GetBytesAsync(
            server,
            $"/api/downloads/sessions.zip?ids={AlphaOne},{BetaOne}&format=raw&month={Month}",
            ServerProcess.AlphaReadKey);
        Assert.Equal(200, scopedZip.Status);
        Assert.Equal("1", scopedZip.Header("X-LogKit-Sessions"));
        Assert.Equal("2", scopedZip.Header("X-LogKit-Requested-Sessions"));
        Assert.Equal("0", scopedZip.Header("X-LogKit-Compressed"));
        Dictionary<string, byte[]> scopedEntries = Unzip(scopedZip.Body);
        Assert.Contains(AlphaOne + ".p0000.jsonl.gz", scopedEntries.Keys);
        Assert.DoesNotContain(scopedEntries.Keys, k => k.Contains("beta", StringComparison.OrdinalIgnoreCase));

        // 3) 선택 통합 CSV: 지정 세션만 병합
        BytesReply selectedCsv = await GetBytesAsync(
            server,
            $"/api/downloads/sessions.csv?ids={AlphaOne},{AlphaTwo}&month={Month}",
            ServerProcess.AlphaReadKey);
        Assert.Equal(200, selectedCsv.Status);
        Assert.Contains($"logkit-{Month}-selected-2sessions.csv", selectedCsv.Disposition);
        Assert.Equal("2", selectedCsv.Header("X-LogKit-Sessions"));
        Assert.Equal("0", selectedCsv.Header("X-LogKit-Compressed"));
        string csvText = Encoding.UTF8.GetString(selectedCsv.Body).TrimStart('\ufeff');
        Assert.StartsWith("session_id," + CsvHeader + "\r\n", csvText);
        Assert.Contains("alpha-one-marker", csvText);
        Assert.Contains("alpha-two-marker", csvText);
        Assert.DoesNotContain("beta-marker", csvText);

        // 4) 권한 밖 세션만 요청하면 404, 잘못된 입력은 400, 업로드 키는 403, 무인증은 401
        Assert.Equal(404, (await GetBytesAsync(server, $"/api/downloads/sessions.zip?ids={BetaOne}&format=csv", ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(404, (await GetBytesAsync(server, "/api/downloads/sessions.csv?ids=nonexistent-session", ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetBytesAsync(server, "/api/downloads/sessions.csv", ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetBytesAsync(server, "/api/downloads/sessions.csv?ids=../bad", ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetBytesAsync(server, $"/api/downloads/sessions.zip?ids={AlphaOne}&format=invalid", ServerProcess.AdminKey)).Status);
        Assert.Equal(403, (await GetBytesAsync(server, $"/api/downloads/sessions.csv?ids={AlphaOne}", ServerProcess.AlphaUploadKey)).Status);
        Assert.Equal(401, (await GetBytesAsync(server, $"/api/downloads/sessions.csv?ids={AlphaOne}", apiKey: null)).Status);
    }
}
