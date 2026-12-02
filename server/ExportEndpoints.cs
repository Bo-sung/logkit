namespace LogServer;

/// <summary>
/// 분석 서버가 로그를 복사해 가져갈 때 쓰는 내보내기 API.
/// 세션 목록(변경 시각 포함)과 세션별 통합 CSV·메타·지표 파일을 내준다. 모두 X-Api-Key 인증을 거친다.
/// 분석 서버는 목록의 updatedUtc가 자기 사본과 다른 세션만 내려받으므로, 수신 서버는 상태를 기억하지 않는다.
/// </summary>
public static class ExportEndpoints
{
    private static readonly System.Text.Json.JsonSerializerOptions _jsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>내보내기 엔드포인트를 앱에 연결한다.</summary>
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/export/index", HandleIndex);
        app.MapGet("/api/export/sessions/{sessionId}/csv", HandleCsv);
        app.MapGet("/api/export/sessions/{sessionId}/meta", HandleMeta);
        app.MapGet("/api/export/sessions/{sessionId}/metrics", HandleMetrics);
    }

    /// <summary>
    /// GET /api/export/index 처리기. 저장된 모든 세션의 ID와 마지막 변경 시각(UTC, ISO 8601)을 돌려준다.
    /// 입력값은 없으며 200과 {generatedUtc, sessions:[{sessionId, updatedUtc}]} JSON을 반환한다.
    /// 세션 파일이 하나도 없는 항목은 목록에서 빠진다. project(쿼리)를 주면 그 프로젝트 세션만 돌려준다.
    /// 프로젝트 열람 키면 project는 그 키의 프로젝트로 고정된다.
    /// </summary>
    private static IResult HandleIndex(string? project, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        project = ApiKeyAuth.ReadScopeOf(context) ?? project;

        Dictionary<string, SessionRow>? latestRows = null;
        if (!string.IsNullOrEmpty(project))
        {
            latestRows = new(StringComparer.Ordinal);
            // 월과 세션 행이 모두 최신순이므로 처음 만난 행이 FindSession의 선택과 같다.
            foreach (MonthInfo month in summary.ListMonths())
            {
                foreach (SessionRow row in summary.GetMonthSessions(month.Month))
                {
                    latestRows.TryAdd(row.SessionId, row);
                }
            }
        }

        List<ExportIndexItem> sessions = new();
        foreach ((string sessionId, DateTime updated) in store.ListSessionChanges())
        {
            if (latestRows is not null && (!latestRows.TryGetValue(sessionId, out SessionRow? row)
                || row.Project != project || store.ReadMeta(sessionId)?.Project != project))
            {
                continue;
            }

            sessions.Add(new ExportIndexItem
            {
                SessionId = sessionId,
                UpdatedUtc = DateTime.SpecifyKind(updated, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            });
        }

        return Results.Json(new ExportIndexResponse
        {
            GeneratedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Sessions = sessions,
        }, _jsonOptions);
    }

    /// <summary>
    /// GET /api/export/sessions/{sessionId}/csv 처리기. 세션의 통합 CSV를 스트림으로 내려준다.
    /// sessionId를 입력으로 사용하며 형식이 틀리면 400, 파일이 없으면 404를 반환한다.
    /// </summary>
    private static IResult HandleCsv(string sessionId, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!Program.CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        return Program.StreamStorageFile(store.SessionCsvPath(sessionId), "text/csv; charset=utf-8", sessionId + ".csv");
    }

    /// <summary>
    /// GET /api/export/sessions/{sessionId}/meta 처리기. 세션 메타 JSON(앱 버전·플랫폼·시작/종료 시각)을 내려준다.
    /// sessionId를 입력으로 사용하며 형식이 틀리면 400, 파일이 없으면 404를 반환한다.
    /// </summary>
    private static IResult HandleMeta(string sessionId, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!Program.CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        return Program.StreamStorageFile(store.MetaPath(sessionId), "application/json; charset=utf-8", sessionId + ".meta.json");
    }

    /// <summary>
    /// GET /api/export/sessions/{sessionId}/metrics 처리기. 세션 지표 CSV(Count·Measure 누적)를 내려준다.
    /// sessionId를 입력으로 사용하며 형식이 틀리면 400, 파일이 없으면 404를 반환한다.
    /// </summary>
    private static IResult HandleMetrics(string sessionId, HttpContext context, CsvSessionStore store, SessionSummary summary)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return Results.BadRequest(new { error = "invalid sessionId" });
        }

        if (!Program.CanReadSession(context, summary, store, sessionId))
        {
            return Results.NotFound();
        }

        return Program.StreamStorageFile(store.MetricsCsvPath(sessionId), "text/csv; charset=utf-8", sessionId + ".metrics.csv");
    }
}
