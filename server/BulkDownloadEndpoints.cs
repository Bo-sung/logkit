using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using System.Text.RegularExpressions;

namespace LogServer;

/// <summary>
/// 월 단위 및 선택 세션 일괄 내려받기. 선택한 월(과 프로젝트) 또는 지정한 세션 ID 목록의 로그를 ZIP 한 파일로 묶거나,
/// 세션별 CSV를 session_id 열을 붙여 하나의 CSV로 합쳐 돌려준다.
/// 모두 GET 조회라 열람 키로도 받을 수 있고, 프로젝트 열람 키면 그 프로젝트로 범위가 고정된다.
/// 파일은 응답 스트림에 흘려 보내므로 세션 CSV·원문을 통째로 메모리에 올리지 않는다.
/// </summary>
public static class BulkDownloadEndpoints
{
    private static readonly Regex _monthPattern = new(@"\A[0-9]{4}-[0-9]{2}\z", RegexOptions.Compiled);

    private static readonly UTF8Encoding _utf8NoBom = new(false);
    private static readonly UTF8Encoding _utf8Bom = new(true);
    private const string CsvCrlf = "\r\n";
    private const int CopyBufferSize = 64 * 1024;
    private const int MaxSelectedSessions = 2000;

    /// <summary>다운로드 항목 하나. ZIP 안의 이름과 실제 파일 경로를 짝짓는다.</summary>
    private sealed record BulkEntry(string EntryName, string Path);

    /// <summary>일괄 내려받기 엔드포인트를 앱에 연결한다.</summary>
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/downloads/months/{month}.zip", HandleMonthZipAsync);
        app.MapGet("/api/downloads/months/{month}.csv", HandleMonthCsvAsync);
        app.MapGet("/api/downloads/sessions.zip", HandleSelectedZipAsync);
        app.MapGet("/api/downloads/sessions.csv", HandleSelectedCsvAsync);
    }

    /// <summary>
    /// GET /api/downloads/months/{month}.zip 처리기.
    /// format=csv 면 세션별 통합 CSV를, format=raw 면 세션별 원문 gzip 파트 파일을 ZIP으로 묶는다.
    /// format을 생략하면 csv로 본다. 월 형식이 틀리면 400, 받을 파일이 없으면 404.
    /// </summary>
    private static async Task HandleMonthZipAsync(
        string month,
        string? format,
        string? project,
        bool? excludeEditor,
        HttpContext context,
        CsvSessionStore store,
        SessionSummary summary)
    {
        if (!_monthPattern.IsMatch(month))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "month must be yyyy-MM");
            return;
        }

        string normalized = string.IsNullOrEmpty(format) ? "csv" : format.Trim().ToLowerInvariant();
        if (normalized is not ("csv" or "raw"))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "format must be csv or raw");
            return;
        }

        bool skipEditor = excludeEditor == true;
        string? effectiveProject = EffectiveProject(context, project);
        List<SessionRow> rows = ScopedRows(month, effectiveProject, skipEditor, context, store, summary);
        List<BulkEntry> entries = new();
        List<string> sessionIds = new();
        foreach (SessionRow row in rows)
        {
            if (normalized == "csv")
            {
                string path = store.SessionCsvPath(row.SessionId);
                if (File.Exists(path))
                {
                    entries.Add(new BulkEntry(row.SessionId + ".csv", path));
                    sessionIds.Add(row.SessionId);
                }
            }
            else
            {
                List<string> parts = RawPartPaths(store, row.SessionId);
                if (parts.Count > 0)
                {
                    sessionIds.Add(row.SessionId);
                    foreach (string part in parts)
                    {
                        entries.Add(new BulkEntry(Path.GetFileName(part), part));
                    }
                }
            }
        }

        if (entries.Count == 0)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound,
                "no " + normalized + " logs in month " + month);
            return;
        }

        string fileName = DownloadFileName(month, effectiveProject, skipEditor, normalized + ".zip");
        string manifestText =
            "LogKit month download\r\n" +
            "month=" + month + "\r\n" +
            "project=" + (string.IsNullOrEmpty(effectiveProject) ? "(all)" : effectiveProject) + "\r\n" +
            "excludeEditor=" + (skipEditor ? "true" : "false") + "\r\n" +
            "format=" + normalized + "\r\n" +
            "generatedUtc=" + DateTime.UtcNow.ToString("O") + "\r\n" +
            "sessions=" + sessionIds.Count + "\r\n" +
            "files=" + entries.Count + "\r\n\r\n" +
            string.Join("\r\n", sessionIds) + "\r\n";

        await WriteZipStreamAsync(context, fileName, normalized, sessionIds.Count, sessionIds.Count, entries, manifestText);
    }

    /// <summary>
    /// GET /api/downloads/months/{month}.csv 처리기.
    /// 세션별 통합 CSV를 session_id 열을 붙여 하나의 CSV로 이어 붙인다(원본 세션 CSV의 헤더는 한 번만 쓴다).
    /// 월 형식이 틀리면 400, 받을 세션 CSV가 없으면 404.
    /// </summary>
    private static async Task HandleMonthCsvAsync(
        string month,
        string? project,
        bool? excludeEditor,
        HttpContext context,
        CsvSessionStore store,
        SessionSummary summary)
    {
        if (!_monthPattern.IsMatch(month))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "month must be yyyy-MM");
            return;
        }

        bool skipEditor = excludeEditor == true;
        string? effectiveProject = EffectiveProject(context, project);
        List<(string SessionId, string Path)> files = new();
        foreach (SessionRow row in ScopedRows(month, effectiveProject, skipEditor, context, store, summary))
        {
            string path = store.SessionCsvPath(row.SessionId);
            if (File.Exists(path))
            {
                files.Add((row.SessionId, path));
            }
        }

        if (files.Count == 0)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound,
                "no csv logs in month " + month);
            return;
        }

        string fileName = DownloadFileName(month, effectiveProject, skipEditor, "csv");
        await WriteMergedCsvStreamAsync(context, fileName, files.Count, files);
    }

    /// <summary>
    /// GET /api/downloads/sessions.zip 처리기.
    /// ids(쉼표 구분) 또는 id(반복) 쿼리로 지정한 세션들의 CSV 또는 RAW 파트를 ZIP 한 파일로 묶어 내려준다.
    /// 권한이 없거나 파일이 없는 세션은 제외하며, 남은 파일이 없으면 404를 돌려준다.
    /// </summary>
    private static async Task HandleSelectedZipAsync(
        string? format,
        string? month,
        HttpContext context,
        CsvSessionStore store,
        SessionSummary summary)
    {
        string normalized = string.IsNullOrEmpty(format) ? "csv" : format.Trim().ToLowerInvariant();
        if (normalized is not ("csv" or "raw"))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "format must be csv or raw");
            return;
        }

        (List<string>? requestedIds, string? parseError) = ParseSelectedSessionIds(context);
        if (parseError is not null || requestedIds is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, parseError ?? "ids is required");
            return;
        }

        List<BulkEntry> entries = new();
        List<string> sessionIds = new();
        foreach (string sessionId in requestedIds)
        {
            if (!Program.CanReadSession(context, summary, store, sessionId))
            {
                continue;
            }

            if (normalized == "csv")
            {
                string path = store.SessionCsvPath(sessionId);
                if (File.Exists(path))
                {
                    entries.Add(new BulkEntry(sessionId + ".csv", path));
                    sessionIds.Add(sessionId);
                }
            }
            else
            {
                List<string> parts = RawPartPaths(store, sessionId);
                if (parts.Count > 0)
                {
                    sessionIds.Add(sessionId);
                    foreach (string part in parts)
                    {
                        entries.Add(new BulkEntry(Path.GetFileName(part), part));
                    }
                }
            }
        }

        if (entries.Count == 0)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound,
                "no " + normalized + " logs for selected sessions");
            return;
        }

        string fileName = SelectedDownloadFileName(month, sessionIds.Count, normalized + ".zip");
        string manifestText =
            "LogKit selected sessions download\r\n" +
            "mode=selected\r\n" +
            "format=" + normalized + "\r\n" +
            "generatedUtc=" + DateTime.UtcNow.ToString("O") + "\r\n" +
            "requested=" + requestedIds.Count + "\r\n" +
            "sessions=" + sessionIds.Count + "\r\n" +
            "files=" + entries.Count + "\r\n\r\n" +
            string.Join("\r\n", sessionIds) + "\r\n";

        await WriteZipStreamAsync(context, fileName, normalized, sessionIds.Count, requestedIds.Count, entries, manifestText);
    }

    /// <summary>
    /// GET /api/downloads/sessions.csv 처리기.
    /// 지정한 세션들의 CSV를 session_id 열을 붙여 하나의 통합 CSV로 스트리밍한다.
    /// </summary>
    private static async Task HandleSelectedCsvAsync(
        string? month,
        HttpContext context,
        CsvSessionStore store,
        SessionSummary summary)
    {
        (List<string>? requestedIds, string? parseError) = ParseSelectedSessionIds(context);
        if (parseError is not null || requestedIds is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, parseError ?? "ids is required");
            return;
        }

        List<(string SessionId, string Path)> files = new();
        foreach (string sessionId in requestedIds)
        {
            if (!Program.CanReadSession(context, summary, store, sessionId))
            {
                continue;
            }

            string path = store.SessionCsvPath(sessionId);
            if (File.Exists(path))
            {
                files.Add((sessionId, path));
            }
        }

        if (files.Count == 0)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound,
                "no csv logs for selected sessions");
            return;
        }

        string fileName = SelectedDownloadFileName(month, files.Count, "csv");
        await WriteMergedCsvStreamAsync(context, fileName, requestedIds.Count, files);
    }

    /// <summary>ZIP 스트림 응답 본문과 진행률 메타 헤더를 기록한다.</summary>
    private static async Task WriteZipStreamAsync(
        HttpContext context,
        string fileName,
        string normalizedFormat,
        int sessionCount,
        int requestedSessionCount,
        List<BulkEntry> entries,
        string manifestText)
    {
        long sourceBytes = SumFileBytes(entries.Select(e => e.Path));
        bool compressed = normalizedFormat == "csv";

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/zip";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        context.Response.ContentLength = null;
        WriteProgressHeaders(context, sessionCount, requestedSessionCount, entries.Count, sourceBytes, compressed);

        CancellationToken token = context.RequestAborted;
        // ZipArchive의 종료(중앙 디렉터리 기록)는 동기 쓰기를 쓰므로 응답 본문 동기 쓰기를 허용한다.
        if (context.Features.Get<IHttpBodyControlFeature>() is { } bodyControl)
        {
            bodyControl.AllowSynchronousIO = true;
        }

        CompressionLevel level = compressed ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
        using (ZipArchive archive = new(context.Response.Body, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry manifest = archive.CreateEntry("_manifest.txt", CompressionLevel.Optimal);
            manifest.LastWriteTime = DateTimeOffset.UtcNow;
            await using (Stream manifestStream = manifest.Open())
            {
                byte[] bytes = _utf8NoBom.GetBytes(manifestText);
                await manifestStream.WriteAsync(bytes, token);
            }
            // 첫 응답 헤더와 매니페스트를 바로 플러시해 브라우저가 즉시 진행 현황을 표시할 수 있게 한다.
            await context.Response.Body.FlushAsync(token);

            foreach (BulkEntry entry in entries)
            {
                FileStream source;
                try
                {
                    source = StorageFile.OpenRead(entry.Path);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                await using (source)
                {
                    ZipArchiveEntry zipEntry = archive.CreateEntry(entry.EntryName, level);
                    DateTime modifiedUtc = File.GetLastWriteTimeUtc(entry.Path);
                    if (modifiedUtc.Year >= 1980)
                    {
                        zipEntry.LastWriteTime = new DateTimeOffset(modifiedUtc);
                    }

                    await using Stream target = zipEntry.Open();
                    await source.CopyToAsync(target, CopyBufferSize, token);
                }
            }
        }

        await context.Response.Body.FlushAsync(token);
    }

    /// <summary>통합 CSV 스트림 응답 본문과 진행률 메타 헤더를 기록한다.</summary>
    private static async Task WriteMergedCsvStreamAsync(
        HttpContext context,
        string fileName,
        int requestedSessionCount,
        List<(string SessionId, string Path)> files)
    {
        long sourceBytes = SumFileBytes(files.Select(f => f.Path));

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        context.Response.ContentLength = null;
        WriteProgressHeaders(context, files.Count, requestedSessionCount, files.Count, sourceBytes, compressed: false);

        CancellationToken token = context.RequestAborted;
        Stream output = context.Response.Body;
        await output.WriteAsync(_utf8Bom.GetPreamble(), token);
        string header = ReadSessionCsvHeader(files[0].Path);
        await output.WriteAsync(_utf8NoBom.GetBytes("session_id," + header + CsvCrlf), token);
        await output.FlushAsync(token);

        foreach ((string sessionId, string path) in files)
        {
            await CopySessionCsvRowsAsync(path, sessionId, output, token);
        }

        await output.FlushAsync(token);
    }

    private static void WriteProgressHeaders(
        HttpContext context,
        int sessionCount,
        int requestedSessionCount,
        int fileCount,
        long sourceBytes,
        bool compressed)
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers["X-LogKit-Sessions"] = sessionCount.ToString(CultureInfo.InvariantCulture);
        headers["X-LogKit-Requested-Sessions"] = requestedSessionCount.ToString(CultureInfo.InvariantCulture);
        headers["X-LogKit-Files"] = fileCount.ToString(CultureInfo.InvariantCulture);
        headers["X-LogKit-Source-Bytes"] = sourceBytes.ToString(CultureInfo.InvariantCulture);
        headers["X-LogKit-Compressed"] = compressed ? "1" : "0";
    }

    private static (List<string>? Ids, string? Error) ParseSelectedSessionIds(HttpContext context)
    {
        List<string> ordered = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string key in new[] { "ids", "id" })
        {
            foreach (string? raw in context.Request.Query[key])
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!CsvSessionStore.IsValidSessionId(part))
                    {
                        return (null, "invalid sessionId");
                    }

                    if (seen.Add(part))
                    {
                        ordered.Add(part);
                        if (ordered.Count > MaxSelectedSessions)
                        {
                            return (null, "too many sessions selected");
                        }
                    }
                }
            }
        }

        return ordered.Count == 0 ? (null, "ids is required") : (ordered, null);
    }

    private static long SumFileBytes(IEnumerable<string> paths)
    {
        long total = 0;
        foreach (string path in paths)
        {
            try
            {
                total += new FileInfo(path).Length;
            }
            catch (IOException)
            {
                // 스트리밍 도중 파일이 사라져도 총량 추정이 실패하지 않게 무시한다.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return total;
    }

    private static string SelectedDownloadFileName(string? month, int sessionCount, string suffix)
    {
        string countPart = sessionCount.ToString(CultureInfo.InvariantCulture) + "sessions";
        if (!string.IsNullOrWhiteSpace(month) && _monthPattern.IsMatch(month.Trim()))
        {
            return "logkit-" + month.Trim() + "-selected-" + countPart + "." + suffix;
        }

        return "logkit-selected-" + countPart + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "." + suffix;
    }

    /// <summary>
    /// 프로젝트 열람 키면 요청 값을 무시하고 그 프로젝트로 고정한다(Program의 EffectiveProject와 같은 규칙).
    /// </summary>
    private static string? EffectiveProject(HttpContext context, string? requested)
    {
        return ApiKeyAuth.ReadScopeOf(context) ?? requested;
    }

    /// <summary>
    /// 월 요약에서 프로젝트 조건과 열람 권한을 모두 만족하는 세션 행만 모은다.
    /// 같은 세션 ID가 중복으로 등장하면 요약 최신 행 하나만 남기고, 시간순으로 정렬한다.
    /// </summary>
    private static List<SessionRow> ScopedRows(
        string month,
        string? project,
        bool excludeEditor,
        HttpContext context,
        CsvSessionStore store,
        SessionSummary summary)
    {
        return summary.GetMonthSessions(month)
            .Where(row => !excludeEditor || !row.IsEditor)
            .Where(row => SessionSummary.ProjectMatches(row, project))
            .Where(row => CsvSessionStore.IsValidSessionId(row.SessionId))
            .Where(row => Program.CanReadSession(context, summary, store, row.SessionId))
            .GroupBy(row => row.SessionId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(row => row.DateUtc, StringComparer.Ordinal)
            .ThenBy(row => row.SessionId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 세션의 원문 gzip 파트 경로를 파트 번호 오름차순으로 돌려준다. 파트가 없으면 구버전 단일 파일을 돌려준다.
    /// </summary>
    private static List<string> RawPartPaths(CsvSessionStore store, string sessionId)
    {
        if (!CsvSessionStore.IsValidSessionId(sessionId))
        {
            return new List<string>();
        }

        List<(int Part, string Path)> parts = new();
        string[] files;
        try
        {
            files = Directory.GetFiles(store.RawDirectory, sessionId + ".p*.jsonl.gz");
        }
        catch (DirectoryNotFoundException)
        {
            files = Array.Empty<string>();
        }

        foreach (string path in files)
        {
            string name = Path.GetFileName(path);
            int partStart = sessionId.Length + 2; // "{id}.p9876.jsonl.gz"
            int partEnd = name.Length - ".jsonl.gz".Length;
            if (partEnd <= partStart
                || !name.StartsWith(sessionId + ".p", StringComparison.Ordinal)
                || !int.TryParse(name.AsSpan(partStart, partEnd - partStart), out int part)
                || part < 0 || part > CsvSessionStore.MaxPartIndex)
            {
                continue;
            }

            parts.Add((part, path));
        }

        if (parts.Count > 0)
        {
            return parts.OrderBy(p => p.Part).ThenBy(p => p.Path, StringComparer.Ordinal)
                .Select(p => p.Path).ToList();
        }

        string legacy = store.RawFilePath(sessionId);
        return File.Exists(legacy) ? new List<string> { legacy } : new List<string>();
    }

    /// <summary>세션 통합 CSV의 첫 줄(헤더)만 읽는다. BOM은 읽지 않는다.</summary>
    private static string ReadSessionCsvHeader(string path)
    {
        using FileStream stream = StorageFile.OpenRead(path);
        using StreamReader reader = new(stream, _utf8NoBom, detectEncodingFromByteOrderMarks: true);
        string? line = reader.ReadLine();
        return string.IsNullOrWhiteSpace(line)
            ? "timestamp_utc,level,category,scene,message,data_json,stack_trace"
            : line.TrimEnd('\r');
    }

    /// <summary>
    /// 세션 통합 CSV에서 BOM+헤더 줄을 건너뛰고 본문 행만 복사하되, RFC 4180 인용 개행을 존중해
    /// 모든 실제 레코드 시작마다 session_id 열을 붙인다. 본문 행이 없는 세션은 아무것도 쓰지 않는다.
    /// </summary>
    private static async Task CopySessionCsvRowsAsync(
        string path,
        string sessionId,
        Stream output,
        CancellationToken cancellationToken)
    {
        FileStream input;
        try
        {
            input = StorageFile.OpenRead(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        await using (input)
        {
            int b;
            while ((b = input.ReadByte()) != -1)
            {
                if (b == '\n')
                {
                    break;
                }
            }

            if (input.Position >= input.Length)
            {
                return;
            }

            byte[] prefix = _utf8NoBom.GetBytes(CsvSessionStore.EscapeCsvField(sessionId) + ",");
            byte[] buffer = new byte[CopyBufferSize];
            bool inQuotes = false;
            bool atRowStart = true;
            bool wroteAny = false;

            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                int sliceStart = atRowStart ? -1 : 0;
                for (int i = 0; i < read; i++)
                {
                    byte ch = buffer[i];
                    if (atRowStart)
                    {
                        if (ch == (byte)'\r' || ch == (byte)'\n')
                        {
                            continue;
                        }

                        await output.WriteAsync(prefix, cancellationToken);
                        atRowStart = false;
                        wroteAny = true;
                        sliceStart = i;
                    }

                    if (ch == (byte)'"')
                    {
                        inQuotes = !inQuotes;
                    }
                    else if (ch == (byte)'\n' && !inQuotes)
                    {
                        await output.WriteAsync(buffer.AsMemory(sliceStart, i - sliceStart + 1), cancellationToken);
                        sliceStart = -1;
                        atRowStart = true;
                    }
                }

                if (sliceStart >= 0 && sliceStart < read)
                {
                    await output.WriteAsync(buffer.AsMemory(sliceStart, read - sliceStart), cancellationToken);
                }
            }

            if (wroteAny && !atRowStart)
            {
                await output.WriteAsync(_utf8NoBom.GetBytes(CsvCrlf), cancellationToken);
            }
        }
    }

    /// <summary>월과 프로젝트·에디터 제외 여부를 넣은 다운로드 파일명을 만든다. 파일명에 못 쓰는 문자는 밑줄로 바꾼다.</summary>
    private static string DownloadFileName(string month, string? project, bool excludeEditor, string suffix)
    {
        string projectPart = string.IsNullOrWhiteSpace(project)
            ? string.Empty
            : "-" + SanitizeFileNamePart(project);
        string editorPart = excludeEditor ? "-noeditor" : string.Empty;
        return "logkit-" + month + projectPart + editorPart + "." + suffix;
    }

    private static string SanitizeFileNamePart(string value)
    {
        char[] chars = value.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (!(char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                chars[i] = '_';
            }
        }

        string cleaned = new string(chars).Trim('.', '_', '-');
        return cleaned.Length == 0 ? "project" : cleaned;
    }

    /// <summary>본문을 쓰기 전에 오류 응답(JSON)을 보낸다.</summary>
    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string error)
    {
        if (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        await Results.Json(new { error }, statusCode: statusCode).ExecuteAsync(context);
    }
}
