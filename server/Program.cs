using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace LogServer;

/// <summary>
/// 공통 로그 수신 서버(ingest) 진입점. 업로드 수신·저장·세션 열람(GM툴)·휴지통·내보내기 API만 담당한다.
/// 게임별 분석(버전 통계·가설 통계·리플레이·맵)은 analytics 폴더의 분석 서버가 이 서버의 내보내기 API를 주기적으로 복사해 처리한다.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex _monthPattern = new(@"\A[0-9]{4}-[0-9]{2}\z", RegexOptions.Compiled);
    private const string UploadPolicy = "upload";

    /// <summary>
    /// 수신 서버를 기동한다. 설정과 서비스를 등록하고 업로드·조회·삭제·내보내기 엔드포인트를 연결한 뒤 요청을 처리한다.
    /// data 디렉터리를 준비하고 요청 처리기와 주기 정리 서비스를 시작한다.
    /// </summary>
    public static void Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        ServerOptions options = builder.Configuration.Get<ServerOptions>() ?? new ServerOptions();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(options.ToApiKeys());
        builder.Services.AddSingleton<StorageOptions>(options);
        builder.Services.AddSingleton<CsvSessionStore>();
        builder.Services.AddSingleton<SessionSummary>();
        builder.Services.AddSingleton<SessionTrash>();
        builder.Services.AddSingleton<UploadInbox>();
        builder.Services.AddHostedService<InboxProcessor>();
        builder.Services.AddHostedService<RetentionCleanupService>();
        builder.Services.AddSingleton<SessionEntryCache>();
        if (options.UploadRateLimitPerMinute > 0)
        {
            builder.Services.AddRateLimiter(limiter =>
            {
                limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                limiter.AddPolicy(UploadPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                    (context.Connection.RemoteIpAddress, context.Request.Headers["X-Api-Key"].FirstOrDefault()),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = options.UploadRateLimitPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));
            });
        }
        // 세션 CSV 내려받기를 압축해 원격 브라우저와 분석 서버의 전송 시간을 줄인다
        builder.Services.AddResponseCompression(compression =>
        {
            compression.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
            compression.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
            compression.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Append("text/csv");
        });
        builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(
            brotli => brotli.Level = System.IO.Compression.CompressionLevel.Fastest);
        builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(
            gzip => gzip.Level = System.IO.Compression.CompressionLevel.Fastest);
        builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = options.MaxBodyBytes;
            // 선택 세션 일괄 다운로드(GET /api/downloads/sessions.*)가 수백 건 이상의 세션 ID를 받을 수 있게 여유를 둔다.
            kestrel.Limits.MaxRequestLineSize = 65536;
        });

        WebApplication app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = context.Response.Headers;
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                return Task.CompletedTask;
            });
            await next(context);
        });
        app.UseResponseCompression();
        app.UseMiddleware<ApiKeyAuth>();
        if (options.UploadRateLimitPerMinute > 0)
            app.UseRateLimiter();
        app.MapGet("/", () => Results.Redirect("/dashboard"));
        app.MapGet("/dashboard", HandleDashboard);
        RouteHandlerBuilder upload = app.MapPost("/api/logs", HandleUploadAsync);
        if (options.UploadRateLimitPerMinute > 0)
            upload.RequireRateLimiting(UploadPolicy);
        app.MapGet("/health", HandleHealth);
        app.MapGet("/api/months", HandleMonths);
        app.MapGet("/api/projects", HandleProjects);
        app.MapGet("/api/sessions", HandleSessions);
        app.MapGet("/api/sessions/{sessionId}", HandleSessionDetail);
        app.MapGet("/api/sessions/{sessionId}/csv", HandleSessionCsv);
        app.MapGet("/api/sessions/{sessionId}/raw", HandleSessionRaw);
        app.MapGet("/api/metrics", HandleMonthMetrics);
        app.MapDelete("/api/sessions/{sessionId}", HandleDeleteSession);
        app.MapDelete("/api/months/{month}", HandleDeleteMonth);
        app.MapGet("/api/trash", HandleTrashList);
        app.MapPost("/api/trash/{sessionId}/restore", HandleRestoreTrash);
        app.MapDelete("/api/trash/{sessionId}", (string sessionId, SessionTrash trash) =>
            !CsvSessionStore.IsValidSessionId(sessionId) ? Results.BadRequest(new { error = "invalid sessionId" })
            : trash.WithLock(() => trash.Purge(sessionId)) ? Results.Json(new { sessionId, purged = true }, _jsonOptions) : Results.NotFound());
        app.MapDelete("/api/trash", (SessionTrash trash) => Results.Json(new { purged = trash.WithLock(trash.PurgeAll) }, _jsonOptions));
        app.MapGet("/api/summary/{month}.csv", HandleSummary);
        ExportEndpoints.Map(app);
        BulkDownloadEndpoints.Map(app);

        PrepareStorage(options, app.Services.GetRequiredService<CsvSessionStore>(), app.Logger);

        app.Run();
    }

    /// <summary>
    /// POST /api/logs 처리기. 본문 크기와 수신함 여유 용량을 확인하고 저장한 뒤 202를 반환한다.
    /// gzip 해제·역직렬화·파트 저장·요약 재계산은 InboxProcessor가 나중에 몰아서 하므로,
    /// </summary>
    private static async Task<IResult> HandleUploadAsync(
        HttpContext context,
        ServerOptions options,
        UploadInbox inbox)
    {
        (bool tooLarge, byte[] body) = await ReadBodyAsync(context.Request, options.MaxBodyBytes, context.RequestAborted);
        if (tooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (body.Length == 0)
        {
            return Results.BadRequest(new { error = "empty body" });
        }

        bool bodyIsGzip = string.Equals(context.Request.Headers.ContentEncoding.ToString(), "gzip", StringComparison.OrdinalIgnoreCase);
        string project = context.Items[ApiKeyAuth.ProjectItem] as string ?? string.Empty;
        if (!await inbox.TrySaveAsync(body, bodyIsGzip, project, context.RequestAborted))
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        return Results.Json(new { queued = true }, _jsonOptions, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// GET /health 처리기. 서버 생존 확인용 텍스트 응답을 만든다.
    /// 입력값은 없으며 200 상태와 "ok" 본문을 반환한다.
    /// </summary>
    private static IResult HandleHealth()
    {
        return Results.Text("ok", "text/plain");
    }

    /// <summary>
    /// GET /dashboard 처리기. 브라우저 로그 열람 대시보드 HTML을 돌려준다.
    /// 입력값은 없으며 200 상태와 text/html 본문을 반환한다.
    /// </summary>
    private static IResult HandleDashboard(HttpContext context)
    {
        context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src 'self' data:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
        return Results.Content(DashboardPage.Html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// GET /api/months 처리기. 요약 파일이 있는 월 목록과 월별 집계를 돌려준다.
    /// 입력값은 없으며 200 상태와 월 목록 JSON을 반환한다.
    /// </summary>
    private static IResult HandleMonths(HttpContext context, string? project, SessionSummary summary)
    {
        return Results.Json(new MonthsResponse { Months = summary.ListMonths(EffectiveProject(context, project)) }, _jsonOptions);
    }

    /// <summary>
    /// GET /api/projects 처리기. 요약에 있는 프로젝트 이름과 세션 수를 돌려준다.
    /// 200과 프로젝트 목록 JSON을 반환한다. 프로젝트 열람 키면 그 프로젝트 하나만(세션이 없어도) 돌려주고 scope에 이름을 담는다.
    /// </summary>
    private static IResult HandleProjects(HttpContext context, SessionSummary summary, ApiKeys keys, ServerOptions options)
    {
        List<ProjectInfo> projects = summary.ListProjects();
        string? scope = ApiKeyAuth.ReadScopeOf(context);
        if (scope is not null)
        {
            projects = projects.Where(info => info.Name == scope).ToList();
            if (projects.Count == 0)
            {
                projects.Add(new ProjectInfo { Name = scope, Sessions = 0 });
            }
        }

        bool canMutate = keys.IsAllowed(context.Request.Headers["X-Api-Key"].FirstOrDefault(), ApiRole.Admin);
        return Results.Json(new { projects, scope, canMutate, trashRetentionDays = options.TrashRetentionDays }, _jsonOptions);
    }

    /// <summary>
    /// GET /api/trash 처리기. 휴지통 항목을 돌려준다. 프로젝트 열람 키면 그 프로젝트 항목만 보인다.
    /// </summary>
    private static IResult HandleTrashList(HttpContext context, ServerOptions options, SessionTrash trash)
    {
        string? scope = ApiKeyAuth.ReadScopeOf(context);
        List<TrashItem> items = trash.WithLock(trash.List);
        if (scope is not null)
        {
            items = items.Where(item => item.Row?.Project == scope).ToList();
        }

        return Results.Json(new TrashListResponse { RetentionDays = options.TrashRetentionDays, Items = items }, _jsonOptions);
    }

    /// <summary>
    /// 요청에 적용할 프로젝트 조건. 프로젝트 열람 키면 요청 값과 상관없이 그 프로젝트로 고정한다.
    /// </summary>
    private static string? EffectiveProject(HttpContext context, string? requested)
    {
        return ApiKeyAuth.ReadScopeOf(context) ?? requested;
    }

    /// <summary>
    /// 제한 없는 키는 모든 세션을 볼 수 있다. 프로젝트 열람 키는 최신 요약 행과 메타가 모두 같은 프로젝트를 가리켜야 한다.
    /// </summary>
    internal static bool CanReadSession(HttpContext context, SessionSummary summary, CsvSessionStore store, string sessionId)
    {
        string? scope = ApiKeyAuth.ReadScopeOf(context);
        return scope is null || (summary.FindSession(sessionId)?.Row.Project == scope && store.ReadMeta(sessionId)?.Project == scope);
    }

    /// <summary>
    /// GET /api/sessions 처리기. 월별 세션 목록을 검색 조건에 맞춰 돌려준다.
    /// month(필수), version(앱 버전 정확히 일치), q(ID·플랫폼·버전 부분 일치), onlyIssues(경고·오류·예외가 있는 세션만), sort(date·errors·total)를 사용하며
    /// month 형식이 틀리면 400, 그 외에는 200과 세션 목록 JSON을 반환한다.
    /// </summary>
    private static IResult HandleSessions(
        string? month,
        string? version,
        string? q,
        string? onlyIssues,
        string? sort,
        string? project,
        HttpContext context,
        SessionSummary summary)
    {
        if (string.IsNullOrEmpty(month) || !_monthPattern.IsMatch(month))
        {
            return Results.BadRequest(new { error = "month must be yyyy-MM" });
        }

        project = EffectiveProject(context, project);
        List<SessionRow> sessions = summary.GetMonthSessions(month).Where(row => SessionSummary.ProjectMatches(row, project)).ToList();
        List<string> versions = sessions.Select(row => row.AppVersion).Distinct(StringComparer.Ordinal).ToList();
        versions.Sort((a, b) => AppVersionOrder.Compare(b, a));

        if (!string.IsNullOrEmpty(version))
        {
            sessions = sessions.Where(row => string.Equals(row.AppVersion, version, StringComparison.Ordinal)).ToList();
        }

        if (!string.IsNullOrEmpty(q))
        {
            sessions = sessions.Where(row =>
                row.SessionId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || row.Platform.Contains(q, StringComparison.OrdinalIgnoreCase)
                || row.AppVersion.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (string.Equals(onlyIssues, "true", StringComparison.OrdinalIgnoreCase))
        {
            sessions = sessions.Where(row => row.Warnings + row.Errors + row.Exceptions > 0).ToList();
        }

        sessions = sort switch
        {
            "errors" => sessions.OrderByDescending(row => row.Errors + row.Exceptions).ThenByDescending(row => row.DateUtc).ToList(),
            "total" => sessions.OrderByDescending(row => row.Total).ThenByDescending(row => row.DateUtc).ToList(),
            _ => sessions,
        };

        return Results.Json(new SessionListResponse { Month = month, Count = sessions.Count, Versions = versions, Sessions = sessions }, _jsonOptions);
    }

    /// <summary>
    /// GET /api/sessions/{sessionId} 처리기. 세션 메타와 필터링한 로그 항목 페이지를 돌려준다.
    /// levels(쉼표 구분), category, scene, q(메시지·데이터·스택 부분 일치), offset, limit을 사용하며
    /// 세션 파일과 요약 행이 모두 없으면 404, 그 외에는 200과 상세 JSON을 반환한다.
    /// </summary>
    private static IResult HandleSessionDetail(
        string sessionId,
        string? levels,
        string? category,
        string? scene,
        string? q,
        string? offset,
        string? limit,
        HttpContext context,
        ServerOptions options,
        CsvSessionStore store,
        SessionSummary summary,
        SessionEntryCache entryCache)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        (string Month, SessionRow Row)? meta = summary.FindSession(sessionId);
        List<LogEntry>? parsed = entryCache.Get(sessionId);
        if (meta is null && parsed is null)
        {
            return Results.NotFound();
        }

        SessionRow metaRow = meta?.Row ?? new SessionRow();
        List<LogEntry> entries = parsed ?? new List<LogEntry>();
        HashSet<string> levelSet = ParseLevels(levels);
        int parsedOffset = Math.Max(0, ParseIntQuery(offset));
        int parsedLimit = Math.Clamp(ParseIntQuery(limit, SessionQuery.DefaultLimit), 1, SessionQuery.MaxLimit);
        (int matched, List<LogEntry> page) = SessionQuery.Filter(
            entries, levelSet, category ?? string.Empty, scene ?? string.Empty, q ?? string.Empty, parsedOffset, parsedLimit);

        Dictionary<string, (long Count, double Sum)> metricMap = MetricMath.ToMap(store.ReadMetrics(sessionId));

        return Results.Json(new SessionDetailResponse
        {
            SessionId = sessionId,
            HasCsv = parsed is not null,
            HasSummaryRow = meta is not null,
            DateUtc = metaRow.DateUtc,
            DurationSec = metaRow.DurationSec,
            EndedCleanly = metaRow.EndedCleanly,
            Total = metaRow.Total,
            Warnings = metaRow.Warnings,
            Errors = metaRow.Errors,
            Exceptions = metaRow.Exceptions,
            IsEditor = metaRow.IsEditor,
            Platform = metaRow.Platform,
            AppVersion = metaRow.AppVersion,
            Project = metaRow.Project,
            Matched = matched,
            Returned = page.Count,
            Offset = parsedOffset,
            Entries = page,
            Metrics = MetricMath.ToStats(metricMap),
            Derived = MetricMath.Evaluate(options.DerivedMetrics, metricMap),
        }, _jsonOptions);
    }

    /// <summary>
    /// GET /api/sessions/{sessionId}/csv 처리기. 세션 CSV 파일을 내려준다.
    /// sessionId를 입력으로 사용하며 파일이 없으면 404를 반환한다.
    /// </summary>
    private static IResult HandleSessionCsv(string sessionId, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        // 큰 세션(100MB 이상)도 메모리에 올리지 않고 파일을 그대로 흘려 보낸다.
        // 응답 압축이 Content-Length를 지우더라도 브라우저가 진행률을 계산할 수 있게 원본 크기를 헤더에 남긴다.
        string path = store.SessionCsvPath(sessionId);
        if (File.Exists(path))
        {
            long length = new FileInfo(path).Length;
            context.Response.Headers["X-LogKit-Sessions"] = "1";
            context.Response.Headers["X-LogKit-Files"] = "1";
            context.Response.Headers["X-LogKit-Source-Bytes"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["X-LogKit-Compressed"] = "0";
        }
        return StreamStorageFile(path, "text/csv; charset=utf-8", sessionId + ".csv");
    }

    /// <summary>
    /// GET /api/sessions/{sessionId}/raw 처리기. 수신 원문 gzip을 내려준다.
    /// sessionId를 입력으로 사용하며 파일이 없으면 404를 반환한다.
    /// </summary>
    private static IResult HandleSessionRaw(string sessionId, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        byte[]? bytes = store.ReadRawMerged(sessionId);
        if (bytes is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers["X-LogKit-Sessions"] = "1";
        context.Response.Headers["X-LogKit-Files"] = "1";
        context.Response.Headers["X-LogKit-Source-Bytes"] = bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-LogKit-Compressed"] = "0";
        return Results.File(bytes, "application/gzip", sessionId + ".jsonl.gz");
    }

    /// <summary>
    /// DELETE /api/sessions/{sessionId} 처리기. 세션 파일을 휴지통으로 옮기고 요약 행을 지운다.
    /// sessionId를 입력으로 사용하며 옮긴 것이 없으면 404, 있으면 200과 결과 JSON을 반환한다.
    /// </summary>
    private static IResult HandleDeleteSession(string sessionId, SessionTrash trash)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!trash.WithLock(() => trash.MoveToTrash(sessionId)))
        {
            return Results.NotFound();
        }

        Console.WriteLine($"trash session={sessionId}");
        return Results.Json(new DeleteSessionResponse { SessionId = sessionId, MovedToTrash = true }, _jsonOptions);
    }

    /// <summary>
    /// POST /api/trash/{sessionId}/restore 처리기. 휴지통의 세션을 되살린다.
    /// 없으면 404, 같은 세션 파일이 이미 있으면 409, 성공하면 200을 반환한다.
    /// </summary>
    private static IResult HandleRestoreTrash(string sessionId, SessionTrash trash)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        return trash.WithLock(() => trash.Restore(sessionId)) switch
        {
            TrashRestoreResult.Restored => Results.Json(new { sessionId, restored = true }, _jsonOptions),
            TrashRestoreResult.Conflict => Results.Conflict(new { error = "같은 세션 파일이 이미 있어 복원하지 않았습니다" }),
            _ => Results.NotFound(),
        };
    }

    /// <summary>
    /// DELETE /api/months/{month} 처리기. 월의 모든 세션을 휴지통으로 옮기고 월 요약 파일을 지운다.
    /// month(yyyy-MM)를 입력으로 사용하며 지운 것이 없으면 404, 있으면 200과 결과 JSON을 반환한다.
    /// </summary>
    private static IResult HandleDeleteMonth(string month, SessionTrash trash, SessionSummary summary, CsvSessionStore store)
    {
        if (string.IsNullOrEmpty(month) || !_monthPattern.IsMatch(month))
        {
            return Results.BadRequest(new { error = "month must be yyyy-MM" });
        }

        (int deletedSessions, bool deletedSummaryFile) = trash.WithLock(() =>
            MonthSummaryRemoval.Remove(summary, month, row => ArchiveMonthRow(row, trash, store)));
        if (deletedSessions == 0 && !deletedSummaryFile)
        {
            return Results.NotFound();
        }

        Console.WriteLine($"trash month={month} sessions={deletedSessions} summaryFile={deletedSummaryFile}");
        return Results.Json(new DeleteMonthResponse
        {
            Month = month,
            DeletedSessions = deletedSessions,
            DeletedSummaryFile = deletedSummaryFile,
        }, _jsonOptions);
    }

    private static void ArchiveMonthRow(SessionRow row, SessionTrash trash, CsvSessionStore store)
    {
        string id = row.SessionId;
        if (!CsvSessionStore.IsValidSessionId(id))
            throw new InvalidDataException("월 요약의 세션 ID가 잘못되었습니다.");

        string directory = Path.Combine(trash.TrashDirectory, id);
        string itemPath = Path.Combine(directory, "trash.json");
        // 중단 후 재시도하면 이미 옮긴 파일을 유지하고 남은 파일부터 계속 옮긴다.
        string pendingPath = Path.Combine(directory, ".moving");
        bool resuming = File.Exists(pendingPath);
        if (!resuming)
        {
            if (File.Exists(itemPath) && !store.HasSessionFiles(id))
            {
                // 파일 이동은 끝났지만 요약 삭제가 중단됐거나 요약 행만 다시 만들어진 세션이다.
                TrashItem existing = JsonSerializer.Deserialize<TrashItem>(StorageFile.ReadText(itemPath), _jsonOptions)
                    ?? throw new InvalidDataException("휴지통 항목을 읽을 수 없습니다.");
                existing.Row = row;
                StorageFile.WriteAtomicBytes(itemPath, JsonSerializer.SerializeToUtf8Bytes(existing, _jsonOptions));
                return;
            }
            trash.Purge(id);
            Directory.CreateDirectory(directory);
            using (File.Create(pendingPath)) { }
        }

        TrashItem item = new() { SessionId = id, DeletedUtc = DateTime.UtcNow, Row = row };
        StorageFile.WriteAtomicBytes(itemPath, JsonSerializer.SerializeToUtf8Bytes(item, _jsonOptions));
        item.Files = store.MoveSessionFiles(id, directory);
        if (resuming)
            item.Files = Directory.EnumerateDirectories(directory).Sum(dir => Directory.EnumerateFiles(dir).Count());
        StorageFile.WriteAtomicBytes(itemPath, JsonSerializer.SerializeToUtf8Bytes(item, _jsonOptions));
        File.Delete(pendingPath);
    }

    /// <summary>
    /// GET /api/metrics 처리기. 월 전체 세션의 플레이 지표를 합산하고 파생 지표를 계산한다.
    /// month(yyyy-MM)를 입력으로 사용하며, 형식이 틀리면 400, 그 외에는 200과 월 지표 JSON을 반환한다.
    /// </summary>
    private static IResult HandleMonthMetrics(
        string? month,
        string? project,
        HttpContext context,
        ServerOptions options,
        CsvSessionStore store,
        SessionSummary summary)
    {
        if (string.IsNullOrEmpty(month) || !_monthPattern.IsMatch(month))
        {
            return Results.BadRequest(new { error = "month must be yyyy-MM" });
        }

        project = EffectiveProject(context, project);

        List<SessionRow> sessions = summary.GetMonthSessions(month).Where(row => SessionSummary.ProjectMatches(row, project)).ToList();
        Dictionary<string, (long Count, double Sum)> merged = new(StringComparer.Ordinal);
        foreach (SessionRow session in sessions)
        {
            MetricMath.MergeInto(merged, store.ReadMetrics(session.SessionId));
        }

        return Results.Json(new MonthMetricsResponse
        {
            Month = month,
            Sessions = sessions.Count,
            Metrics = MetricMath.ToStats(merged),
            Derived = MetricMath.Evaluate(options.DerivedMetrics, merged),
        }, _jsonOptions);
    }

    /// <summary>
    /// levels 쿼리 값을 레벨 집합으로 바꾼다.
    /// levels(쉼표 구분)를 입력으로 사용하며 비었거나 null이면 빈 집합(전체 허용)을 반환한다.
    /// </summary>
    private static HashSet<string> ParseLevels(string? levels)
    {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(levels))
        {
            return set;
        }

        foreach (string part in levels.Split(','))
        {
            string trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                set.Add(trimmed);
            }
        }

        return set;
    }

    /// <summary>쿼리 정수를 관대하게 읽는다. text가 없거나 형식이 틀리면 fallback을 반환한다.</summary>
    private static int ParseIntQuery(string? text, int fallback = 0)
    {
        return int.TryParse(text, out int value) ? value : fallback;
    }

    /// <summary>
    /// GET /api/summary/{yyyy-MM}.csv 처리기. 월별 요약 CSV 파일을 내려준다.
    /// month(yyyy-MM)를 입력으로 사용하며 파일이 있으면 text/csv 스트림, 없거나 형식이 틀리면 404를 반환한다.
    /// 월 요약에는 모든 프로젝트가 섞여 있으므로 프로젝트 열람 키는 403을 받는다.
    /// </summary>
    private static IResult HandleSummary(string month, HttpContext context, ServerOptions options)
    {
        if (ApiKeyAuth.ReadScopeOf(context) is not null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.IsNullOrEmpty(month) || !_monthPattern.IsMatch(month))
        {
            return Results.NotFound();
        }

        string path = Path.Combine(options.DataPath, "summary", month + ".csv");
        return StreamStorageFile(path, "text/csv; charset=utf-8", month + ".csv");
    }

    internal static IResult StreamStorageFile(string path, string contentType, string fileDownloadName)
    {
        try
        {
            return Results.Stream(StorageFile.OpenRead(path), contentType, fileDownloadName: fileDownloadName);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Results.NotFound();
        }
    }

    /// <summary>
    /// 요청 본문을 MaxBodyBytes 이하로 읽는다. Content-Length가 상한을 넘으면 읽지 않고 즉시 거부한다.
    /// request와 maxBytes를 입력으로 사용하며 초과 여부와 읽은 바이트를 반환하고, 초과한 본문은 버린다.
    /// </summary>
    private static async Task<(bool TooLarge, byte[] Body)> ReadBodyAsync(HttpRequest request, long maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength is long declaredLength && declaredLength > maxBytes)
        {
            return (true, System.Array.Empty<byte>());
        }

        using MemoryStream buffer = new();
        byte[] chunk = new byte[64 * 1024];
        long total = 0L;

        while (true)
        {
            int read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return (true, System.Array.Empty<byte>());
            }

            buffer.Write(chunk, 0, read);
        }

        return (false, buffer.ToArray());
    }

    /// <summary>
    /// 기동 시 data 디렉터리를 준비하고 인증 설정을 확인한다.
    /// options와 sessionStore를 사용하며 파일 시스템 상태를 변경하고 결과를 로그로 남긴다.
    /// </summary>
    private static void PrepareStorage(ServerOptions options, CsvSessionStore sessionStore, ILogger logger)
    {
        sessionStore.EnsureDirectories();

        if (string.IsNullOrEmpty(options.ApiKey))
        {
            logger.LogWarning("ApiKey가 비어 있어 /api 경로가 모든 요청을 401으로 거부합니다");
        }
        else if (string.IsNullOrEmpty(options.ReadApiKey) || string.IsNullOrEmpty(options.UploadApiKey))
        {
            logger.LogInformation("읽기·업로드 키가 비어 있어 관리 키로 대신합니다(단일 키 설정)");
        }

        foreach (string name in options.ProjectReadKeys.Keys.Where(name => !options.Projects.ContainsKey(name)))
        {
            logger.LogWarning("열람 키만 있고 업로드 키가 없는 프로젝트: {Project}", name);
        }

        logger.LogInformation(
            "LogServer 준비 완료 dataPath={DataPath} maxBodyBytes={MaxBodyBytes} keepRaw={KeepRawJsonl}",
            options.DataPath,
            options.MaxBodyBytes,
            options.KeepRawJsonl);
    }
}

internal sealed class RetentionCleanupService(SessionTrash trash, CsvSessionStore store, UploadInbox inbox,
    ILogger<RetentionCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        TimeSpan interval = TimeSpan.FromHours(1);
        using PeriodicTimer timer = new(interval);
        try
        {
            do
            {
                stoppingToken.ThrowIfCancellationRequested();
                Cleanup("휴지통", () => trash.WithLock(trash.PurgeExpired));
                Cleanup("raw", store.DeleteExpiredRawFiles);
                Cleanup("수신함 임시 파일", () => inbox.DeleteStaleTempFiles(interval));
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Cleanup(string name, Func<int> deleteExpired)
    {
        try
        {
            int count = deleteExpired();
            if (count > 0)
                logger.LogInformation("{Name} 자동 삭제 {Count}건", name, count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name} 자동 삭제 실패", name);
        }
    }
}

internal static class TrashAccess
{
    // 월 삭제와 개별 휴지통 요청, 자동 정리가 같은 항목을 동시에 변경하지 않게 한다.
    internal static T WithLock<T>(this SessionTrash trash, Func<T> operation)
    {
        lock (trash)
            return operation();
    }
}
