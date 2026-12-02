using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogServer;

/// <summary>
/// 경로 단위로 세마포어를 나눠 주는 파일 잠금 헬퍼. 같은 파일을 쓰는 스레드만 직렬화한다.
/// path를 입력으로 사용하며 경로별 SemaphoreSlim을 정적 사전에 보관한다.
/// </summary>
internal static class FileLocks
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// 지정한 파일 경로 전용의 잠금 객체를 돌려준다.
    /// path를 키로 사용하며, 없으면 새로 만들어 _gates에 추가한다.
    /// </summary>
    public static SemaphoreSlim Get(string path)
    {
        return _gates.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
    }
}

public sealed class SessionOwnershipException : InvalidOperationException
{
    public string SessionId { get; }

    public SessionOwnershipException(string sessionId) : base($"Session ownership mismatch: {sessionId}") =>
        SessionId = sessionId;

    public SessionOwnershipException(string sessionId, string message) : base(message) => SessionId = sessionId;
}

/// <summary>월 삭제 중에는 집계기가 같은 요약을 갱신하지 못하도록 기존 월 파일 잠금을 사용한다.</summary>
public static class MonthSummaryRemoval
{
    public static (int Sessions, bool DeletedFile) Remove(SessionSummary summary, string month, Action<SessionRow> archive)
    {
        if (!Regex.IsMatch(month, @"\A[0-9]{4}-[0-9]{2}\z"))
            throw new ArgumentException("월 형식이 잘못되었습니다.", nameof(month));

        string directory = Path.GetFullPath(summary.SummaryDirectory);
        string target = Path.Combine(directory, month + ".csv");
        if (!File.Exists(target))
            return (0, false);

        string[] files = Directory.GetFiles(directory, "*.csv")
            .Where(path => Regex.IsMatch(Path.GetFileName(path), @"\A[0-9]{4}-[0-9]{2}\.csv\z"))
            .Order(StringComparer.Ordinal).ToArray();
        List<SemaphoreSlim> held = new();
        try
        {
            foreach (string file in files)
            {
                SemaphoreSlim gate = FileLocks.Get(file);
                gate.Wait();
                held.Add(gate);
            }
            if (!files.Contains(target, StringComparer.Ordinal) || !File.Exists(target))
                return (0, false);

            Dictionary<string, SessionRow> rows = summary.GetMonthSessions(month)
                .DistinctBy(row => row.SessionId).ToDictionary(row => row.SessionId, StringComparer.Ordinal);
            // 같은 ID가 다른 달에도 있으면 개별 삭제의 FindSession처럼 최신 행을 보관한다.
            foreach (string file in files.Where(path => string.CompareOrdinal(path, target) > 0))
            {
                foreach (SessionRow row in summary.GetMonthSessions(Path.GetFileNameWithoutExtension(file)).DistinctBy(row => row.SessionId))
                {
                    if (rows.ContainsKey(row.SessionId))
                        rows[row.SessionId] = row;
                }
            }

            HashSet<string> moved = new(StringComparer.Ordinal);
            try
            {
                foreach (SessionRow row in rows.Values)
                {
                    archive(row);
                    moved.Add(row.SessionId);
                }
            }
            finally
            {
                // 이동 도중 실패해도 성공한 세션만 활성 요약에서 제외한다.
                foreach (string file in files)
                {
                    if (moved.Count > 0 && (file != target || moved.Count != rows.Count))
                        RemoveRows(file, moved);
                }
            }
            File.Delete(target);
            return (moved.Count, true);
        }
        finally
        {
            foreach (SemaphoreSlim gate in held)
                gate.Release();
        }
    }

    private static void RemoveRows(string path, HashSet<string> removed)
    {
        if (!File.Exists(path))
            return;
        List<string[]> rows = CsvText.ParseRows(StorageFile.ReadText(path));
        if (rows.Count <= 1)
            return;
        string[] header = rows[0];
        if (rows.RemoveAll(row => row != header && row.Length > 0 && removed.Contains(row[0])) == 0)
            return;
        StringBuilder csv = new();
        foreach (string[] row in rows)
            csv.AppendJoin(',', row.Select(CsvSessionStore.EscapeCsvField)).Append("\r\n");
        StorageFile.WriteAtomicText(path, csv.ToString(), new UTF8Encoding(true));
    }
}

/// <summary>
/// 세션 원본 CSV와 raw gzip을 디스크에 기록하는 저장소.
/// sessionId와 로그 항목을 받아 data/sessions, data/raw 아래 파일을 교체 쓰며, 파일 단위 잠금으로 깨진 CSV를 막는다.
/// </summary>
public sealed class CsvSessionStore
{
    private const string SESSION_HEADER = "timestamp_utc,level,category,scene,message,data_json,stack_trace";
    private const string METRICS_HEADER = "metric_key,count,sum";
    private const string CRLF = "\r\n";
    private const int MAX_MESSAGE_CHARS = 2000;
    private const int MAX_STACK_CHARS = 8000;
    private const int MAX_DATA_CHARS = 4000;
    private const int MAX_SHORT_CHARS = 256;
    private const string TIMESTAMP_FORMAT = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>받을 수 있는 최대 파트 번호. 클라이언트가 5초마다 파트를 보내도 약 58일 분량이다.</summary>
    public const int MaxPartIndex = 999999;

    private static readonly Regex _safeSessionId = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.Compiled);
    private static readonly Regex _reservedSessionId = new(
        @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)|\.(?:metrics|p[0-9]{4,6})\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // ECMAScript의 \d는 파일명에 쓰는 ASCII 숫자와 일치한다.
    private const RegexOptions PART_OPTIONS = RegexOptions.Compiled | RegexOptions.ECMAScript;
    private static readonly Regex _partFilePattern = new(@"^" + FILE_BASE_CAPTURE + @"\.p(?<part>\d{4,6})\.csv\z", PART_OPTIONS);
    private static readonly Regex _rawPartFilePattern = new(@"^" + FILE_BASE_CAPTURE + @"\.p(?<part>\d{4,6})\.jsonl\.gz\z", PART_OPTIONS);
    private static readonly UTF8Encoding _utf8Bom = new(true);
    private static readonly UTF8Encoding _utf8NoBom = new(false);

    /// <summary>파일명에서 sessionId를 뽑는 정규식 공통 접두.</summary>
    private const string FILE_BASE_CAPTURE = "(?<id>[A-Za-z0-9][A-Za-z0-9._-]{0,63})";

    /// <summary>메타·지표 파일 직렬화에 쓰는 JSON 옵션.</summary>
    public static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    private readonly StorageOptions _options;

    /// <summary>
    /// 저장 경로 설정을 받아 저장소를 만든다.
    /// options의 DataPath를 사용하며 인스턴스 상태에 보관한다.
    /// </summary>
    public CsvSessionStore(StorageOptions options)
    {
        _options = options;
    }

    /// <summary>세션 CSV가 들어갈 디렉터리 경로.</summary>
    public string SessionsDirectory => Path.Combine(_options.DataPath, "sessions");

    /// <summary>raw gzip이 들어갈 디렉터리 경로.</summary>
    public string RawDirectory => Path.Combine(_options.DataPath, "raw");

    /// <summary>세션 CSV 파일의 전체 경로. 파트를 병합한 통합 파일이다.</summary>
    public string SessionCsvPath(string sessionId) => Path.Combine(SessionsDirectory, sessionId + ".csv");

    /// <summary>raw gzip 파일의 전체 경로. 구버전 단일 파일 호환용이다.</summary>
    public string RawFilePath(string sessionId) => Path.Combine(RawDirectory, sessionId + ".jsonl.gz");

    /// <summary>세션 메타 JSON 파일의 전체 경로.</summary>
    public string MetaPath(string sessionId) => Path.Combine(SessionsDirectory, sessionId + ".meta.json");

    /// <summary>세션 지표 CSV 파일의 전체 경로.</summary>
    public string MetricsCsvPath(string sessionId) => Path.Combine(SessionsDirectory, sessionId + ".metrics.csv");

    /// <summary>파트 번호 CSV의 전체 경로.</summary>
    public string PartCsvPath(string sessionId, int partIndex) => Path.Combine(SessionsDirectory, $"{sessionId}.p{partIndex:D4}.csv");

    /// <summary>파트 번호 raw gzip의 전체 경로.</summary>
    public string RawPartPath(string sessionId, int partIndex) => Path.Combine(RawDirectory, $"{sessionId}.p{partIndex:D4}.jsonl.gz");

    /// <summary>
    /// 파일명 목록을 파트 번호 오름차순으로 정렬해 돌려준다.
    /// 세션 ID 전체가 일치하는 파트 파일만 포함한다.
    /// </summary>
    private static List<(int Part, string Path)> SortPartFiles(string sessionId, IEnumerable<string> filePaths, Regex pattern)
    {
        List<(int Part, string Path)> parts = new();
        foreach (string filePath in filePaths)
        {
            Match match = pattern.Match(Path.GetFileName(filePath));
            if (match.Success && match.Groups["id"].Value.Equals(sessionId, StringComparison.Ordinal))
            {
                parts.Add((int.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture), filePath));
            }
        }

        parts.Sort((a, b) => a.Part.CompareTo(b.Part));
        return parts;
    }

    /// <summary>
    /// sessionId가 파일명으로 쓸 수 있는 형태인지 검사한다. path traversal과 제어문자 혼입을 막는다.
    /// sessionId를 입력으로 사용하며 통과하면 true를 반환한다.
    /// </summary>
    public static bool IsValidSessionId(string? sessionId)
    {
        return !string.IsNullOrEmpty(sessionId) && _safeSessionId.IsMatch(sessionId) && !_reservedSessionId.IsMatch(sessionId);
    }

    /// <summary>
    /// 세션 CSV가 디스크에 있는지 확인한다.
    /// sessionId를 입력으로 사용하며 있으면 true를 반환한다.
    /// </summary>
    public bool SessionExists(string sessionId) => File.Exists(SessionCsvPath(sessionId));

    /// <summary>
    /// 세션 CSV 전문을 읽어 들인다. 다른 스레드의 교체 쓰기와 충돌하지 않도록 공유 읽기로 연다.
    /// sessionId를 입력으로 사용하며 파일이 없으면 null을 반환한다.
    /// </summary>
    /// <summary>
    /// 통합 CSV를 문자열로 올리지 않고 한 행씩 읽어 로그 항목 목록으로 만든다. CSV가 없으면 null.
    /// </summary>
    public List<LogEntry>? ReadSessionEntries(string sessionId)
    {
        string path = SessionCsvPath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        using FileStream stream = StorageFile.OpenRead(path);
        using StreamReader reader = new(stream, System.Text.Encoding.UTF8);
        return SessionQuery.ParseEntries(reader);
    }

    /// <summary>
    /// 업로드 배치를 파트 파일로 저장한다. 통합 CSV는 다시 만들지 않는다(RebuildSession이 몰아서 한다).
    /// batch의 sessionId와 partIndex, entries, metrics와 수신 원문 rawBody를 사용하며, 세션 단위 잠금 안에서
    /// 메타 JSON, 파트 CSV, 지표 CSV, 파트 raw gzip을 기록한다. 같은 파트 재전송은 교체로 멱등 처리된다.
    /// </summary>
    public void SavePartFiles(UploadBatch batch, byte[]? rawBody, bool rawBodyIsGzip)
    {
        if (!IsValidSessionId(batch.SessionId))
        {
            throw new ArgumentException("세션 ID가 잘못되었습니다.", nameof(batch.SessionId));
        }

        if (batch.PartIndex < 0 || batch.PartIndex > MaxPartIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(batch.PartIndex));
        }

        // 세션 전체를 한 번에 직렬화하기 위해 메타 파일 경로를 세션 잠금으로 쓴다.
        SemaphoreSlim gate = FileLocks.Get(MetaPath(batch.SessionId));
        gate.Wait();
        try
        {
            SessionMeta? previous = ReadOwnerMeta(batch.SessionId);
            if (previous is null)
            {
                // Windows에서는 대소문자가 다른 이름도 같은 물리 파일을 덮어쓸 수 있다.
                StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (SessionFiles(batch.SessionId, comparison).Count > 0)
                {
                    throw new SessionOwnershipException(batch.SessionId);
                }
            }
            else if (!string.Equals(previous.Project ?? "", batch.Project ?? "", StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(previous.SessionId) && !previous.SessionId.Equals(batch.SessionId, StringComparison.Ordinal)))
            {
                throw new SessionOwnershipException(batch.SessionId);
            }

            WriteMetaFile(batch, previous);
            WritePartCsv(batch);
            WriteMetricsCsv(batch);
            WriteRawPart(batch, rawBody, rawBodyIsGzip);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 저장된 파트 CSV를 번호순으로 이어 붙여 통합 세션 CSV를 다시 만든다. 세션 단위 잠금 안에서 수행한다.
    /// 파트를 여러 개 저장한 뒤 한 번만 부르면 된다.
    /// </summary>
    public void RebuildSession(string sessionId)
    {
        if (!IsValidSessionId(sessionId))
        {
            throw new ArgumentException("세션 ID가 잘못되었습니다.", nameof(sessionId));
        }

        SemaphoreSlim gate = FileLocks.Get(MetaPath(sessionId));
        gate.Wait();
        try
        {
            RebuildMergedCsv(sessionId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 세션 헤더 정보를 메타 JSON으로 교체 기록한다.
    /// 파트가 여러 번 나눠 오므로 종료 시각은 가장 늦은 값, 정상 종료·잘림 여부는 한 파트라도 true면 true로 합친다.
    /// </summary>
    private void WriteMetaFile(UploadBatch batch, SessionMeta? previous)
    {
        string endedAtUtc = batch.EndedAtUtc;
        if (previous is not null && string.CompareOrdinal(previous.EndedAtUtc, endedAtUtc) > 0)
        {
            endedAtUtc = previous.EndedAtUtc;
        }

        SessionMeta meta = new SessionMeta
        {
            SessionId = batch.SessionId,
            Project = batch.Project ?? string.Empty,
            StartedAtUtc = batch.StartedAtUtc,
            EndedAtUtc = endedAtUtc,
            AppVersion = batch.AppVersion,
            UnityVersion = batch.UnityVersion,
            IsEditor = batch.IsEditor,
            Platform = batch.Platform,
            EndedCleanly = batch.EndedCleanly || (previous?.EndedCleanly ?? false),
            Truncated = batch.Truncated || (previous?.Truncated ?? false),
        };
        StorageFile.WriteAtomicText(MetaPath(batch.SessionId), JsonSerializer.Serialize(meta, JsonWeb), _utf8NoBom);
    }

    /// <summary>파트 항목을 헤더 없는 CSV 행들로 교체 기록한다. 통합 CSV의 행 형식과 같다.</summary>
    private void WritePartCsv(UploadBatch batch)
    {
        StringBuilder builder = new StringBuilder();
        foreach (LogEntry entry in batch.Entries ?? System.Array.Empty<LogEntry>())
        {
            builder.Append(BuildEntryRow(entry)).Append(CRLF);
        }

        StorageFile.WriteAtomicText(PartCsvPath(batch.SessionId, batch.PartIndex), builder.ToString(), _utf8Bom);
    }

    /// <summary>세션 지표를 CSV로 교체 기록한다. 샘플이 비어 있으면 기존 지표 파일을 유지한다.</summary>
    private void WriteMetricsCsv(UploadBatch batch)
    {
        MetricSample[] metrics = batch.Metrics ?? System.Array.Empty<MetricSample>();
        if (metrics.Length == 0)
        {
            return;
        }

        StringBuilder builder = new StringBuilder();
        builder.Append(METRICS_HEADER).Append(CRLF);
        foreach (MetricSample sample in metrics)
        {
            builder.Append(EscapeCsvField(sample.Key ?? string.Empty)).Append(',');
            builder.Append(sample.Count.ToString(CultureInfo.InvariantCulture)).Append(',');
            builder.Append(sample.Sum.ToString("R", CultureInfo.InvariantCulture)).Append(CRLF);
        }

        StorageFile.WriteAtomicText(MetricsCsvPath(batch.SessionId), builder.ToString(), _utf8Bom);
    }

    /// <summary>수신 원문을 파트 번호 raw gzip으로 교체 기록한다. KeepRawJsonl이 false면 아무것도 하지 않는다.</summary>
    private void WriteRawPart(UploadBatch batch, byte[]? rawBody, bool rawBodyIsGzip)
    {
        if (!_options.KeepRawJsonl || rawBody is null)
        {
            return;
        }

        byte[] compressed = rawBodyIsGzip ? rawBody : GzipCompress(rawBody);
        StorageFile.WriteAtomicBytes(RawPartPath(batch.SessionId, batch.PartIndex), compressed);
    }

    /// <summary>파트 CSV를 번호순으로 이어 붙여 통합 세션 CSV를 교체 기록한다.</summary>
    private void RebuildMergedCsv(string sessionId)
    {
        string path = SessionCsvPath(sessionId);
        string temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        bool ownsTemp = false;
        try
        {
            using (FileStream merged = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                merged.Write(_utf8Bom.Preamble);
                merged.Write(Encoding.UTF8.GetBytes(SESSION_HEADER + CRLF));
                Span<byte> prefix = stackalloc byte[3];
                foreach ((int _, string partFile) in SortPartFiles(sessionId,
                    GetFilesIfPresent(SessionsDirectory, sessionId + ".p*.csv"), _partFilePattern))
                {
                    using FileStream part = StorageFile.OpenRead(partFile);
                    int read = part.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
                    if (!prefix[..read].SequenceEqual(_utf8Bom.Preamble))
                        merged.Write(prefix[..read]);
                    part.CopyTo(merged, 64 * 1024);
                }
            }

            try
            {
                File.Move(temp, path, overwrite: true);
                ownsTemp = false;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException
                || (ex is IOException && (ex.HResult & 0xffff) is 32 or 33)))
            {
                // 다운로드 중인 파일은 삭제 공유 핸들을 지원하는 교체 경로를 쓴다.
                StorageFile.WriteAtomicBytes(path, File.ReadAllBytes(temp));
            }
        }
        finally
        {
            if (ownsTemp)
                File.Delete(temp);
        }
    }

    private SessionMeta? ReadOwnerMeta(string sessionId)
    {
        try
        {
            return JsonSerializer.Deserialize<SessionMeta>(StorageFile.ReadText(MetaPath(sessionId)), JsonWeb)
                ?? throw new SessionOwnershipException(sessionId);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { throw new SessionOwnershipException(sessionId); }
    }

    /// <summary>
    /// 세션 메타 JSON을 읽어 들인다.
    /// sessionId를 입력으로 사용하며 파일이 없거나 파싱에 실패하면 null을 반환한다.
    /// </summary>
    public SessionMeta? ReadMeta(string sessionId)
    {
        try
        {
            return ReadOwnerMeta(sessionId);
        }
        catch (Exception ex) when (ex is SessionOwnershipException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 세션 지표 CSV를 읽어 샘플 목록으로 돌려준다.
    /// sessionId를 입력으로 사용하며 파일이 없으면 빈 목록을 반환한다.
    /// </summary>
    public List<MetricSample> ReadMetrics(string sessionId)
    {
        string path = MetricsCsvPath(sessionId);
        List<MetricSample> metrics = new();
        if (!File.Exists(path))
        {
            return metrics;
        }

        List<string[]> rows = CsvText.ParseRows(StorageFile.ReadText(path));
        for (int i = 1; i < rows.Count; i++)
        {
            string[] cells = rows[i];
            if (cells.Length < 3)
            {
                continue;
            }

            metrics.Add(new MetricSample
            {
                Key = cells[0],
                Count = long.TryParse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long count) ? count : 0,
                Sum = MetricMath.ParseSum(cells[2]),
            });
        }

        return metrics;
    }

    /// <summary>
    /// 세션 raw gzip을 파트 번호순으로 이어 붙여 돌려준다(다중 멤버 gzip).
    /// sessionId를 입력으로 사용하며 파트가 없으면 구버전 단일 파일을, 그것도 없으면 null을 반환한다.
    /// </summary>
    public byte[]? ReadRawMerged(string sessionId)
    {
        if (!IsValidSessionId(sessionId))
        {
            return null;
        }

        List<(int Part, string Path)> rawParts = SortPartFiles(sessionId,
            GetFilesIfPresent(RawDirectory, sessionId + ".p*.jsonl.gz"), _rawPartFilePattern);

        if (rawParts.Count == 0)
        {
            string name = Path.GetFileName(RawFilePath(sessionId));
            string? legacyPath = GetFilesIfPresent(RawDirectory, name)
                .FirstOrDefault(p => Path.GetFileName(p).Equals(name, StringComparison.Ordinal));
            return legacyPath is null ? null : StorageFile.ReadBytes(legacyPath);
        }

        using MemoryStream merged = new();
        foreach ((int _, string partFile) in rawParts)
        {
            using FileStream part = StorageFile.OpenRead(partFile);
            part.CopyTo(merged);
        }

        return merged.ToArray();
    }

    /// <summary>
    /// 세션 파일 경로 목록. sessions 아래(통합·메타·지표·파트 CSV)와 raw 아래(단일·파트 gzip)를 (하위 폴더 이름, 경로)로 돌려준다.
    /// </summary>
    private List<(string Folder, string Path)> SessionFiles(string sessionId, StringComparison comparison = StringComparison.Ordinal)
    {
        List<(string Folder, string Path)> files = new();
        if (!IsValidSessionId(sessionId))
        {
            return files;
        }

        foreach (string path in GetFilesIfPresent(SessionsDirectory, sessionId + ".*"))
        {
            string name = Path.GetFileName(path);
            Match part = _partFilePattern.Match(name);
            if (name.Equals(sessionId + ".meta.json", comparison) || name.Equals(sessionId + ".metrics.csv", comparison)
                || name.Equals(sessionId + ".csv", comparison) || (part.Success && part.Groups["id"].Value.Equals(sessionId, comparison)))
            {
                files.Add(("sessions", path));
            }
        }

        foreach (string path in GetFilesIfPresent(RawDirectory, sessionId + ".*"))
        {
            string name = Path.GetFileName(path);
            Match part = _rawPartFilePattern.Match(name);
            if (name.Equals(sessionId + ".jsonl.gz", comparison) || (part.Success && part.Groups["id"].Value.Equals(sessionId, comparison)))
            {
                files.Add(("raw", path));
            }
        }

        return files;
    }

    private static string[] GetFilesIfPresent(string directory, string pattern)
    {
        try
        {
            return Directory.GetFiles(directory, pattern);
        }
        catch (DirectoryNotFoundException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>세션 파일(sessions·raw)이 하나라도 있으면 true.</summary>
    public bool HasSessionFiles(string sessionId) => SessionFiles(sessionId).Count > 0;

    /// <summary>
    /// 세션의 sessions 폴더 파일(통합 CSV·메타·지표·파트)을 바로 지운다. 휴지통을 거치지 않으므로 분석 서버의 사본 정리에만 쓴다.
    /// sessionId를 입력으로 사용하며 지운 파일 수를 반환한다.
    /// </summary>
    public int DeleteSessionFiles(string sessionId)
    {
        SemaphoreSlim gate = FileLocks.Get(MetaPath(sessionId));
        gate.Wait();
        try
        {
            int deleted = 0;
            foreach ((string folder, string path) in SessionFiles(sessionId))
            {
                if (folder == "sessions" && File.Exists(path))
                {
                    File.Delete(path);
                    deleted++;
                }
            }

            return deleted;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 통합 CSV가 있는 모든 세션의 마지막 변경 시각(UTC)을 한 번에 구한다.
    /// sessions 폴더를 한 번만 훑어 통합 CSV·메타·지표·파트 파일 중 가장 늦은 수정 시각을 세션별로 모은다.
    /// 세션마다 폴더를 다시 훑으면 세션 수만큼 느려지므로, 목록을 만들 때는 이 메서드를 쓴다.
    /// </summary>
    public Dictionary<string, DateTime> ListSessionChanges()
    {
        Dictionary<string, DateTime> latest = new(StringComparer.Ordinal);
        if (!Directory.Exists(SessionsDirectory))
        {
            return latest;
        }

        HashSet<string> withCsv = new(StringComparer.Ordinal);
        Dictionary<string, DateTime> touched = new(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(SessionsDirectory))
        {
            string file = Path.GetFileName(path);
            string id;
            if (file.EndsWith(".metrics.csv", StringComparison.Ordinal))
            {
                id = file[..^".metrics.csv".Length];
            }
            else if (file.EndsWith(".meta.json", StringComparison.Ordinal))
            {
                id = file[..^".meta.json".Length];
            }
            else if (_partFilePattern.Match(file) is { Success: true } part)
            {
                id = part.Groups["id"].Value;
            }
            else if (file.EndsWith(".csv", StringComparison.Ordinal))
            {
                id = file[..^".csv".Length];
            }
            else
            {
                continue;
            }

            if (!IsValidSessionId(id))
            {
                continue;
            }

            if (file.Equals(id + ".csv", StringComparison.Ordinal))
            {
                withCsv.Add(id);
            }

            DateTime written = File.GetLastWriteTimeUtc(path);
            if (!touched.TryGetValue(id, out DateTime known) || written > known)
            {
                touched[id] = written;
            }
        }

        foreach (string id in withCsv)
        {
            latest[id] = touched[id];
        }

        return latest;
    }

    /// <summary>
    /// 세션 파일을 targetRoot/sessions, targetRoot/raw 아래로 옮긴다(휴지통). 세션 잠금 안에서 옮기며 옮긴 파일 수를 반환한다.
    /// </summary>
    public int MoveSessionFiles(string sessionId, string targetRoot)
    {
        SemaphoreSlim gate = FileLocks.Get(MetaPath(sessionId));
        gate.Wait();
        try
        {
            int moved = 0;
            foreach ((string folder, string path) in SessionFiles(sessionId))
            {
                string target = Path.Combine(targetRoot, folder, Path.GetFileName(path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (Path.GetFileName(path).Equals(sessionId + ".meta.json", StringComparison.Ordinal))
                {
                    // 메타 경로가 곧 세션 잠금이라 잠금 없이 옮긴다(재진입 시 교착)
                    File.Move(path, target, overwrite: true);
                }
                else
                {
                    MoveLocked(path, target);
                }

                moved++;
            }

            return moved;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// sourceRoot/sessions, sourceRoot/raw 아래 세션 파일을 제자리로 돌린다(휴지통 복원).
    /// 같은 세션 파일이 이미 있으면(삭제 뒤 다시 업로드됨) 아무것도 옮기지 않고 false를 반환한다.
    /// </summary>
    public bool RestoreSessionFiles(string sessionId, string sourceRoot)
    {
        SemaphoreSlim gate = FileLocks.Get(MetaPath(sessionId));
        gate.Wait();
        try
        {
            if (SessionFiles(sessionId, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal).Count > 0)
            {
                return false;
            }

            foreach ((string folder, string directory) in new[] { ("sessions", SessionsDirectory), ("raw", RawDirectory) })
            {
                string source = Path.Combine(sourceRoot, folder);
                if (!Directory.Exists(source))
                {
                    continue;
                }

                Directory.CreateDirectory(directory);
                foreach (string file in Directory.GetFiles(source))
                {
                    File.Move(file, Path.Combine(directory, Path.GetFileName(file)));
                }
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private static void MoveLocked(string path, string target)
    {
        SemaphoreSlim gate = FileLocks.Get(path);
        gate.Wait();
        try
        {
            File.Move(path, target, overwrite: true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 로그 항목 하나를 통합 CSV 한 행 문자열로 바꾼다.
    /// entry를 입력으로 사용하며 타임스탬프 포매팅과 길이 절단, CSV 이스케이프가 적용된 행을 반환한다.
    /// </summary>
    public static string BuildEntryRow(LogEntry entry)
    {
        StringBuilder builder = new StringBuilder();
        builder.Append(EscapeCsvField(FormatTimestamp(entry.TimestampUtc))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.Level, MAX_SHORT_CHARS))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.Category, MAX_SHORT_CHARS))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.Scene, MAX_SHORT_CHARS))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.Message, MAX_MESSAGE_CHARS))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.DataJson, MAX_DATA_CHARS))).Append(',');
        builder.Append(EscapeCsvField(NormalizeField(entry.StackTrace, MAX_STACK_CHARS)));
        return builder.ToString();
    }

    /// <summary>
    /// data 아래 sessions, summary, raw 디렉터리를 없으면 만든다.
    /// 입력값은 없으며 파일 시스템에 디렉터리를 추가로 반영한다.
    /// </summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(SessionsDirectory);
        Directory.CreateDirectory(Path.Combine(_options.DataPath, "summary"));
        Directory.CreateDirectory(RawDirectory);
    }

    /// <summary>
    /// RawRetentionDays를 넘긴 raw gzip 파일을 삭제한다.
    /// options.RawRetentionDays를 기준 삼아 data/raw의 마지막 수정 시각이 지난 파일을 지우고 삭제 개수를 반환한다.
    /// </summary>
    public int DeleteExpiredRawFiles()
    {
        if (_options.RawRetentionDays <= 0 || !Directory.Exists(RawDirectory))
        {
            return 0;
        }

        DateTime deadline = DateTime.UtcNow.AddDays(-_options.RawRetentionDays);
        int deleted = 0;
        foreach (string file in Directory.GetFiles(RawDirectory, "*.gz"))
        {
            if (File.GetLastWriteTimeUtc(file) >= deadline)
            {
                continue;
            }

            string name = Path.GetFileName(file);
            Match part = _rawPartFilePattern.Match(name);
            string id = part.Success ? part.Groups["id"].Value : Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(name));
            SemaphoreSlim gate = FileLocks.Get(MetaPath(id));
            gate.Wait();
            try
            {
                // 스캔 후 업로드나 복원이 같은 이름의 파일을 교체했을 수 있다.
                if (File.Exists(file) && File.GetLastWriteTimeUtc(file) < deadline)
                {
                    File.Delete(file);
                    deleted++;
                }
            }
            catch (IOException ex)
            {
                Console.WriteLine($"raw delete failed: {file} ({ex.Message})");
            }
            finally
            {
                gate.Release();
            }
        }

        return deleted;
    }

    /// <summary>
    /// RFC 4180 규칙으로 CSV 필드를 감싼다. 쉼표·따옴표·개행이 있으면 쌍따옴표로 감추고 내부 따옴표는 두 번 쓴다.
    /// value를 입력으로 사용하며 이스케이프된 문자열을 반환한다.
    /// </summary>
    public static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '@' or '\t' or '\r'
            || (value[0] == '-' && (value.Length == 1 || (!char.IsAsciiDigit(value[1]) && value[1] != '.'))))
        {
            value = "'" + value;
        }

        bool needsQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!needsQuote)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// CR, CRLF 개행을 LF로 통일한다.
    /// value를 입력으로 사용하며 개행이 정규화된 문자열을 반환한다.
    /// </summary>
    public static string NormalizeNewlines(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// 필드의 개행을 통일하고 maxChars를 넘는 뒤쪽을 버린다.
    /// value와 maxChars를 사용하며 절단된 문자열을 반환한다.
    /// </summary>
    private static string NormalizeField(string? value, int maxChars)
    {
        string normalized = NormalizeNewlines(value);
        if (normalized.Length > maxChars)
            normalized = normalized[..maxChars];
        // 첫 CR이 LF로 바뀌어도 CSV 수식 방지 처리를 유지한다.
        return value?.StartsWith('\r') == true ? "'" + normalized : normalized;
    }

    /// <summary>
    /// ISO 8601 시각 문자열을 Excel에서 인식하기 좋은 yyyy-MM-dd HH:mm:ss.fff로 바꾼다.
    /// timestamp를 입력으로 사용하며 파싱 실패 시 원문 문자열을 그대로 반환한다.
    /// </summary>
    private static string FormatTimestamp(string? timestamp)
    {
        if (TryParseUtc(timestamp, out DateTime value))
        {
            return value.ToString(TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        }

        return NormalizeNewlines(timestamp).Trim();
    }

    /// <summary>
    /// ISO 8601 문자열을 UTC DateTime으로 해석한다.
    /// text를 입력으로 사용하며 성공 여부와 해석 결과를 반환한다.
    /// </summary>
    public static bool TryParseUtc(string? text, out DateTime value)
    {
        return DateTime.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out value);
    }

    /// <summary>
    /// 바이트 배열을 gzip으로 압축한다.
    /// raw를 입력으로 사용하며 압축된 바이트 배열을 반환한다.
    /// </summary>
    private static byte[] GzipCompress(byte[] raw)
    {
        using MemoryStream buffer = new();
        using (GZipStream gzip = new(buffer, CompressionLevel.Optimal, true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return buffer.ToArray();
    }
}
