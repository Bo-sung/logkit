using System.Text.Json;

namespace LogServer;

/// <summary>
/// 업로드 수신함. 요청 본문을 검사 없이 data/inbox에 파일로 받아만 두고 즉시 응답하게 한다.
/// 파일 이름은 수신 시각 틱과 순번이라 이름순이 곧 도착순이며, 처리는 InboxProcessor가 나중에 몰아서 한다.
/// 서버가 처리 전에 꺼져도 수신함 파일이 남아 다음 기동에 이어서 처리된다.
/// </summary>
public sealed class UploadInbox
{
    private const string GZIP_EXTENSION = ".json.gz";
    private const string JSON_EXTENSION = ".json";
    private const string PROJECT_SEPARATOR = "~";

    private readonly ServerOptions _options;
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly object _capacityGate = new();
    private long _reservedBytes;
    private long _sequence;

    public UploadInbox(ServerOptions options)
    {
        _options = options;
    }

    /// <summary>처리 대기 파일이 들어가는 디렉터리.</summary>
    public string InboxDirectory => Path.Combine(_options.DataPath, "inbox");

    /// <summary>처리할 수 없었던 파일(깨진 gzip·JSON, 잘못된 sessionId 등)을 옮겨 두는 디렉터리.</summary>
    public string FailedDirectory => Path.Combine(InboxDirectory, "failed");

    /// <summary>
    /// 수신 본문을 수신함에 저장하고 처리기를 깨운다.
    /// 본문, gzip 여부, 프로젝트 이름(빈 값이면 없음)을 사용한다. 프로젝트는 파일 이름 뒤에 "~이름"으로 남긴다.
    /// 임시 이름으로 다 쓴 뒤 이름을 바꿔 처리기가 덜 쓴 파일을 읽지 않게 한다.
    /// </summary>
    public async Task SaveAsync(byte[] body, bool isGzip, string project, CancellationToken cancellationToken)
    {
        if (!await TrySaveAsync(body, isGzip, project, cancellationToken))
            throw new IOException("수신함 용량 상한을 초과했습니다.");
    }

    internal async Task<bool> TrySaveAsync(byte[] body, bool isGzip, string project, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(InboxDirectory);
        long sequence = Interlocked.Increment(ref _sequence);
        string label = string.IsNullOrEmpty(project) ? string.Empty : PROJECT_SEPARATOR + project;
        string name = $"{DateTime.UtcNow.Ticks:D19}_{sequence:D10}{label}" + (isGzip ? GZIP_EXTENSION : JSON_EXTENSION);
        string path = Path.Combine(InboxDirectory, name);
        string tempPath = Path.Combine(InboxDirectory, $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        lock (_capacityGate)
        {
            if (_options.MaxInboxBytes > 0 && _options.MaxInboxBytes - GetTotalBytes() - _reservedBytes < body.LongLength)
                return false;
            _reservedBytes += body.LongLength;
        }

        bool ownsTemp = false;
        try
        {
            using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                ownsTemp = true;
                await stream.WriteAsync(body.AsMemory(), cancellationToken);
            }
            lock (_capacityGate)
            {
                File.Move(tempPath, path);
                _reservedBytes -= body.LongLength;
                ownsTemp = false;
            }
        }
        catch
        {
            lock (_capacityGate)
                _reservedBytes -= body.LongLength;
            throw;
        }
        finally
        {
            if (ownsTemp)
                File.Delete(tempPath);
        }
        _arrived.Release();
        return true;
    }

    /// <summary>
    /// 새 파일이 들어오거나 최대 대기 시간이 지날 때까지 기다린다.
    /// 쌓인 신호는 한 번에 비워 처리 한 바퀴에 한 번만 깨어나게 한다.
    /// </summary>
    public async Task WaitForArrivalAsync(TimeSpan maxWait, CancellationToken cancellationToken)
    {
        await _arrived.WaitAsync(maxWait, cancellationToken);
        while (_arrived.CurrentCount > 0 && _arrived.Wait(0))
        {
        }
    }

    /// <summary>
    /// 처리 대기 파일을 도착순으로 최대 limit개 돌려준다. 쓰는 중인 임시 파일은 제외한다.
    /// </summary>
    public List<string> ListPending(int limit) =>
        PendingFiles().OrderBy(path => path, StringComparer.Ordinal).Take(limit).ToList();

    /// <summary>수신함에 남은 처리 대기 파일 수.</summary>
    public int CountPending() => PendingFiles().Count();

    /// <summary>처리 대기 중인 JSON 및 gzip 파일의 총 바이트 수.</summary>
    public long GetTotalBytes()
    {
        if (!Directory.Exists(InboxDirectory))
            return 0;
        long total = 0;
        foreach (FileInfo file in new DirectoryInfo(InboxDirectory).EnumerateFiles())
        {
            if (!IsPendingFile(file.Name))
                continue;
            try { total += file.Length; }
            catch (FileNotFoundException) { } // 처리기가 이미 삭제하거나 격리했다.
        }
        return total;
    }

    /// <summary>최종 수정 시각부터 maxAge 이상 지난 수신함 임시 파일을 지운다.</summary>
    public int DeleteStaleTempFiles(TimeSpan maxAge)
    {
        if (!Directory.Exists(InboxDirectory))
            return 0;

        DateTime cutoff = DateTime.UtcNow - maxAge;
        int deleted = 0;
        foreach (FileInfo file in new DirectoryInfo(InboxDirectory).EnumerateFiles("*.tmp"))
        {
            if (file.LastWriteTimeUtc <= cutoff)
            {
                try
                {
                    file.Delete();
                    deleted++;
                }
                catch (IOException ex)
                {
                    Console.WriteLine($"수신함 임시 파일 삭제 실패: {file.Name} ({ex.Message})");
                }
            }
        }
        return deleted;
    }

    private IEnumerable<string> PendingFiles() =>
        Directory.Exists(InboxDirectory)
            ? Directory.EnumerateFiles(InboxDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(IsPendingFile)
            : Enumerable.Empty<string>();

    private static bool IsPendingFile(string path) =>
        path.EndsWith(JSON_EXTENSION, StringComparison.Ordinal) || IsGzipFile(path);

    /// <summary>
    /// 수신함 파일 이름에서 프로젝트 라벨을 꺼낸다. 라벨이 없는 예전 파일이면 빈 문자열이다.
    /// path를 입력으로 사용하며 파일을 읽지 않는다.
    /// </summary>
    public static string ProjectOf(string path)
    {
        string name = Path.GetFileName(path);
        name = name.EndsWith(GZIP_EXTENSION, StringComparison.Ordinal)
            ? name[..^GZIP_EXTENSION.Length]
            : name[..^JSON_EXTENSION.Length];
        int separator = name.IndexOf(PROJECT_SEPARATOR, StringComparison.Ordinal);
        return separator < 0 ? string.Empty : name[(separator + PROJECT_SEPARATOR.Length)..];
    }

    /// <summary>수신함 파일이 gzip 본문인지 확인한다.</summary>
    public static bool IsGzipFile(string path) => path.EndsWith(GZIP_EXTENSION, StringComparison.Ordinal);

    /// <summary>처리할 수 없는 파일을 failed 디렉터리로 옮기고 이전 격리본도 보존한다.</summary>
    public void MoveToFailed(string path)
    {
        Directory.CreateDirectory(FailedDirectory);
        string destination = Path.Combine(FailedDirectory, Path.GetFileName(path));
        try
        {
            File.Move(path, destination);
        }
        catch (IOException) when (File.Exists(destination))
        {
            File.Move(path, $"{destination}.{Guid.NewGuid():N}");
        }
    }
}

/// <summary>
/// 수신함을 몰아서 처리하는 백그라운드 작업자.
/// 한 바퀴마다 쌓인 파일을 도착순으로 꺼내 파트 파일만 저장하고, 끝나면 이번에 건드린 세션마다
/// 통합 CSV와 월 요약을 한 번씩만 다시 만든다. 5초마다 작은 파트가 들어와도 재구성 비용이 파트 수만큼 늘지 않는다.
/// 작업자는 하나뿐이라 같은 세션의 파트가 도착순으로 처리되고, 같은 파트 재전송은 나중 것이 이긴다.
/// </summary>
public sealed class InboxProcessor : BackgroundService
{
    /// <summary>한 바퀴에 처리할 최대 파일 수. 밀려 있어도 이만큼마다 재구성해 대시보드가 너무 오래 멈춰 보이지 않게 한다.</summary>
    private const int MAX_FILES_PER_ROUND = 500;
    private const int MAX_IO_RETRIES = 3;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly UploadInbox _inbox;
    private readonly CsvSessionStore _store;
    private readonly ServerOptions _options;
    private readonly ILogger<InboxProcessor> _logger;
    private readonly Action<string> _rebuild;
    private readonly Func<string, UploadSummary?> _upsert;
    private readonly Dictionary<string, int> _ioFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Session, string? Project)> _rejected = new(StringComparer.Ordinal);

    public InboxProcessor(UploadInbox inbox, CsvSessionStore store, SessionSummary summary, ServerOptions options, ILogger<InboxProcessor> logger)
        : this(inbox, store, summary, options, logger, store.RebuildSession, id => summary.UpsertSession(id, store))
    {
    }

    internal InboxProcessor(
        UploadInbox inbox,
        CsvSessionStore store,
        SessionSummary summary,
        ServerOptions options,
        ILogger<InboxProcessor> logger,
        Action<string> rebuild,
        Func<string, UploadSummary?> upsert)
    {
        _inbox = inbox;
        _store = store;
        _options = options;
        _logger = logger;
        _rebuild = rebuild;
        _upsert = upsert;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(0.1, _options.InboxProcessIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 밀린 파일이 남아 있으면 쉬지 않고 다음 바퀴를 돈다.
                int processed = ProcessRound();
                if (processed >= MAX_FILES_PER_ROUND)
                {
                    continue;
                }

                if (_inbox.CountPending() > 0)
                {
                    await _inbox.WaitForArrivalAsync(interval, stoppingToken);
                    continue;
                }

                await _inbox.WaitForArrivalAsync(Timeout.InfiniteTimeSpan, stoppingToken);
                // 신호 직후 잠시 기다려 그 사이 도착한 파일까지 한 바퀴에 묶는다.
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // 남은 파일은 다음 바퀴에 다시 처리한다. 파트 저장은 교체 방식이라 다시 처리해도 결과가 같다.
                _logger.LogError(exception, "수신함 처리 중 오류");
                try
                {
                    await Task.Delay(interval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 수신함에서 처리를 마쳐 삭제하거나 격리한 파일 수를 반환한다.
    /// </summary>
    internal int ProcessRound()
    {
        HashSet<string> blockedSessions = new(StringComparer.Ordinal);
        HashSet<string> unreadableProjects = new(StringComparer.Ordinal);
        foreach (string[] files in _inbox.ListPending(int.MaxValue).Chunk(MAX_FILES_PER_ROUND))
        {
            Dictionary<string, List<(string Path, int Entries)>> saved = new(StringComparer.Ordinal);
            int completed = 0;
            foreach (string path in files)
            {
                if (_rejected.TryGetValue(path, out var barrier))
                {
                    if (TryQuarantine(path))
                        completed++;
                    else if (barrier.Session is not null)
                        blockedSessions.Add(barrier.Session);
                    else if (barrier.Project is not null)
                        unreadableProjects.Add(barrier.Project);
                    continue;
                }

                UploadBatch? batch = null;
                try
                {
                    batch = LoadBatch(path, out byte[] body);
                    if (blockedSessions.Contains(batch.SessionId) || unreadableProjects.Contains(batch.Project))
                        continue;

                    _store.SavePartFiles(batch, body, UploadInbox.IsGzipFile(path));
                    _ioFailures.Remove(path);
                    if (!saved.TryGetValue(batch.SessionId, out var parts))
                    {
                        parts = new();
                        saved.Add(batch.SessionId, parts);
                    }
                    parts.Add((path, batch.Entries?.Length ?? 0));
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or SessionOwnershipException)
                {
                    _logger.LogWarning(ex, "수신함 파일 거부 {File}", path);
                    _rejected[path] = default;
                    if (TryQuarantine(path))
                        completed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    int failures = _ioFailures.GetValueOrDefault(path) + 1;
                    _ioFailures[path] = failures;
                    _logger.LogWarning(ex, "수신함 파일 입출력 실패 {File}, 시도 {Attempt}", path, failures);
                    string? unreadableProject = batch is null ? UploadInbox.ProjectOf(path) : null;
                    if (failures > MAX_IO_RETRIES)
                    {
                        _rejected[path] = (batch?.SessionId, unreadableProject);
                        if (TryQuarantine(path))
                        {
                            completed++;
                            continue;
                        }
                    }

                    if (batch is not null)
                    {
                        blockedSessions.Add(batch.SessionId);
                    }
                    else if (unreadableProject is not null)
                    {
                        // 수신함 이름에는 세션 ID가 없다. 읽거나 격리할 때까지 프로젝트의 순서를 보존한다.
                        unreadableProjects.Add(unreadableProject);
                    }
                }
                catch (Exception ex) when (batch is not null)
                {
                    _logger.LogError(ex, "세션 파트 저장 실패 {SessionId}, 파일 {File}", batch.SessionId, path);
                    blockedSessions.Add(batch.SessionId);
                }
            }

            foreach (var (sessionId, parts) in saved)
            {
                if (blockedSessions.Contains(sessionId))
                    continue;
                int deleted = CommitSession(sessionId, parts);
                completed += deleted;
                if (deleted < parts.Count)
                    blockedSessions.Add(sessionId);
            }

            // 앞 묶음 전체가 보류되면 뒤쪽 세션에도 이번 바퀴에 처리 기회를 준다.
            if (completed > 0)
                return completed;
        }

        return 0;
    }

    private int CommitSession(string sessionId, List<(string Path, int Entries)> parts)
    {
        int deleted = 0;
        try
        {
            _rebuild(sessionId);
            UploadSummary? info = _upsert(sessionId);
            if (info is null)
            {
                _logger.LogWarning("세션 요약 누락 {SessionId}", sessionId);
                return 0;
            }

            long entries = 0;
            foreach ((string path, int entryCount) in parts)
            {
                File.Delete(path);
                deleted++;
                entries += entryCount;
            }
            Console.WriteLine($"processed session={sessionId} parts={deleted} entries={entries} total={info.Total} month={info.Month} endedCleanly={info.EndedCleanly}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "세션 커밋 실패 {SessionId}, 남은 파일 {Pending}", sessionId, parts.Count - deleted);
        }

        return deleted;
    }

    private bool TryQuarantine(string path)
    {
        try
        {
            _inbox.MoveToFailed(path);
            _rejected.Remove(path);
            _ioFailures.Remove(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "수신함 파일 격리 실패 {File}", path);
            return false;
        }
    }

    private UploadBatch LoadBatch(string path, out byte[] body)
    {
        body = StorageFile.ReadBytes(path);
        byte[] json = UploadInbox.IsGzipFile(path) ? GzipDecompress(body, _options.MaxDecompressedBytes) : body;
        UploadBatch? batch = JsonSerializer.Deserialize<UploadBatch>(json, _jsonOptions);
        if (batch is null || !CsvSessionStore.IsValidSessionId(batch.SessionId))
            throw new InvalidDataException("세션 ID가 잘못되었습니다.");
        if (batch.PartIndex < 0 || batch.PartIndex > CsvSessionStore.MaxPartIndex)
            throw new InvalidDataException("파트 번호가 범위를 벗어났습니다.");
        if (batch.Entries?.Any(entry => entry is null) == true || batch.Metrics?.Any(metric => metric is null) == true)
            throw new InvalidDataException("비어 있는 로그 또는 지표 항목이 있습니다.");

        batch.Project = UploadInbox.ProjectOf(path);
        return batch;
    }

    private static byte[] GzipDecompress(byte[] compressed, long maxDecompressedBytes)
    {
        using MemoryStream input = new(compressed);
        using System.IO.Compression.GZipStream gzip = new(input, System.IO.Compression.CompressionMode.Decompress);
        using MemoryStream output = new();
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxDecompressedBytes)
                throw new InvalidDataException("압축 해제 크기가 상한을 초과했습니다.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
