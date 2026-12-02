using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// 내보내기·인증·업로드 HTTP 규약을 실제 서버로 검증하는 테스트.
/// LogServer.dll 을 자식 프로세스로 띄워(ServerProcess) 실제 포트와 키, 디스크 파일로 응답을 비교한다.
/// data 루트는 세션 파일과 월 요약 CSV 를 미리 배치해 만들고, 상대 DataPath("data") 와 절대 DataPath 두 형태로
/// 같은 데이터를 서빙하는지 나란히 확인한다. 테스트 전용 값은 운영에서 쓰지 않는 문자열만 쓴다.
/// </summary>
public sealed class ExportHttpTests
{
    /// <summary>2024-05(proj_old) 와 2024-06(proj_alpha) 두 월 요약에 같은 ID로 등장하는 세션. 메타는 proj_alpha.</summary>
    private const string CrossMonthSession = "dup-cross-month";

    /// <summary>proj_alpha 의 평범한 세션.</summary>
    private const string AlphaSession = "alpha-2024-06";

    /// <summary>proj_beta 의 세션. proj_alpha 열람 키로는 보이지 않는다.</summary>
    private const string BetaSession = "beta-2024-06";

    /// <summary>요약 행은 proj_alpha, 메타는 proj_beta 인 세션. 두 값이 같아야 조회를 허락한다.</summary>
    private const string MismatchSession = "mismatch-2024-06";

    /// <summary>세션 파일은 있으나 어떤 월 요약에도 없는 세션. 프로젝트 필터에서는 빠지고 필터 없이 나온다.</summary>
    private const string OrphanSession = "orphan-2024-06";

    /// <summary>POST /api/logs 로 실제로 업로드하는 세션.</summary>
    private const string UploadedSession = "upload-probe";

    /// <summary>형식은 맞지만 파일이 없는 세션(404 확인용).</summary>
    private const string MissingSession = "missing-2024-06";

    /// <summary>요약 CSV 헤더. SessionSummary 가 쓰는 열 순서와 같아야 한다.</summary>
    private const string SummaryHeader = "session_id,date_utc,duration_sec,ended_cleanly,total,warnings,errors,exceptions,is_editor,platform,app_version,project";

    /// <summary>세션 통합 CSV 헤더. CsvSessionStore 가 쓰는 열 순서와 같아야 한다.</summary>
    private const string CsvHeader = "timestamp_utc,level,category,scene,message,data_json,stack_trace";

    /// <summary>테스트 전용 지표 키.</summary>
    private const string MetricKey = "test_metric_hits";

    /// <summary>빈 관리 키 서버에서 쓰는 열람 키.</summary>
    private const string EmptyAdminReadKey = "test-read";

    /// <summary>빈 관리 키 서버에서 쓰는 업로드 키.</summary>
    private const string EmptyAdminUploadKey = "test-up";

    /// <summary>413 을 확인하기 위한 본문 상한(바이트).</summary>
    private const int UploadBodyLimit = 4096;

    /// <summary>클라이언트가 보낸 프로젝트 라벨. 서버는 업로드 키의 프로젝트로 덮어쓴다.</summary>
    private const string SpoofedProject = "spoofed";

    /// <summary>백그라운드 수신함 처리를 기다리는 상한.</summary>
    private static readonly TimeSpan BackgroundLimit = TimeSpan.FromSeconds(20);

    /// <summary>HTTP 응답 요약. 본문과 Content-Type·Content-Disposition 을 함께 담아 단언을 간단히 한다.</summary>
    private readonly record struct Reply(int Status, string Body, string ContentType, string Disposition)
    {
        /// <summary>내보내기 목록 JSON 의 sessions[].sessionId 값 목록. 속성이 없으면 빈 목록.</summary>
        public string[] SessionIds() => PropertyStrings("sessions", "sessionId");

        /// <summary>JSON 본문에서 문자열 속성 하나를 읽는다. 없으면 빈 문자열.</summary>
        public string Text(string property)
        {
            using JsonDocument root = JsonDocument.Parse(Body);
            return root.RootElement.TryGetProperty(property, out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty;
        }

        /// <summary>배열 속성에서 각 항목의 문자열 속성 값을 순서대로 모은다.</summary>
        private string[] PropertyStrings(string arrayProperty, string itemProperty)
        {
            using JsonDocument root = JsonDocument.Parse(Body);
            if (!root.RootElement.TryGetProperty(arrayProperty, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            List<string> values = new();
            foreach (JsonElement item in items.EnumerateArray())
            {
                values.Add(item.TryGetProperty(itemProperty, out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty);
            }

            return values.ToArray();
        }
    }

    // ------------------------------------------------------------------ 데이터 배치

    /// <summary>
    /// 자식 서버가 읽을 data 루트에 세션 파일(통합 CSV·메타·지표·원문)과 월 요약 CSV 를 배치한다.
    /// CrossMonthSession 은 두 월 요약에 같은 ID로, MismatchSession 은 요약과 메타의 프로젝트가 다르게 들어간다.
    /// </summary>
    private static void SeedData(string dataRoot)
    {
        ServerOptions options = new() { DataPath = dataRoot };
        CsvSessionStore store = new(options);
        store.EnsureDirectories();

        SaveSession(store, CrossMonthSession, ServerProcess.ProjectAlpha, "2024-06-01T10:00:00.000Z");
        SaveSession(store, AlphaSession, ServerProcess.ProjectAlpha, "2024-06-02T10:00:00.000Z");
        SaveSession(store, BetaSession, ServerProcess.ProjectBeta, "2024-06-03T10:00:00.000Z");
        SaveSession(store, MismatchSession, ServerProcess.ProjectBeta, "2024-06-04T10:00:00.000Z");
        SaveSession(store, OrphanSession, ServerProcess.ProjectAlpha, "2024-06-05T10:00:00.000Z");

        WriteSummary(dataRoot, "2024-05", (CrossMonthSession, "2024-05-01 10:00:00", ServerProcess.ProjectOld));
        WriteSummary(dataRoot, "2024-06",
            (CrossMonthSession, "2024-06-01 10:00:00", ServerProcess.ProjectAlpha),
            (AlphaSession, "2024-06-02 10:00:00", ServerProcess.ProjectAlpha),
            (MismatchSession, "2024-06-04 10:00:00", ServerProcess.ProjectAlpha),
            (BetaSession, "2024-06-03 10:00:00", ServerProcess.ProjectBeta));
    }

    /// <summary>세션 파일 한 벌을 저장한다. 원문 gzip 도 남기어 /api/sessions/{sessionId}/raw 가 응답할 수 있게 한다.</summary>
    private static void SaveSession(CsvSessionStore store, string sessionId, string project, string startedAtUtc)
    {
        UploadBatch batch = new()
        {
            Project = project,
            SessionId = sessionId,
            StartedAtUtc = startedAtUtc,
            EndedAtUtc = startedAtUtc,
            AppVersion = "1.0.0",
            UnityVersion = "2022.3.0f1",
            Platform = "TestPlayer",
            IsEditor = false,
            EndedCleanly = true,
            Truncated = false,
            PartIndex = 0,
            Metrics = new[] { new MetricSample { Key = MetricKey, Count = 3, Sum = 1.5 } },
            Entries = new[] { TempStore.Entry(Marker(sessionId)) },
        };

        store.SavePartFiles(batch, Encoding.UTF8.GetBytes("{\"message\":\"" + Marker(sessionId) + "\"}"), rawBodyIsGzip: false);
        store.RebuildSession(sessionId);
    }

    /// <summary>월 요약 CSV 를 직접 쓴다. 같은 sessionId 를 다른 월·다른 프로젝트로 넣은 상태도 만들 수 있다.</summary>
    private static void WriteSummary(string dataRoot, string month, params (string SessionId, string DateUtc, string Project)[] rows)
    {
        StringBuilder text = new();
        text.Append(SummaryHeader).Append("\r\n");
        foreach ((string sessionId, string dateUtc, string project) in rows)
        {
            text.Append(sessionId).Append(',').Append(dateUtc).Append(",300.0,true,1,0,0,0,false,TestPlayer,1.0.0,").Append(project).Append("\r\n");
        }

        File.WriteAllText(Path.Combine(dataRoot, "summary", month + ".csv"), text.ToString(), TempStore.PlainUtf8);
    }

    /// <summary>서버를 기동하고 data 루트에 테스트 데이터를 배치한다. relativeDataPath 면 DataPath 를 "data" 로 준다.</summary>
    private static async Task<ServerProcess> StartServerAsync(bool relativeDataPath)
    {
        ServerProcess server = await ServerProcess.StartAsync(new ServerSettings
        {
            DataPath = relativeDataPath ? ServerProcess.RelativeDataPath : (string?)null,
        });
        SeedData(server.DataPath);
        return server;
    }

    // ------------------------------------------------------------------ 테스트

    /// <summary>
    /// GET /api/export/index 의 프로젝트 필터. DataPath 가 상대든 절대든 목록은 같다.
    /// 두 월 요약에 같은 sessionId 가 있어도 proj_alpha 결과에는 한 번만 들고, proj_old 은 0건이다.
    /// 프로젝트 열람 키만으로도 ?project=proj_alpha 와 같고, ?project=proj_beta 를 넘겨도 proj_beta 는 노출되지 않는다.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportIndex_ProjectFilter_SameForRelativeAndAbsoluteDataPath(bool relativeDataPath)
    {
        await using ServerProcess server = await StartServerAsync(relativeDataPath);

        Reply all = await GetAsync(server, "/api/export/index", ServerProcess.AdminKey);
        Assert.Equal(200, all.Status);
        Assert.Contains(CrossMonthSession, all.SessionIds());
        Assert.Contains(BetaSession, all.SessionIds());
        Assert.Contains(OrphanSession, all.SessionIds());

        Reply alpha = await GetAsync(server, "/api/export/index?project=" + ServerProcess.ProjectAlpha, ServerProcess.AdminKey);
        Assert.Equal(200, alpha.Status);
        // 중복 sessionId: 두 월 요약에 행이 있어도 결과에는 한 번만 들어간다.
        Assert.Single(alpha.SessionIds(), sessionId => sessionId == CrossMonthSession);
        Assert.Contains(alpha.SessionIds(), sessionId => sessionId == AlphaSession);
        Assert.DoesNotContain(alpha.SessionIds(), sessionId => sessionId == BetaSession);
        // 요약이 없거나(Orphan) 요약과 메타의 프로젝트가 다른(Mismatch) 세션은 프로젝트 필터에서 빠진다.
        Assert.DoesNotContain(alpha.SessionIds(), sessionId => sessionId == OrphanSession);
        Assert.DoesNotContain(alpha.SessionIds(), sessionId => sessionId == MismatchSession);

        Reply old = await GetAsync(server, "/api/export/index?project=" + ServerProcess.ProjectOld, ServerProcess.AdminKey);
        Assert.Equal(200, old.Status);
        // 예전 라벨 행이 남아 있어도 최신 행이 proj_alpha 를 가리키므로 0건이다.
        Assert.Empty(old.SessionIds());

        Reply scoped = await GetAsync(server, "/api/export/index", ServerProcess.AlphaReadKey);
        Assert.Equal(200, scoped.Status);
        Assert.Equal(
            alpha.SessionIds().OrderBy(sessionId => sessionId, StringComparer.Ordinal).ToArray(),
            scoped.SessionIds().OrderBy(sessionId => sessionId, StringComparer.Ordinal).ToArray());

        Reply pinned = await GetAsync(server, "/api/export/index?project=" + ServerProcess.ProjectBeta, ServerProcess.AlphaReadKey);
        Assert.Equal(200, pinned.Status);
        // 열람 키의 프로젝트가 쿼리보다 먼저 적용된다.
        Assert.DoesNotContain(pinned.SessionIds(), sessionId => sessionId == BetaSession);
        Assert.Contains(pinned.SessionIds(), sessionId => sessionId == CrossMonthSession);
    }

    /// <summary>
    /// GET /api/export/sessions/{sessionId}/csv·meta·metrics. DataPath 두 형태 모두에서 200 과 본문·Content-Type·
    /// Content-Disposition 파일명을 확인한다. 중복 sessionId 세션도 500 없이 한 벌로 내려준다.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportFiles_ServeCsvMetaMetrics_ForRelativeAndAbsoluteDataPath(bool relativeDataPath)
    {
        await using ServerProcess server = await StartServerAsync(relativeDataPath);

        foreach (string sessionId in new[] { AlphaSession, CrossMonthSession })
        {
            Reply csv = await GetAsync(server, ExportPath(sessionId, "csv"), ServerProcess.AdminKey);
            Assert.Equal(200, csv.Status);
            Assert.Contains("text/csv", csv.ContentType);
            Assert.Contains("charset=utf-8", csv.ContentType);
            Assert.Contains("attachment", csv.Disposition);
            Assert.Contains(sessionId + ".csv", csv.Disposition);
            Assert.Contains(CsvHeader, csv.Body);
            Assert.Contains(Marker(sessionId), csv.Body);

            Reply meta = await GetAsync(server, ExportPath(sessionId, "meta"), ServerProcess.AdminKey);
            Assert.Equal(200, meta.Status);
            Assert.Contains("application/json", meta.ContentType);
            Assert.Contains(sessionId + ".meta.json", meta.Disposition);
            Assert.Equal(sessionId, meta.Text("sessionId"));
            Assert.Equal(ServerProcess.ProjectAlpha, meta.Text("project"));

            Reply metrics = await GetAsync(server, ExportPath(sessionId, "metrics"), ServerProcess.AdminKey);
            Assert.Equal(200, metrics.Status);
            Assert.Contains("text/csv", metrics.ContentType);
            Assert.Contains(sessionId + ".metrics.csv", metrics.Disposition);
            Assert.Contains(MetricKey, metrics.Body);
        }

        // 최신 요약 행이 proj_alpha 이므로 proj_alpha 열람 키로도 중복 세션의 내보내기가 통과한다.
        Assert.Equal(200, (await GetAsync(server, ExportPath(CrossMonthSession, "csv"), ServerProcess.AlphaReadKey)).Status);
    }

    /// <summary>
    /// 내보내기 경로의 인증 행렬: 없는 키 401, 업로드 키로 조회 403, 다른 프로젝트 열람 키 404,
    /// 파일이 없는 세션 404, 요약과 메타가 다른 세션은 그 프로젝트 열람 키로는 404(관리 키는 200), 잘못된 sessionId 400.
    /// </summary>
    [Fact]
    public async Task ExportEndpoints_AuthMatrix_SeparatesUnknownRoleAndProject()
    {
        await using ServerProcess server = await StartServerAsync(relativeDataPath: false);

        Assert.Equal(401, (await GetAsync(server, "/api/export/index", null)).Status);
        Assert.Equal(401, (await GetAsync(server, ExportPath(AlphaSession, "csv"), ServerProcess.UnknownKey)).Status);
        Assert.Equal(403, (await GetAsync(server, "/api/export/index", ServerProcess.UploadKey)).Status);
        Assert.Equal(403, (await GetAsync(server, ExportPath(AlphaSession, "csv"), ServerProcess.AlphaUploadKey)).Status);
        Assert.Equal(404, (await GetAsync(server, ExportPath(AlphaSession, "csv"), ServerProcess.BetaReadKey)).Status);
        Assert.Equal(404, (await GetAsync(server, ExportPath(MissingSession, "meta"), ServerProcess.AdminKey)).Status);
        Assert.Equal(404, (await GetAsync(server, ExportPath(MismatchSession, "csv"), ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(200, (await GetAsync(server, ExportPath(MismatchSession, "csv"), ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetAsync(server, "/api/export/sessions/.hidden/csv", ServerProcess.AdminKey)).Status);
        Assert.Equal(400, (await GetAsync(server, ExportPath("bad id", "metrics"), ServerProcess.AdminKey)).Status);
    }

    /// <summary>
    /// 프로젝트 열람 키로 보는 일반 조회 경로. 자기 프로젝트의 세션 CSV·원문은 내려주고(200), 다른 프로젝트는 404 로 막는다.
    /// 모든 프로젝트가 섞인 월 요약 CSV 는 열람 키라도 403, 역할이 모자란 업로드 키로 조회 역시 403 이다.
    /// </summary>
    [Fact]
    public async Task ProjectReadKey_LimitsOtherProjectSessions_AndSummaryCsvIsForbidden()
    {
        await using ServerProcess server = await StartServerAsync(relativeDataPath: true);

        Assert.Equal(200, (await GetAsync(server, SessionPath(AlphaSession, "csv"), ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(404, (await GetAsync(server, SessionPath(BetaSession, "csv"), ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(404, (await GetAsync(server, SessionPath(BetaSession, "raw"), ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(200, (await GetAsync(server, SessionPath(AlphaSession, "raw"), ServerProcess.AdminKey)).Status);
        Assert.Equal(403, (await GetAsync(server, SessionPath(AlphaSession, "csv"), ServerProcess.UploadKey)).Status);

        Reply summary = await GetAsync(server, "/api/summary/2024-06.csv", ServerProcess.AdminKey);
        Assert.Equal(200, summary.Status);
        Assert.Contains("text/csv", summary.ContentType);
        Assert.Contains("attachment", summary.Disposition);
        Assert.Contains("2024-06.csv", summary.Disposition);
        Assert.Contains(CrossMonthSession, summary.Body);

        Assert.Equal(403, (await GetAsync(server, "/api/summary/2024-06.csv", ServerProcess.AlphaReadKey)).Status);
        Assert.Equal(403, (await GetAsync(server, "/api/summary/2024-06.csv", ServerProcess.BetaReadKey)).Status);
    }

    /// <summary>
    /// POST /api/logs 는 본문이 아니라 업로드 키의 프로젝트를 라벨로 쓴다. proj_alpha 업로드 키로
    /// "project":"spoofed" 가 적힌 본문을 gzip 전송하면 202 를 받고, 백그라운드 처리 뒤 메타의 프로젝트는 proj_alpha 다.
    /// 빈 본문은 400, MaxBodyBytes 초과는 413.
    /// </summary>
    [Fact]
    public async Task Upload_LabelsSessionWithUploadKeyAndRejectsEmptyOrOversizedBody()
    {
        await using ServerProcess server = await StartUploadServerAsync();
        byte[] gzip = Gzip(Encoding.UTF8.GetBytes(UploadBody(UploadedSession, SpoofedProject)));

        Reply accepted = await RequestAsync(server, HttpMethod.Post, "/api/logs", ServerProcess.AlphaUploadKey, gzip, "gzip");
        Assert.Equal(202, accepted.Status);
        Assert.Contains("queued", accepted.Body);

        Reply index = await WaitForIndexAsync(
            server, "/api/export/index?project=" + ServerProcess.ProjectAlpha, ServerProcess.AdminKey, UploadedSession);
        Assert.Contains(UploadedSession, index.SessionIds());

        Reply meta = await GetAsync(server, ExportPath(UploadedSession, "meta"), ServerProcess.AdminKey);
        Assert.Equal(200, meta.Status);
        Assert.Equal(ServerProcess.ProjectAlpha, meta.Text("project"));
        Assert.DoesNotContain(SpoofedProject, meta.Body);

        Assert.Equal(400, (await RequestAsync(server, HttpMethod.Post, "/api/logs", ServerProcess.UploadKey, Array.Empty<byte>(), null)).Status);

        byte[] oversized = RandomNumberGenerator.GetBytes(UploadBodyLimit + 4096);
        Assert.Equal(413, (await RequestAsync(server, HttpMethod.Post, "/api/logs", ServerProcess.UploadKey, oversized, "gzip")).Status);
    }

    /// <summary>
    /// 관리 키(ApiKey)를 비워 띄운 서버. /health 는 200 으로 살아 있고, /api 경로는 열람·업로드 키까지 전부 401 이다.
    /// </summary>
    [Fact]
    public async Task EmptyAdminKey_ServesHealthButRejectsEveryApiKey()
    {
        await using ServerProcess server = await ServerProcess.StartAsync(new ServerSettings
        {
            ApiKey = string.Empty,
            ReadApiKey = EmptyAdminReadKey,
            UploadApiKey = EmptyAdminUploadKey,
        });

        Reply health = await GetAsync(server, "/health", null);
        Assert.Equal(200, health.Status);
        Assert.Contains("ok", health.Body);

        foreach (string key in new[] { EmptyAdminReadKey, EmptyAdminUploadKey, ServerProcess.UnknownKey })
        {
            Assert.Equal(401, (await GetAsync(server, "/api/months", key)).Status);
            byte[] body = Gzip(Encoding.UTF8.GetBytes(UploadBody(UploadedSession, ServerProcess.ProjectBeta)));
            Assert.Equal(401, (await RequestAsync(server, HttpMethod.Post, "/api/logs", key, body, "gzip")).Status);
        }
    }

    // ------------------------------------------------------------------ 도우미

    /// <summary>본문 상한을 작게 잡은 서버를 기동하고 테스트 데이터를 배치한다(413 확인용).</summary>
    private static async Task<ServerProcess> StartUploadServerAsync()
    {
        ServerProcess server = await ServerProcess.StartAsync(new ServerSettings { MaxBodyBytes = UploadBodyLimit });
        SeedData(server.DataPath);
        return server;
    }

    /// <summary>내보내기 파일 경로. sessionId 는 URL 인코딩해 공백 같은 값도 경로 조각 하나로 보낸다.</summary>
    private static string ExportPath(string sessionId, string kind) =>
        "/api/export/sessions/" + Uri.EscapeDataString(sessionId) + "/" + kind;

    /// <summary>일반 세션 파일 경로.</summary>
    private static string SessionPath(string sessionId, string kind) =>
        "/api/sessions/" + Uri.EscapeDataString(sessionId) + "/" + kind;

    /// <summary>세션마다 다른 로그 본문 문구. 내려받은 CSV 에 그 세션의 내용이 들어 있었는지 볼 때 쓴다.</summary>
    private static string Marker(string sessionId) => "probe-" + sessionId;

    /// <summary>GET 요청. apiKey 가 null 이면 X-Api-Key 헤더 없이 보낸다.</summary>
    private static Task<Reply> GetAsync(ServerProcess server, string path, string? apiKey) =>
        RequestAsync(server, HttpMethod.Get, path, apiKey, body: null, contentEncoding: null);

    /// <summary>
    /// 요청을 보내고 상태코드와 본문, Content-Type·Content-Disposition 을 담아 돌려준다.
    /// Accept-Encoding: identity 로 압축을 꺼 본문 문자열 비교를 단순하게 한다.
    /// path 와 apiKey, 본문 바이트와 Content-Encoding 값을 입력으로 사용한다.
    /// </summary>
    private static async Task<Reply> RequestAsync(
        ServerProcess server,
        HttpMethod method,
        string path,
        string? apiKey,
        byte[]? body,
        string? contentEncoding)
    {
        using HttpRequestMessage request = new(method, server.BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (apiKey is not null)
        {
            request.Headers.Add("X-Api-Key", apiKey);
        }

        if (body is not null)
        {
            ByteArrayContent content = new(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (contentEncoding is not null)
            {
                content.Headers.TryAddWithoutValidation("Content-Encoding", contentEncoding);
            }

            request.Content = content;
        }

        using HttpResponseMessage response = await server.Http.SendAsync(request);
        byte[] received = await response.Content.ReadAsByteArrayAsync();
        return new Reply(
            (int)response.StatusCode,
            Encoding.UTF8.GetString(received),
            response.Content.Headers.ContentType?.ToString() ?? string.Empty,
            Disposition(response));
    }

    /// <summary>Content-Disposition 헤더 원문. 파일명이 filename 이나 filename* 중 어디에 있어도 비교할 수 있게 이어 붙인다.</summary>
    private static string Disposition(HttpResponseMessage response) =>
        response.Content.Headers.TryGetValues("Content-Disposition", out IEnumerable<string>? values)
            ? string.Join(" ", values)
            : string.Empty;

    /// <summary>
    /// 업로드 배치 본문 JSON. project 는 서버가 무시해야 하는 값이고, entries 는 대괄호로 감싼 배열이다.
    /// sessionId 와 본문에 적을 프로젝트 라벨을 입력으로 사용한다.
    /// </summary>
    private static string UploadBody(string sessionId, string project) =>
        "{\"sessionId\":\"" + sessionId + "\",\"project\":\"" + project + "\","
        + "\"startedAtUtc\":\"2024-06-07T10:00:00.000Z\",\"endedAtUtc\":\"2024-06-07T10:00:05.000Z\","
        + "\"appVersion\":\"1.0.0\",\"unityVersion\":\"2022.3.0f1\",\"platform\":\"TestPlayer\","
        + "\"isEditor\":false,\"endedCleanly\":true,\"truncated\":false,\"partIndex\":0,\"metrics\":[],"
        + "\"entries\":[" + EntryJson(Marker(sessionId)) + "]}";

    /// <summary>로그 항목 하나짜리 JSON 객체. 메시지는 이스케이프가 필요 없는 문자만 쓴다.</summary>
    private static string EntryJson(string message) =>
        "{\"timestampUtc\":\"2024-06-07T10:00:01.000Z\",\"level\":\"Info\",\"category\":\"Test\","
        + "\"scene\":\"Main\",\"message\":\"" + message + "\",\"dataJson\":\"\",\"stackTrace\":\"\"}";

    /// <summary>바이트를 gzip 으로 압축한다. POST /api/logs 의 Content-Encoding: gzip 본문을 만든다.</summary>
    private static byte[] Gzip(byte[] raw)
    {
        using MemoryStream buffer = new();
        using (GZipStream gzip = new(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// 백그라운드 수신함 처리가 세션을 프로젝트 목록에 실릴 때까지 기다린다.
    /// server 와 path·apiKey, 기다릴 sessionId 를 입력으로 받아 목록에 나타날까지 다시 조회하며 마지막 응답을 돌려준다.
    /// </summary>
    private static async Task<Reply> WaitForIndexAsync(ServerProcess server, string path, string apiKey, string sessionId)
    {
        DateTime deadline = DateTime.UtcNow.Add(BackgroundLimit);
        Reply reply = await GetAsync(server, path, apiKey);
        while (!reply.SessionIds().Contains(sessionId, StringComparer.Ordinal) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            reply = await GetAsync(server, path, apiKey);
        }

        return reply;
    }
}
