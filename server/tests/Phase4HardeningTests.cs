using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// Phase 4 강화 항목의 회귀 테스트. 다루는 계약은 일곱 가지.
/// ① <c>?key=</c> 쿼리 인증은 내려받기(GET/HEAD) 경로에서만 통과하고 변경·목록 경로는 401,
/// ② 모든 응답의 보안 헤더(nosniff·DENY·no-referrer)와 /dashboard 의 Content-Security-Policy,
/// ③ GET /api/projects 의 canMutate·trashRetentionDays,
/// ④ 수신함 용량 상한(MaxInboxBytes) 초과 시 POST /api/logs 의 503,
/// ⑤ CSV 수식 접두(= + @_tab CR "-"+"cmd") 중화와 음수(-42.5) 보존,
/// ⑥ MetricMath.ParseSum 의 비유한값(NaN·Infinity) 0 처리,
/// ⑦ KeepRawJsonl 이 꺼져 있어도 만료된 raw 파일을 정리하는 DeleteExpiredRawFiles.
/// HTTP 규약은 ServerProcess 로 실제 LogServer.dll 자식 프로세스를 띄워 확인하고, 파일·계산 규약은
/// TempStore 와 직접 호출로 확인한다. 테스트 전용 값은 운영에서 쓰지 않는 문자열만 쓴다.
/// </summary>
public sealed class Phase4HardeningTests
{
    /// <summary>proj_alpha 의 세션. 내려받기와 삭제 대상 확인에 쓴다.</summary>
    private const string AlphaSession = "p4-hard-alpha";

    /// <summary>proj_beta 의 세션. /api/projects 의 프로젝트 목록 확인에만 쓴다.</summary>
    private const string BetaSession = "p4-hard-beta";

    /// <summary>월 요약 CSV 를 배치하는 월.</summary>
    private const string Month = "2024-06";

    /// <summary>수식 접두 후보를 저장하는 세션(테스트 ⑤).</summary>
    private const string FormulaSession = "p4-formula-session";

    /// <summary>용량 상한을 확인하기 위해 업로드하는 세션 이름(테스트 ④).</summary>
    private const string InboxProbeSession = "p4-inbox-probe";

    /// <summary>용량 상한 이하의 본문이 수신함에 들어가는지 보는 대조군의 세션 이름(테스트 ④).</summary>
    private const string TinySessionId = "p4-tiny";

    /// <summary>세션 통합 CSV 헤더. CsvSessionStore 가 쓰는 열 순서와 같아야 한다.</summary>
    private const string CsvHeader = "timestamp_utc,level,category,scene,message,data_json,stack_trace";

    /// <summary>월 요약 CSV 헤더. SessionSummary.SUMMARY_HEADER 와 같아야 한다.</summary>
    private const string SummaryHeader = "session_id,date_utc,duration_sec,ended_cleanly,total,warnings,errors,exceptions,is_editor,platform,app_version,project";

    /// <summary>세션 지표 CSV 헤더. CsvSessionStore.METRICS_HEADER 와 같아야 한다.</summary>
    private const string MetricsHeader = "metric_key,count,sum";

    /// <summary>통합 CSV 에서 message 열의 번호(0 기준)와 전체 열의 개수.</summary>
    private const int MessageColumn = 4;
    private const int ColumnCount = 7;

    /// <summary>테스트 전용 지표 키.</summary>
    private const string MetricKey = "p4_metric_hits";

    /// <summary>ServerProcess 가 자식 설정에 쓰는 TrashRetentionDays. /api/projects 의 값과 비교한다.</summary>
    private const int ExpectedTrashRetentionDays = 7;

    /// <summary>수신함 용량 상한(바이트)으로 쓸 값. 이보다 큰 본문이면 503, 같거나 작으면 수신됨을 확인한다.</summary>
    private const long InboxLimitBytes = 64L;

    // ------------------------------------------------------------------ 수식 접두 후보(테스트 ⑤)

    private const string FormulaEquals = "=SUM(A1)";
    private const string FormulaPlus = "+1+1";
    private const string FormulaAt = "@HYPERLINK(\"x\")";
    private const string FormulaDashCommand = "-cmd calc";
    private const string FormulaTab = "\ttab-prefix";
    private const string FormulaCarriageReturn = "\rcr-prefix";

    /// <summary>수식이 아닌 정상 음수. 중화 대상이 아니라 그대로 남아야 한다.</summary>
    private const string NegativeNumber = "-42.5";

    /// <summary>HTTP 응답의 상태코드·본문·헤더 스냅샷. 응답이 끝나기 전에 복사해 보관한다.</summary>
    private readonly record struct Reply(int Status, string Body, IReadOnlyDictionary<string, string> Headers)
    {
        /// <summary>지정한 헤더의 값 여러 개를 공백으로 이은 문자열. 헤더가 없으면 빈 문자열.</summary>
        public string Header(string name) => Headers.TryGetValue(name, out string? value) ? value : string.Empty;
    }

    // ------------------------------------------------------------------ ① ?key= 쿼리 인증의 허용 범위

    /// <summary>
    /// ?key= 쿼리 인증의 허용 범위. 내려받기 경로(GET·HEAD: 세션 csv·raw, 월 요약 csv, 내보내기 csv·meta·metrics)는
    /// 헤더 없이 ?key= 만으로 200, 삭제·업로드·목록 경로는 같은 관리 키 값이라도 401 이다.
    /// 401 이 나온 DELETE 는 아무것도 옮기지 않고(세션 파일 유지·휴지통 비음), 같은 DELETE 를 X-Api-Key 헤더로
    /// 보내면 200 을 주며 휴지통으로 옮겨진다.
    /// </summary>
    [Fact]
    public async Task QueryKey_AllowedOnlyOnDownloadGetEndpoints_RejectedOnMutationsAndList()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath, (AlphaSession, ServerProcess.ProjectAlpha));
        string query = "?key=" + ServerProcess.AdminKey;

        foreach (string path in DownloadPaths(AlphaSession))
        {
            Reply download = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, path + query, apiKey: null);
            Assert.Equal(200, download.Status);
            Assert.Contains("nosniff", download.Header("X-Content-Type-Options"));
        }

        // HEAD 도 내려받기 경로에서 ?key= 인증은 통과한다(MapGet 라우팅 특성상 405 반환, 401이 아님).
        Assert.Equal(405, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Head,
            "/api/sessions/" + AlphaSession + "/csv" + query, apiKey: null)).Status);

        // 변경·목록 경로는 ?key= 를 인증으로 인정하지 않는다. 관리 키 값이어도 401 이고, 403 이 아니라 401 이어야 한다.
        Assert.Equal(401, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Delete,
            "/api/sessions/" + AlphaSession + query, apiKey: null)).Status);
        Assert.Equal(401, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Post, "/api/logs" + query,
            apiKey: null, body: Encoding.UTF8.GetBytes(UploadBodyJson(InboxProbeSession)))).Status);
        Assert.Equal(401, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/months" + query, apiKey: null)).Status);
        Assert.Equal(401, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/projects" + query, apiKey: null)).Status);
        Assert.Equal(401, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get,
            "/api/sessions/" + AlphaSession + query, apiKey: null)).Status);

        // 거부된 DELETE 는 세션을 건드리지 않았다.
        string mergedCsv = Path.Combine(server.DataPath, "sessions", AlphaSession + ".csv");
        Assert.True(File.Exists(mergedCsv), "401 로 거부된 DELETE 가 세션 통합 CSV 를 옮겼다.");
        Reply trash = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/trash", ServerProcess.AdminKey);
        Assert.Equal(200, trash.Status);
        Assert.DoesNotContain(AlphaSession, trash.Body);

        // 같은 요청을 X-Api-Key 헤더로 보내면 정상 삭제(200)이고, 세션 파일은 휴지통으로 사라진다.
        Reply delete = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Delete,
            "/api/sessions/" + AlphaSession, ServerProcess.AdminKey);
        Assert.Equal(200, delete.Status);
        Assert.Contains("movedToTrash", delete.Body);
        Assert.False(File.Exists(mergedCsv));

        Reply trashAfter = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/trash", ServerProcess.AdminKey);
        Assert.Equal(200, trashAfter.Status);
        Assert.Contains(AlphaSession, trashAfter.Body);
    }

    // ------------------------------------------------------------------ ② 보안 응답 헤더

    /// <summary>
    /// 보안 헤더 회귀. /dashboard(인증 없음)와 /api/months(헤더 인증), 그리고 인증이 거부된 401 응답까지
    /// X-Content-Type-Options: nosniff·X-Frame-Options: DENY·Referrer-Policy: no-referrer 를 담고,
    /// /dashboard 에는 Content-Security-Policy 가 추가로 붙는다.
    /// </summary>
    [Fact]
    public async Task SecurityHeaders_PresentOnDashboardAndApi()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();

        Reply dashboard = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/dashboard", apiKey: null);
        Assert.Equal(200, dashboard.Status);
        AssertCommonSecurityHeaders(dashboard);
        string csp = dashboard.Header("Content-Security-Policy");
        Assert.NotEmpty(csp);
        Assert.Contains("default-src", csp);

        Reply months = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/months", ServerProcess.AdminKey);
        Assert.Equal(200, months.Status);
        AssertCommonSecurityHeaders(months);

        Reply denied = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/months", apiKey: null);
        Assert.Equal(401, denied.Status);
        AssertCommonSecurityHeaders(denied);

        Reply health = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/health", apiKey: null);
        Assert.Equal(200, health.Status);
        AssertCommonSecurityHeaders(health);
    }

    // ------------------------------------------------------------------ ③ /api/projects

    /// <summary>
     /// GET /api/projects 의 canMutate·trashRetentionDays. 관리 키는 canMutate true, 공용 열람 키와
     /// 프로젝트 열람 키는 false. trashRetentionDays 는 자식 설정의 값(7)과 같고, 프로젝트 열람 키는
     /// scope 에 자기 프로젝트 이름만 담고 목록도 그 프로젝트 하나로 제한된다.
     /// </summary>
    [Fact]
    public async Task ProjectsEndpoint_ReportsCanMutateAndTrashRetentionDays()
    {
        await using ServerProcess server = await ServerProcess.StartAsync();
        Seed(server.DataPath, (AlphaSession, ServerProcess.ProjectAlpha), (BetaSession, ServerProcess.ProjectBeta));

        Reply admin = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/projects", ServerProcess.AdminKey);
        Assert.Equal(200, admin.Status);
        Assert.True(JsonBool(admin.Body, "canMutate"), "관리 키인데 canMutate 가 false 다: " + admin.Body);
        Assert.Equal(ExpectedTrashRetentionDays, JsonInt(admin.Body, "trashRetentionDays"));
        Assert.True(string.IsNullOrEmpty(JsonString(admin.Body, "scope")), "관리 키의 scope 은 비어 있어야 한다: " + admin.Body);
        string[] names = ProjectNames(admin.Body);
        Assert.Contains(names, name => name == ServerProcess.ProjectAlpha);
        Assert.Contains(names, name => name == ServerProcess.ProjectBeta);

        Reply read = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/projects", ServerProcess.ReadKey);
        Assert.Equal(200, read.Status);
        Assert.False(JsonBool(read.Body, "canMutate"), "열람 키는 데이터를 바꿀 수 있다고 나온다: " + read.Body);
        Assert.Equal(ExpectedTrashRetentionDays, JsonInt(read.Body, "trashRetentionDays"));
        Assert.Equal(names, ProjectNames(read.Body));

        Reply scoped = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/api/projects", ServerProcess.AlphaReadKey);
        Assert.Equal(200, scoped.Status);
        Assert.False(JsonBool(scoped.Body, "canMutate"), "프로젝트 열람 키는 데이터를 바꿀 수 있다고 나온다: " + scoped.Body);
        Assert.Equal(ExpectedTrashRetentionDays, JsonInt(scoped.Body, "trashRetentionDays"));
        Assert.Equal(ServerProcess.ProjectAlpha, JsonString(scoped.Body, "scope"));
        string[] scopedNames = ProjectNames(scoped.Body);
        Assert.Single(scopedNames, name => name == ServerProcess.ProjectAlpha);
        Assert.DoesNotContain(scopedNames, name => name == ServerProcess.ProjectBeta);
    }

    // ------------------------------------------------------------------ ④ 수신함 용량 상한

    /// <summary>
     /// MaxInboxBytes 를 64바이트로 준 서버에서 그보다 큰 본문으로 POST /api/logs 하면 503 Service Unavailable.
     /// 상한 이하의 본문은 그대로 202 queued 를 받으므로, 503 이 용량 판단 때문에 나온 것임을 대조 확인한다.
     /// 서버는 503 뒤에도 /health 에 200 으로 살아 있어야 한다.
     /// </summary>
    [Fact]
    public async Task Upload_Returns503_WhenInboxExceedsMaxInboxBytes()
    {
        await using InboxLimitedServer server = await InboxLimitedServer.StartAsync(InboxLimitBytes);

        byte[] oversized = Encoding.UTF8.GetBytes(UploadBodyJson(InboxProbeSession));
        Assert.True(oversized.LongLength > InboxLimitBytes, "테스트 본문이 수신함 상한보다 크지 않으면 503 을 확인할 수 없다.");
        Assert.Equal(503, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Post, "/api/logs",
            ServerProcess.UploadKey, oversized)).Status);

        // 대조군: 상한 이하의 본문은 수신함에 들어간다.
        byte[] fits = Encoding.UTF8.GetBytes("{\"sessionId\":\"" + TinySessionId + "\",\"entries\":[]}");
        Assert.True(fits.LongLength <= InboxLimitBytes, "대조군 본문이 수신함 상한을 넘겼다.");
        Reply queued = await SendAsync(server.Http, server.BaseUrl, HttpMethod.Post, "/api/logs", ServerProcess.UploadKey, fits);
        Assert.Equal(202, queued.Status);
        Assert.Contains("queued", queued.Body);

        // 용량을 넘는 요청으로 서버가 죽지 않는다.
        Assert.Equal(200, (await SendAsync(server.Http, server.BaseUrl, HttpMethod.Get, "/health", apiKey: null)).Status);
    }

    // ------------------------------------------------------------------ ⑤ CSV 수식 주입

    /// <summary>
     /// 스프레드시트가 수식으로 실행할 수 있는 접두(= + @ · tab · CR · "-" 뒤에 숫자가 아닌 cmd)를 저장·병합해
     /// 통합 CSV 를 CsvText 로 다시 읽으면, 해당 항목은 앞에 ' 가 붙어 있고 원문은 그대로 남아 있다.
     /// 정상 음수 "-42.5" 는 중화 대상이 아니라 그대로이고, 모든 행은 정확히 7열이다.
     /// </summary>
    [Fact]
    public void CsvFormulaInjection_NeutralizedWithoutBreakingNegativeNumbers()
    {
        using TempStore temp = new();
        temp.Publish(temp.NewBatch(FormulaSession, TempStore.ProjectAlpha, 0, new[]
        {
            TempStore.Entry(FormulaEquals),
            TempStore.Entry(FormulaPlus),
            TempStore.Entry(FormulaAt),
        }), "{\"part\":0}");
        temp.Publish(temp.NewBatch(FormulaSession, TempStore.ProjectAlpha, 1, new[]
        {
            TempStore.Entry(FormulaDashCommand),
            TempStore.Entry(FormulaTab),
            TempStore.Entry(FormulaCarriageReturn),
            TempStore.Entry(NegativeNumber),
        }), "{\"part\":1}");

        List<string[]> rows = CsvText.ParseRows(StorageFile.ReadText(temp.Store.SessionCsvPath(FormulaSession)));

        // 헤더 1행 + 항목 7행, 모든 행이 7열.
        Assert.Equal(1 + 7, rows.Count);
        Assert.All(rows, row => Assert.Equal(ColumnCount, row.Length));
        Assert.Equal(CsvHeader.Split(','), rows[0]);

        // 수식 접두는 ' 로 무해해지고 원문은 뒤에 그대로 남는다.
        foreach (string formula in new[] { FormulaEquals, FormulaPlus, FormulaAt, FormulaDashCommand, FormulaTab })
        {
            Assert.Contains(rows, row => row[MessageColumn] == "'" + formula);
        }

        // 항목 앞에서 시작하던 CR 도 ' 로 막혀 있다(CR 은 LF 로 통일된 뒤에 남는다).
        Assert.Contains(rows, row => row[MessageColumn].StartsWith("'", StringComparison.Ordinal)
            && row[MessageColumn].Contains("cr-prefix", StringComparison.Ordinal));

        // 정상 음수는 중화되지 않고 그대로다.
        Assert.Contains(rows, row => row[MessageColumn] == NegativeNumber);

        // 그 어떤 행도 수식 접두로 시작하지 않는다.
        Assert.DoesNotContain(rows, row => row.Length > MessageColumn
            && row[MessageColumn].Length > 0
            && (row[MessageColumn][0] == '=' || row[MessageColumn][0] == '+' || row[MessageColumn][0] == '@'));
    }

    // ------------------------------------------------------------------ ⑥ 지표 합산의 유한값 보장

    /// <summary>
     /// MetricMath.ParseSum 은 "NaN"·"Infinity"·"-Infinity" 에서 0d 를 돌려 합계가 NaN 으로 오염되지 않게 한다.
     /// 정상값("12.5", 음수 "-42.5")은 그대로이고, 형식이 틀린 문자열도 0d 다.
     /// 같은 보장이 손상된 metrics.csv 를 ReadMetrics 로 읽는 경로에서도 성립하는지 함께 본다(합산·평균도 유한값).
    /// </summary>
    [Fact]
    public void MetricMath_ParseSum_GuardsNonFinite()
    {
        Assert.Equal(0d, MetricMath.ParseSum("NaN"));
        Assert.Equal(0d, MetricMath.ParseSum("Infinity"));
        Assert.Equal(0d, MetricMath.ParseSum("-Infinity"));
        Assert.Equal(0d, MetricMath.ParseSum("-NaN"));
        Assert.Equal(0d, MetricMath.ParseSum("not-a-number"));
        Assert.Equal(12.5, MetricMath.ParseSum("12.5"));
        Assert.Equal(-42.5, MetricMath.ParseSum("-42.5"));

        using TempStore temp = new();
        StorageFile.WriteAtomicText(temp.Store.MetricsCsvPath(FormulaSession),
            MetricsHeader + "\r\n"
            + MetricKey + ",3,NaN\r\n"
            + MetricKey + ",2,Infinity\r\n"
            + "p4_metric_loss,1,-Infinity\r\n"
            + "p4_metric_ok,2,12.5\r\n",
            TempStore.PlainUtf8);

        List<MetricSample> samples = temp.Store.ReadMetrics(FormulaSession);
        Assert.Equal(4, samples.Count);
        Assert.All(samples, sample => Assert.True(double.IsFinite(sample.Sum), "비유한값이 통과했다: " + sample.Key + "=" + sample.Sum));

        // 합산과 평균으로도 비유한값이 번지지 않는다.
        List<MetricStat> stats = MetricMath.ToStats(MetricMath.ToMap(samples));
        Assert.All(stats, stat => Assert.True(double.IsFinite(stat.Sum), "합계에 비유한값이 남았다: " + stat.Key));
        Assert.All(stats, stat => Assert.True(double.IsFinite(stat.Avg), "평균이 비유한값이다: " + stat.Key));
        MetricStat valid = stats.Single(stat => stat.Key == "p4_metric_ok");
        Assert.Equal(12.5, valid.Sum);
    }

    // ------------------------------------------------------------------ ⑦ raw 보존이 꺼져도 만료 파일 정리

    /// <summary>
     /// DeleteExpiredRawFiles 는 KeepRawJsonl 이 false 여도 raw 폴더에 남아 있던 만료 파일을 지운다
     /// (원문 보존을 꺼도 예전에 쌓인 파일이 디스크에 남지 않게 한다). 보존 일수(30일)를 넘긴 파일은 삭제되고
     /// 갓 쓴 파일은 남아 있어야 하며, 삭제 개수를 반환한다.
     /// </summary>
    [Fact]
    public void DeleteExpiredRawFiles_PrunesEvenWhenKeepRawJsonlIsFalse()
    {
        using TempStore temp = new();
        temp.Options.KeepRawJsonl = false;
        temp.Options.RawRetentionDays = 30;

        string expired = Path.Combine(temp.Store.RawDirectory, "p4-expired-raw.jsonl.gz");
        string fresh = Path.Combine(temp.Store.RawDirectory, "p4-fresh-raw.jsonl.gz");
        File.WriteAllText(expired, "p4-old-raw-line", TempStore.PlainUtf8);
        File.WriteAllText(fresh, "p4-new-raw-line", TempStore.PlainUtf8);
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-100));
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow);

        Assert.False(temp.Options.KeepRawJsonl);
        int deleted = temp.Store.DeleteExpiredRawFiles();

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(fresh));
    }

    // ------------------------------------------------------------------ ⑧ 대시보드 HTML

    /// <summary>
    /// 대시보드 HTML 은 내려받기를 blob(createObjectURL) 로 처리하고, 읽기 전용 키에서 변경 UI를 감추며
    /// (canMutate) 휴지통 안내에 trashRetentionDays 를 쓴다. URL 에 키를 붙여 location.href 로 이동하는
    /// 예전 방식은 남겨 두면 안 된다(키가 접근 이력과 서버 로그에 남는다).
    /// </summary>
    [Fact]
    public void DashboardHtml_UsesBlobDownloadAndGuardsReadOnlyUi()
    {
        Assert.Contains("createObjectURL", DashboardPage.Html);
        Assert.Contains("canMutate", DashboardPage.Html);
        Assert.Contains("trashRetentionDays", DashboardPage.Html);
        Assert.DoesNotContain("urlWithKey", DashboardPage.Html);
        Assert.DoesNotContain("location.href", DashboardPage.Html);
    }

    // ------------------------------------------------------------------ 공통 헬퍼

    /// <summary>?key= 로 200 을 받아야 하는 내려받기 경로. GET 과 HEAD 만 인증 쿼리를 허용한다.</summary>
    private static string[] DownloadPaths(string sessionId) => new[]
    {
        "/api/sessions/" + sessionId + "/csv",
        "/api/sessions/" + sessionId + "/raw",
        "/api/summary/" + Month + ".csv",
        "/api/export/sessions/" + sessionId + "/csv",
        "/api/export/sessions/" + sessionId + "/meta",
        "/api/export/sessions/" + sessionId + "/metrics",
    };

    /// <summary>모든 응답에 들어 있어야 하는 세 헤더. 값이 하나라도 빠져 있으면 실패 메시지에 실제 값을 남긴다.</summary>
    private static void AssertCommonSecurityHeaders(Reply reply)
    {
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
        Assert.Equal("DENY", reply.Header("X-Frame-Options"));
        Assert.Equal("no-referrer", reply.Header("Referrer-Policy"));
    }

    /// <summary>
    /// 요청을 한 번 보낸다. http·baseUrl·method·path 와 X-Api-Key 헤더 값, 본문 바이트를 입력으로 받아
    /// 상태코드·본문·헤더 스냅샷을 돌려준다. 헤더를 넘기지 않으면 쿼리만의 인증 상태를 확인할 수 있다.
    /// Accept-Encoding: identity 로 압축을 꺼 본문 문자열 비교를 단순하게 한다.
    /// </summary>
    private static async Task<Reply> SendAsync(
        HttpClient http,
        string baseUrl,
        HttpMethod method,
        string path,
        string? apiKey,
        byte[]? body = null)
    {
        using HttpRequestMessage request = new(method, baseUrl + path);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (apiKey is not null)
        {
            request.Headers.Add("X-Api-Key", apiKey);
        }

        if (body is not null)
        {
            ByteArrayContent content = new(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
        }

        using HttpResponseMessage response = await http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, IEnumerable<string> values) in response.Headers)
        {
            headers[name] = string.Join(" ", values);
        }

        foreach ((string name, IEnumerable<string> values) in response.Content.Headers)
        {
            headers[name] = string.Join(" ", values);
        }

        return new Reply((int)response.StatusCode, text, headers);
    }

    /// <summary>
    /// 자식 서버의 data 루트에 세션 한 벌(파트 CSV·메타·지표 CSV·raw gzip 과 통합 CSV)과 월 요약 행을 배치한다.
    /// 서버 기동 뒤에 쓰더라도 저장 형식이 같아 실제 업로드와 같은 조회 결과를 낸다.
    /// </summary>
    private static void Seed(string dataRoot, params (string SessionId, string Project)[] sessions)
    {
        ServerOptions options = new() { DataPath = dataRoot };
        CsvSessionStore store = new(options);
        store.EnsureDirectories();

        List<(string SessionId, string Project, string DateUtc)> rows = new();
        for (int index = 0; index < sessions.Length; index++)
        {
            UploadBatch batch = new()
            {
                SessionId = sessions[index].SessionId,
                Project = sessions[index].Project,
                StartedAtUtc = "2024-06-07T10:00:00.000Z",
                EndedAtUtc = "2024-06-07T10:05:00.000Z",
                AppVersion = "1.0.0",
                UnityVersion = "2022.3.0f1",
                Platform = "TestPlayer",
                IsEditor = false,
                EndedCleanly = true,
                Truncated = false,
                PartIndex = 0,
                Metrics = new[] { new MetricSample { Key = MetricKey, Count = 3L, Sum = 1.5 } },
                Entries = new[] { TempStore.Entry("p4-seed-" + sessions[index].SessionId) },
            };

            store.SavePartFiles(batch, Encoding.UTF8.GetBytes("{\"seed\":\"" + batch.SessionId + "\"}"), rawBodyIsGzip: false);
            store.RebuildSession(batch.SessionId);
            rows.Add((batch.SessionId, batch.Project, SummaryDateUtc(index)));
        }

        WriteSummaryCsv(dataRoot, rows);
    }

    /// <summary>월 요약 CSV 를 직접 쓴다. 열 순서는 SessionSummary.SUMMARY_HEADER 와 같아야 한다.</summary>
    private static void WriteSummaryCsv(string dataRoot, IEnumerable<(string SessionId, string Project, string DateUtc)> rows)
    {
        StringBuilder text = new();
        text.Append(SummaryHeader).Append("\r\n");
        foreach ((string sessionId, string project, string dateUtc) in rows)
        {
            text.Append(sessionId).Append(',').Append(dateUtc).Append(",300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(project).Append("\r\n");
        }

        File.WriteAllText(Path.Combine(dataRoot, "summary", Month + ".csv"), text.ToString(), TempStore.PlainUtf8);
    }

    /// <summary>세션마다 겹치지 않는 요약 행의 시작 시각.</summary>
    private static string SummaryDateUtc(int index) => "2024-06-" + (7 + index).ToString("00", CultureInfo.InvariantCulture) + " 10:00:00";

    /// <summary>POST /api/logs 본문 JSON. sessionId 만 바꾸면 되고, entries 는 한 항목이다.</summary>
    private static string UploadBodyJson(string sessionId) =>
        "{\"sessionId\":\"" + sessionId + "\",\"startedAtUtc\":\"2024-06-07T10:00:00.000Z\",\"endedAtUtc\":\"2024-06-07T10:00:05.000Z\","
        + "\"appVersion\":\"1.0.0\",\"unityVersion\":\"2022.3.0f1\",\"platform\":\"TestPlayer\","
        + "\"isEditor\":false,\"endedCleanly\":true,\"truncated\":false,\"partIndex\":0,\"metrics\":[],\"entries\":["
        + "{\"timestampUtc\":\"2024-06-07T10:00:01.000Z\",\"level\":\"Info\",\"category\":\"Test\",\"scene\":\"Main\","
        + "\"message\":\"p4-upload-probe\",\"dataJson\":\"\",\"stackTrace\":\"\"}]}";

    /// <summary>JSON 본문에서 불리언 속성 값. 속성이 없거나 true 가 아니면 false.</summary>
    private static bool JsonBool(string json, string property)
    {
        using JsonDocument root = JsonDocument.Parse(json);
        return root.RootElement.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>JSON 본문에서 정수 속성 값. 없거나 숫자가 아니면 -1 (단언에서 설정값과 달라 실패로 드러난다).</summary>
    private static int JsonInt(string json, string property)
    {
        using JsonDocument root = JsonDocument.Parse(json);
        return root.RootElement.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : -1;
    }

    /// <summary>JSON 본문에서 문자열 속성 값. 없거나 null 이면 빈 문자열.</summary>
    private static string JsonString(string json, string property)
    {
        using JsonDocument root = JsonDocument.Parse(json);
        if (!root.RootElement.TryGetProperty(property, out JsonElement value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    /// <summary>GET /api/projects 응답의 projects[].name 목록.</summary>
    private static string[] ProjectNames(string json)
    {
        using JsonDocument root = JsonDocument.Parse(json);
        if (!root.RootElement.TryGetProperty("projects", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        List<string> names = new();
        foreach (JsonElement item in items.EnumerateArray())
        {
            names.Add(item.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? string.Empty : string.Empty);
        }

        return names.ToArray();
    }

    /// <summary>
    /// MaxInboxBytes 를 줄여 띄우는 LogServer 자식 프로세스.
    /// ServerProcess.ServerSettings 에는 수신함 용량 항목이 없고 ServerProcess.ConfigJson 이 그 키를
    /// appsettings.json 에 쓰지 않는다(ServerProcess.cs 는 이 작업의 수정 대상이 아니라 바꿀 수 없다).
    /// 그래서 같은 키·같은 설정 형식에 MaxInboxBytes 항목 하나를 더 써서 기동하는 최소 헬퍼를 여기 둔다.
    /// 기동 순서와 포트 확보, 정리는 ServerProcess.StartAsync 와 같다(① 임시 루트 ② appsettings.json
    /// ③ contentRoot 를 루트로 dotnet LogServer.dll ④ stdout 의 "Now listening on" ⑤ /health 200 대기).
    /// ServerSettings 가 MaxInboxBytes 를 받게 되면 이 헬퍼는 지우고 ServerProcess 를 쓴다.
    /// </summary>
    private sealed class InboxLimitedServer : IAsyncDisposable
    {
        /// <summary>포트 할당과 /health 대기의 상한(초).</summary>
        private const int StartLimitSeconds = 20;

        /// <summary>Kestrel 의 기동 로그. 콘솔 색 코드(\x1b)는 URL 에 섞이지 않도록 제외한다.</summary>
        private static readonly Regex _listeningUrl = new(@"Now listening on: (http://[^\s\x1b]+)", RegexOptions.Compiled);

        private readonly Process _process;
        private readonly string _rootPath;
        private readonly StringBuilder _standardOutput = new();
        private readonly StringBuilder _standardError = new();
        private readonly object _logGate = new();
        private string? _baseUrl;

        private InboxLimitedServer(string rootPath, Process process)
        {
            _rootPath = rootPath;
            _process = process;
            Http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        }

        /// <summary>테스트가 요청을 보내는 HttpClient.</summary>
        public HttpClient Http { get; }

        /// <summary>stdout 에서 확보한 서버 주소(끝 슬래시 제거).</summary>
        public string BaseUrl => _baseUrl ?? throw new InvalidOperationException("서버 기동이 완료되지 않았습니다.");

        /// <summary>maxInboxBytes 를 설정에 심은 자식 서버를 기동한다.</summary>
        public static async Task<InboxLimitedServer> StartAsync(long maxInboxBytes)
        {
            string root = Path.Combine(Path.GetTempPath(), "logkit-p4cap-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string dataPath = Path.Combine(root, "data");
            string serverDll = typeof(ExportEndpoints).Assembly.Location;
            File.WriteAllText(Path.Combine(root, "appsettings.json"), ConfigJson(maxInboxBytes, dataPath), TempStore.PlainUtf8);

            ProcessStartInfo start = new(DotnetHost())
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(serverDll);
            start.ArgumentList.Add("--urls");
            start.ArgumentList.Add("http://127.0.0.1:0");
            start.ArgumentList.Add("--contentRoot");
            start.ArgumentList.Add(root);

            // 부모의 환경은 그대로 두고, 시작 정보의 복사본만 URL·환경 덮어쓰기를 걷어낸다.
            foreach (string name in new[] { "ASPNETCORE_URLS", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION" })
            {
                start.Environment.Remove(name);
            }

            start.Environment["DOTNET_NOLOGO"] = "1";

            Process process = new();
            process.StartInfo = start;
            InboxLimitedServer server = new(root, process);
            process.OutputDataReceived += (_, e) => server.CaptureLine(server._standardOutput, e.Data);
            process.ErrorDataReceived += (_, e) => server.CaptureLine(server._standardError, e.Data);

            if (!process.Start())
            {
                throw new InvalidOperationException("LogServer 자식 프로세스를 시작하지 못했습니다.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await server.WaitUntilReadyAsync();
            }
            catch
            {
                await server.DisposeAsync();
                throw;
            }

            return server;
        }

        /// <summary>ServerProcess.ConfigJson 과 같은 설정에 MaxInboxBytes 만 더한 본문.</summary>
        private static string ConfigJson(long maxInboxBytes, string dataPath)
        {
            var config = new
            {
                ApiKey = ServerProcess.AdminKey,
                ReadApiKey = ServerProcess.ReadKey,
                UploadApiKey = ServerProcess.UploadKey,
                Projects = ServerSettings.ProjectUploadKeys(),
                ProjectReadKeys = ServerSettings.ProjectReadKeyMap(),
                DataPath = dataPath,
                MaxBodyBytes = 1048576L,
                MaxInboxBytes = maxInboxBytes,
                KeepRawJsonl = true,
                RawRetentionDays = 90,
                TrashRetentionDays = 7,
                InboxProcessIntervalSeconds = 0.2,
                Logging = new Dictionary<string, Dictionary<string, string>>
                {
                    ["LogLevel"] = new Dictionary<string, string>
                    {
                        ["Default"] = "Warning",
                        ["Microsoft.AspNetCore"] = "Warning",
                        ["Microsoft.Hosting.Lifetime"] = "Information",
                    },
                },
            };

            return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        }

        /// <summary>DOTNET_HOST_PATH 가 있으면 그 절대 경로, 없으면 PATH 의 dotnet 을 쓴다.</summary>
        private static string DotnetHost()
        {
            string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            return !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
        }

        /// <summary>포트 할당 로그를 읽고 /health 가 200 이 될 때까지 기다린다.</summary>
        private async Task WaitUntilReadyAsync()
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(StartLimitSeconds);
            while (true)
            {
                if (_baseUrl is null)
                {
                    Match match = _listeningUrl.Match(CapturedText(_standardOutput));
                    if (match.Success)
                    {
                        _baseUrl = match.Groups[1].Value.TrimEnd('/');
                    }
                    else if (_process.HasExited)
                    {
                        throw StartFailure("기동 중에 자식 프로세스가 종료했습니다");
                    }
                }
                else if (await TryHealthAsync() == 200)
                {
                    return;
                }
                else if (_process.HasExited)
                {
                    throw StartFailure("/health 에 응답하지 않고 자식 프로세스가 종료했습니다");
                }

                if (DateTime.UtcNow >= deadline)
                {
                    throw StartFailure($"기동 대기 {StartLimitSeconds}초를 넘겼습니다");
                }

                await Task.Delay(50);
            }
        }

        /// <summary>/health 를 한 번 조회해 상태코드. 연결 실패는 0 으로 보고 다시 시도하게 한다.</summary>
        private async Task<int> TryHealthAsync()
        {
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Get, BaseUrl + "/health");
                using HttpResponseMessage response = await Http.SendAsync(request);
                return (int)response.StatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return 0;
            }
        }

        /// <summary>자식 기동 실패를 종료 코드와 stdout·stderr 에 담아 예외로 만든다.</summary>
        private Exception StartFailure(string reason)
        {
            string exit = _process.HasExited ? _process.ExitCode.ToString(CultureInfo.InvariantCulture) : "(실행 중)";
            return new InvalidOperationException(
                $"LogServer 자식 서버 기동 실패: {reason}{Environment.NewLine}" +
                $"root={_rootPath} baseUrl={_baseUrl ?? "(미확보)"} exitCode={exit}{Environment.NewLine}" +
                $"--- stdout ---{Environment.NewLine}{CapturedText(_standardOutput)}" +
                $"--- stderr ---{Environment.NewLine}{CapturedText(_standardError)}");
        }

        /// <summary>redirect 된 스트림의 한 줄을 순서대로 보관한다. null 은 스트림 끝이므로 무시한다.</summary>
        private void CaptureLine(StringBuilder target, string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_logGate)
            {
                target.AppendLine(line);
            }
        }

        private string CapturedText(StringBuilder target)
        {
            lock (_logGate)
            {
                return target.ToString();
            }
        }

        /// <summary>자식 프로세스를 프로세스 트리째 끝내고 HttpClient 를 해제한 뒤 임시 루트를 지운다.</summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
            {
                // 이미 종료된 뒤라면 정리만 하면 된다.
            }
            finally
            {
                Http.Dispose();
                _process.Dispose();
                for (int attempt = 1; attempt <= 10; attempt++)
                {
                    try
                    {
                        if (Directory.Exists(_rootPath))
                        {
                            Directory.Delete(_rootPath, recursive: true);
                        }

                        break;
                    }
                    catch (Exception ex) when (attempt < 10 && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        await Task.Delay(100 * attempt);
                    }
                }
            }
        }
    }
}
