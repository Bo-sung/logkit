namespace LogServer;

/// <summary>
/// 공통 수신 서버(ingest) 설정. appsettings.json에서 바인딩한다.
/// 저장 경로·원문 보존은 StorageOptions를 물려받고, 여기에는 수신·인증·휴지통·대시보드 연결 설정만 둔다.
/// </summary>
public sealed class ServerOptions : StorageOptions
{
    /// <summary>
    /// 관리 키. 삭제·복원 등 데이터를 바꾸는 호출에 쓰며, 역할 키를 비우면 조회·업로드 키로도 쓰인다(예전 단일 키 설정과 같은 동작).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>열람 키. GM 툴과 분석 서버(내보내기 호출)가 쓴다. 비우면 ApiKey를 쓴다.</summary>
    public string ReadApiKey { get; set; } = string.Empty;

    /// <summary>업로드 키. 로그를 보내는 클라이언트가 POST /api/logs에 쓴다. 비우면 ApiKey를 쓴다.</summary>
    public string UploadApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 프로젝트 이름 → 업로드 키. 이 키로 온 로그는 해당 프로젝트 라벨을 받는다.
    /// 키는 프로젝트마다 다르게 두고, 비밀 파일에만 기록한다.
    /// </summary>
    public Dictionary<string, string> Projects { get; set; } = new();

    /// <summary>
    /// 프로젝트 이름 → 열람 키. GM 툴에 이 키를 넣으면 해당 프로젝트 세션만 보인다(삭제·복원은 불가).
    /// 분석 서버의 IngestApiKey로도 쓸 수 있다. 업로드 키·관리 키와 다른 값이어야 한다.
    /// </summary>
    public Dictionary<string, string> ProjectReadKeys { get; set; } = new();

    /// <summary>설정된 역할별 키와 프로젝트 키를 인증 미들웨어용 묶음으로 만든다.</summary>
    public ApiKeys ToApiKeys() => new(ApiKey, ReadApiKey, UploadApiKey, Projects, ProjectReadKeys);

    /// <summary>gzip 수신 본문 상한(바이트). 초과 시 413.</summary>
    public long MaxBodyBytes { get; set; } = 5242880L;

    /// <summary>수신함 대기 파일 용량 상한(바이트). 0 이하면 무제한이다.</summary>
    public long MaxInboxBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>IP와 키 조합별 분당 업로드 횟수 상한. 0 이하면 무제한이다.</summary>
    public int UploadRateLimitPerMinute { get; set; } = 600;

    private long _maxDecompressedBytes = 67_108_864L; // 64 MiB

    /// <summary>압축 해제 후 본문 상한(바이트). 초과 시 413.</summary>
    public long MaxDecompressedBytes
    {
        get => _maxDecompressedBytes;
        set
        {
            if (value < 1 || value > Array.MaxLength)
                throw new ArgumentOutOfRangeException(nameof(value), value, $"MaxDecompressedBytes must be between 1 and {Array.MaxLength}.");
            _maxDecompressedBytes = value;
        }
    }

    /// <summary>휴지통 보관 일수. 삭제한 지 이만큼 지난 세션은 매시간 확인해 영구 삭제한다. 0 이하면 자동 삭제하지 않는다.</summary>
    public int TrashRetentionDays { get; set; } = 7;

    /// <summary>수신함 처리 묶음 간격(초). 새 업로드가 오면 이만큼 더 기다렸다가 그사이 도착분까지 한 번에 처리한다.</summary>
    public double InboxProcessIntervalSeconds { get; set; } = 2.0;

    /// <summary>두 지표의 몫으로 계산하는 파생 지표 목록. 비어 있으면 계산하지 않는다.</summary>
    public List<DerivedMetricOptions> DerivedMetrics { get; set; } = new();
}
