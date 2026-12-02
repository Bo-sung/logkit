using System.Security.Cryptography;
using System.Text;
using LogServer;

namespace LogKit.Tests;

/// <summary>
/// 테스트마다 GUID로 격리한 임시 데이터 폴더를 만들고 CsvSessionStore·SessionSummary를 붙여주는 보조 저장소.
/// 저장 경로만 다를 때와 같은 동작을 하므로 파일 규약을 건드리는 회귀 테스트에 쓴다.
/// 테스트용 값은 운영에서 쓰지 않는 무해한 문자열(test-admin-key, proj_alpha, proj_beta)만 쓴다.
/// </summary>
internal sealed class TempStore : IDisposable
{
    /// <summary>BOM을 붙이지 않는 UTF-8. 단언할 내용을 파일에 쓸 때 쓴다.</summary>
    public static readonly UTF8Encoding PlainUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>테스트 전용 관리 키.</summary>
    public const string AdminKey = "test-admin-key";

    /// <summary>테스트 전용 프로젝트 이름(명명 프로젝트).</summary>
    public const string ProjectAlpha = "proj_alpha";

    /// <summary>테스트 전용 프로젝트 이름(격리 확인용 두 번째 프로젝트).</summary>
    public const string ProjectBeta = "proj_beta";

    /// <summary>격리된 임시 데이터 루트 디렉터리.</summary>
    public string RootPath { get; }

    /// <summary>루트를 가리키는 서버 설정. SessionTrash 등 서버 쪽 생성자에 넘긴다.</summary>
    public ServerOptions Options { get; }

    /// <summary>루트에 sessions·summary·raw 폴더를 가진 저장소.</summary>
    public CsvSessionStore Store { get; }

    /// <summary>같은 루트의 월별 요약 집계기.</summary>
    public SessionSummary Summary { get; }

    /// <summary>임시 폴더를 만들고 저장 디렉터리까지 준비한다.</summary>
    public TempStore()
    {
        RootPath = Path.Combine(Path.GetTempPath(), "logkit-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootPath);
        Options = new ServerOptions
        {
            DataPath = RootPath,
            ApiKey = AdminKey,
        };
        Store = new CsvSessionStore(Options);
        Summary = new SessionSummary(Options);
        Store.EnsureDirectories();
    }

    /// <summary>임시 루트 아래 상대 경로를 절대 경로로 바꾼다. 구분자는 / 도 허용한다.</summary>
    public string RootOf(string relative) =>
        Path.Combine(RootPath, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>업로드 배치를 만든다. 프로젝트와 파트 번호, 로그 항목만 지정하면 나머지는 무해한 고정값이다.</summary>
    public UploadBatch NewBatch(string sessionId, string project, int partIndex = 0, LogEntry[]? entries = null) => new()
    {
        SessionId = sessionId,
        Project = project,
        StartedAtUtc = "2024-06-01T10:00:00.000Z",
        EndedAtUtc = "2024-06-01T10:05:00.000Z",
        AppVersion = "1.0.0",
        UnityVersion = "2022.3.0f1",
        Platform = "TestPlayer",
        IsEditor = false,
        EndedCleanly = true,
        Truncated = false,
        PartIndex = partIndex,
        Metrics = Array.Empty<MetricSample>(),
        Entries = entries ?? new[] { Entry("entry-" + partIndex) },
    };

    /// <summary>로그 항목 하나를 만든다. 지정하지 않은 필드는 비어 있지 않은 고정값이다.</summary>
    public static LogEntry Entry(
        string message,
        string level = "Info",
        string category = "Test",
        string scene = "Main",
        string timestampUtc = "2024-06-01T10:00:01.000Z",
        string dataJson = "",
        string stackTrace = "") => new()
        {
            TimestampUtc = timestampUtc,
            Level = level,
            Category = category,
            Scene = scene,
            Message = message,
            DataJson = dataJson,
            StackTrace = stackTrace,
        };

    /// <summary>배치를 파트 파일로 저장한다. rawText를 주면 원문 gzip이 아니라 평문으로 함께 남긴다.</summary>
    public void Save(UploadBatch batch, string? rawText = null)
    {
        byte[]? raw = rawText is null ? null : Encoding.UTF8.GetBytes(rawText);
        Store.SavePartFiles(batch, raw, rawBodyIsGzip: false);
    }

    /// <summary>배치를 저장한 뒤 통합 CSV를 다시 만든다. 통합 CSV를 읽는 테스트가 쓴다.</summary>
    public void Publish(UploadBatch batch, string? rawText = null)
    {
        Save(batch, rawText);
        Store.RebuildSession(batch.SessionId);
    }

    /// <summary>바이트 배열의 SHA-256을 Base64로 만든다. 저장이 실패한 뒤 파일이 그대로인지 볼 때 쓴다.</summary>
    public static string Hash(byte[] bytes) => Convert.ToBase64String(SHA256.HashData(bytes));

    /// <summary>임시 폴더를 지운다. 백신·인덱서 등으로 잠깐 삭제에 실패해도 테스트 실패로 다루지 않는다.</summary>
    public void Dispose()
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < 5)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }
}
