using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using UnityEngine;
using UnityEngine.SceneManagement;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace LogKit
{

    /// <summary>
    /// 게임 로그를 수집해 로컬 파일로 기록하고 프로그램 종료 시 서버로 전송하는 로그 클래스다.
    /// Unity 콘솔 자동 캡처와 구조화 로그 API를 제공하며, 외부 싱글턴 베이스 없이 자체 수명 주기로 동작한다.
    /// 로깅 자체의 실패는 삼켜서 게임 진행을 방해하지 않는다.
    /// </summary>
    public class GameLogger : MonoBehaviour
    {
        private const string DEFAULT_SERVER_URL = "http://localhost:5000/api/logs";
        private const string LOG_DIRECTORY_NAME = "Logs";
        private const string LOCAL_SUBDIRECTORY_NAME = "Local";
        private const string EXPORTS_SUBDIRECTORY_NAME = "Exports";
        private const string UNITY_CATEGORY = "Unity";
        private const string ENV_CATEGORY = "LogKit.Env";
        private const string PERF_CATEGORY = "LogKit.Perf";
        private const string LEVEL_INFO = "Info";
        private const string LEVEL_WARNING = "Warning";
        private const string LEVEL_ERROR = "Error";

        private const int PENDING_RETENTION_DAYS = 30;
        private const int DEFAULT_LOCAL_RETENTION_DAYS = 7;
        private const int DEFAULT_LOCAL_MAX_SIZE_MEGABYTES = 100;
        private const float DEFAULT_PERF_SAMPLE_INTERVAL_SECONDS = 10f;
        private const int LOCAL_PRUNE_INTERVAL_SECONDS = 300;
        private const int QUIT_WAIT_MILLISECONDS = 3000;
        private const int QUIT_WRITER_JOIN_MILLISECONDS = 1500;
        private const int WRITER_SIGNAL_POLL_MILLISECONDS = 200;
        private const int FALLBACK_WAIT_MILLISECONDS = 1000;
        private const int DEFAULT_FLUSH_TIMEOUT_MILLISECONDS = 3000;
        private const int PAUSE_FLUSH_TIMEOUT_MILLISECONDS = 1000;

        private const int PRE_INIT_CAPACITY = 1000;
        private const int PRE_INIT_EVENTS_CAPACITY = 60;
        private const string TELEMETRY_PREF_KEY = "LogKit.TelemetryEnabled";
        private const string ANONYMOUS_ID_PREF_KEY = "LogKit.AnonymousId";
        private const string EVENT_CATEGORY = "Event";

        [Header("서버 연결 (개발/에디터 전용)")]
        // 서버 연결 값이며 Inspector에서 덮어쓸 수 있다.
        [SerializeField] private string _developmentServerUrl = DEFAULT_SERVER_URL;
        [SerializeField] private string _releaseServerUrl = DEFAULT_SERVER_URL;
        // 프로젝트 업로드 키. 서버가 이 키로 프로젝트를 정하므로 프로젝트마다 다른 값을 넣는다. 기본값을 두지 않는다.
        [SerializeField] private string _apiKey = string.Empty;

        [Header("릴리즈 빌드 (PostHog / Local / Disabled)")]
        [SerializeField] private TelemetryBackend _releaseBackend = TelemetryBackend.PostHog;
        [SerializeField] private string _posthogHost = PostHogClient.DefaultHost;
        [SerializeField] private string _posthogApiKey = string.Empty;
        [SerializeField] private bool _requireConsentInRelease = true;
        [SerializeField] private bool _captureReleaseExceptions = true;
        [SerializeField] private int _maxReleaseEventsPerSession = PostHogClient.DefaultMaxEventsPerSession;
        [SerializeField] private int _maxReleaseExceptionsPerSession = PostHogClient.DefaultMaxExceptionsPerSession;

        [Header("로컬 전용 진단 (Release Local 모드)")]
        [SerializeField] [Tooltip("로컬 전용 로그의 최대 보관 기간(일). 0 이하이면 기간 제한을 두지 않는다.")]
        private int _localRetentionDays = DEFAULT_LOCAL_RETENTION_DAYS;
        [SerializeField] [Tooltip("로컬 전용 로그 폴더의 최대 누적 용량(MB). 초과 시 오래된 세션부터 자동 삭제한다.")]
        private int _localMaxSizeMegabytes = DEFAULT_LOCAL_MAX_SIZE_MEGABYTES;
        [SerializeField] [Tooltip("로컬 전용 모드 시작 시 실행 환경(OS·CPU·GPU·RAM·해상도·품질 등) 스냅샷을 1회 기록한다.")]
        private bool _recordEnvironmentInfo = true;
        [SerializeField] [Tooltip("로컬 전용 모드에서 구간별 FPS·프레임 시간(P95/P99/Max)·메모리·GC 지표를 자동 집계해 기록한다.")]
        private bool _recordPerformanceDiagnostics = true;
        [SerializeField] [Tooltip("로컬 전용 성능 집계 주기(초). 최소 1초.")]
        private float _performanceSampleIntervalSeconds = DEFAULT_PERF_SAMPLE_INTERVAL_SECONDS;
        [SerializeField] [Tooltip("로컬 전용 로그에서 사용자 경로·Steam ID·IP·인증 토큰·API 키 등 민감 정보를 자동 마스킹한다.")]
        private bool _scrubSensitiveInfoInLocalLogs = true;
        [SerializeField] [Tooltip("로컬 전용 세션 종료 시 사람이 읽기 쉬운 요약 리포트({세션ID}.summary.json)를 함께 저장한다.")]
        private bool _writeLocalSummaryReport = true;

        [Header("수집 설정")]
        [SerializeField] private bool _captureUnityLogs = true;
        [SerializeField] private float _flushIntervalSeconds = 5f;

        [Header("전송 설정")]
        [SerializeField] [Tooltip("플레이 중 새로 쌓인 로그를 서버로 보내는 주기(초). 0 이하로 두면 주기 전송 없이 종료 때만 보낸다.")]
        private float _uploadIntervalSeconds = 5f;
        [SerializeField] private bool _uploadOnQuit = true;
        [SerializeField] [Tooltip("앱이 일시정지(백그라운드 전환 등)될 때 쌓인 로그를 짧게 기다려 보낸다.")]
        private bool _flushOnPause = true;
        [SerializeField] private bool _retryPendingOnStartup = true;
        [SerializeField] private int _requestTimeoutSeconds = 5;

        private static volatile GameLogger _instance;
        private static volatile bool _quitting;
        // Survives scene changes and accidental logger recreation. Never inherit PostHog consent.
        private static volatile GcpSummaryClient _gcp;
        private static volatile bool _gcpBuild;

        private static readonly object _configLock = new object();
        private static Overrides _overrides;
        private static readonly Queue<(LogEntry entry, bool unity)> _preInitQueue = new Queue<(LogEntry, bool)>();
        private static readonly Queue<(string eventName, string propertiesJson)> _preInitEvents = new Queue<(string, string)>();
        private static readonly Dictionary<string, MetricAccumulator> _preInitMetrics = new Dictionary<string, MetricAccumulator>();
        private static int _missingKeyWarned;
        private static int _authWarned;
        private static bool? _telemetryEnabledOverride;

        /// <summary>Configure로 넣은 기동 전 설정. 초기화 때 인스펙터 값 위에 덮어쓰고 비워진다.</summary>
        private sealed class Overrides
        {
            public string DevelopmentServerUrl;
            public string ReleaseServerUrl;
            public string ApiKey;
            public bool? CaptureUnityLogs;
            public float? FlushIntervalSeconds;
            public bool? UploadOnQuit;
            public bool? RetryPendingOnStartup;
            public int? RequestTimeoutSeconds;
            public float? UploadIntervalSeconds;
            public bool? FlushOnPause;
            public TelemetryBackend? ReleaseBackend;
            public string PostHogHost;
            public string PostHogApiKey;
            public bool? RequireConsentInRelease;
            public bool? CaptureReleaseExceptions;
            public int? MaxReleaseEventsPerSession;
            public int? MaxReleaseExceptionsPerSession;
            public int? LocalRetentionDays;
            public int? LocalMaxSizeMegabytes;
            public bool? RecordEnvironmentInfo;
            public bool? RecordPerformanceDiagnostics;
            public float? PerformanceSampleIntervalSeconds;
            public bool? ScrubSensitiveInfoInLocalLogs;
            public bool? WriteLocalSummaryReport;
        }

        private readonly object _queueLock = new object();
        private readonly object _stateLock = new object();
        private readonly Queue<LogEntry> _queue = new Queue<LogEntry>();
        private readonly ConcurrentDictionary<string, MetricAccumulator> _metrics = new ConcurrentDictionary<string, MetricAccumulator>(StringComparer.Ordinal);
        private volatile LogUploader _uploader;
        private volatile PostHogClient _postHogClient;
        private volatile TelemetryBackend _activeBackend = TelemetryBackend.LogKit;
        private bool _releaseBackendExplicit;
        private bool _localRetentionExplicit;
        private bool _localMaxSizeExplicit;
        private DateTime _sessionStartTimeUtc;
        private DateTime _lastLocalPruneUtc;
        private LogKitDiagnostics.EnvironmentSnapshot _environmentSnapshot;
        private LogKitDiagnostics.PerformanceSampler _performanceSampler;
        // 여러 출처를 조합할 때 진단 창은 실제로 사용한 값 중 가장 우선순위가 높은 출처를 표시한다.
        private enum ConfigSource { Default, BuildConfig, EditorEnv, EditorLocal, Inspector, Configure }
        private ConfigSource _urlSource;
        private ConfigSource _keySource;
        private ConfigSource _backendSource;
        private bool _uploadEnabled = true;
        private int _metricsDirty;
        private bool _sessionFileCreated;
        private int _sentParts;
        private int _lastHttpStatusCode;
        private string _lastUploadStatus = "None";
        private string _lastError = string.Empty;
        private string _lastUploadUtc = string.Empty;
        private volatile bool _captureActive;
        private LogFileWriter _writer;
        private string _logDirectory;
        private string _sessionId = string.Empty;
        private string _sessionStartedAtUtc = string.Empty;
        private LogSessionHeader _sessionHeader;
        private string _currentSceneName = string.Empty;
        private volatile bool _quitFlushTriggered;
        private bool _bootstrapped;
        private float _flushTimer;

        // 파일 기록은 워커 스레드가 담당한다. Update는 신호만 보내고 종료 경로에서만 동기로 마무리한다.
        private WorkerRun _workers;
        private Thread _writerThread;

        // 주기 전송은 별도 스레드가 맡아 네트워크 지연이 파일 기록을 막지 않게 한다.
        private LogShipper _shipper;

        // 재활성화 직전에 멈춘 전송이 아직 진행 중이어도 이전 워커는 다시 시작되지 않는다.
        private sealed class WorkerRun
        {
            internal readonly object WriterSignal = new object();
            internal readonly object ShipperSignal = new object();
            internal volatile bool Stopped;

            internal bool Wait(object signal, int milliseconds)
            {
                lock (signal)
                {
                    if (!Stopped) Monitor.Wait(signal, milliseconds);
                    return !Stopped;
                }
            }

            internal static void Signal(object signal)
            {
                lock (signal) Monitor.PulseAll(signal);
            }
        }

        /// <summary>지표 누적기. count는 Interlocked로, sum은 락으로 더한다.</summary>
        private sealed class MetricAccumulator
        {
            public long count;
            public double sum;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            lock (_configLock)
            {
                _gcp?.SetConsent(null);
                _gcp = null;
#if !UNITY_EDITOR && (LOGKIT_GCP_RELEASE || LOGKIT_GCP_DEVELOPMENT)
                _gcpBuild = true;
#else
                _gcpBuild = false;
#endif
                _instance = null;
                _quitting = false;
                _overrides = null;
                _preInitQueue.Clear();
                _preInitEvents.Clear();
                _preInitMetrics.Clear();
                _missingKeyWarned = _authWarned = 0;
                _telemetryEnabledOverride = null;
            }
            Application.logMessageReceivedThreaded -= CaptureUnityLog;
            Application.logMessageReceivedThreaded += CaptureUnityLog;
        }

        /// <summary>현재 백엔드. Gcp의 동의, 표본과 전송 상태는 GetStatusSnapshot에서 확인한다.</summary>
        public static TelemetryBackend ActiveBackend
        {
            get
            {
                GameLogger logger = _instance;
                if (!ReferenceEquals(logger, null))
                    return logger._activeBackend;
                if (_gcpBuild) return _gcp == null ? TelemetryBackend.Disabled : TelemetryBackend.Gcp;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                return TelemetryBackend.LogKit;
#else
                TelemetryBackend? configured;
                lock (_configLock)
                {
                    configured = _overrides?.ReleaseBackend;
                }
                if (configured == TelemetryBackend.Disabled)
                    return TelemetryBackend.Disabled;
                if (configured == TelemetryBackend.Local)
                    return TelemetryBackend.Local;
                return IsTelemetryEnabled ? TelemetryBackend.PostHog : TelemetryBackend.Disabled;
#endif
            }
        }

        /// <summary>유저가 릴리스 텔레메트리 동의/거부를 이미 선택했는지 여부. 첫 실행 팝업 표시 판단에 사용한다.</summary>
        public static bool HasConsentDecision
        {
            get
            {
                if (_gcpBuild) return _gcp?.Consent != null;
                if (_telemetryEnabledOverride.HasValue)
                    return true;
                try
                {
                    return PlayerPrefs.HasKey(TELEMETRY_PREF_KEY);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 유저 텔레메트리 동의 여부.
        /// RequireConsentInRelease=true(기본값)일 때 미선택 상태(HasConsentDecision=false)는 false를 반환한다(사전 동의 전 0바이트 전송).
        /// </summary>
        public static bool IsTelemetryEnabled
        {
            get
            {
                if (_gcpBuild) return _gcp?.Consent == true;
                GameLogger logger = _instance;
                bool requireConsent;
                if (!ReferenceEquals(logger, null))
                {
                    requireConsent = logger._requireConsentInRelease;
                }
                else
                {
                    lock (_configLock)
                    {
                        requireConsent = _overrides?.RequireConsentInRelease ?? true;
                    }
                }
                return ReadTelemetryEnabled(requireConsent);
            }
        }

        private static bool ReadTelemetryEnabled(bool requireConsent)
        {
            if (_telemetryEnabledOverride.HasValue)
                return _telemetryEnabledOverride.Value;
            try
            {
                if (!PlayerPrefs.HasKey(TELEMETRY_PREF_KEY))
                    return !requireConsent;
                return PlayerPrefs.GetInt(TELEMETRY_PREF_KEY, 0) != 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 릴리스 빌드 텔레메트리(PostHog) 동의 여부를 저장하고 즉시 반영한다.
        /// - false: 실행 중인 PostHog 전송을 즉시 중단하고 로컬 익명 ID(LogKit.AnonymousId)를 삭제한다.
        /// - true: 릴리스 빌드에서 동의 대기로 비활성 상태였다면 즉시 PostHog 전송을 시작하고 session_start를 기록한다.
        /// </summary>
        public static void SetTelemetryEnabled(bool enabled)
        {
            if (_gcpBuild)
            {
                // Existing general opt-ins must never grant a new purpose.
                if (!enabled) _gcp?.SetConsent(false);
                return;
            }
            _telemetryEnabledOverride = enabled;
            try
            {
                PlayerPrefs.SetInt(TELEMETRY_PREF_KEY, enabled ? 1 : 0);
                if (!enabled)
                    PlayerPrefs.DeleteKey(ANONYMOUS_ID_PREF_KEY);
                PlayerPrefs.Save();
            }
            catch
            {
                // PlayerPrefs 저장 불가 환경(테스트 등)에서는 메모리 상태만 유지한다.
            }

            GameLogger logger = _instance;
            if (ReferenceEquals(logger, null) || logger._quitFlushTriggered)
                return;

            if (!enabled)
            {
                if (logger._activeBackend == TelemetryBackend.PostHog)
                {
                    PostHogClient client;
                    lock (logger._stateLock)
                    {
                        logger._activeBackend = TelemetryBackend.Disabled;
                        client = logger._postHogClient;
                        logger._postHogClient = null;
                    }
                    client?.StopAndFlush(0);
                }
                return;
            }

#if !UNITY_EDITOR && !DEVELOPMENT_BUILD
            logger.TryActivatePostHogAfterConsent();
#endif
        }

        /// <summary>저장된 동의 선택과 익명 ID를 초기화한다(첫 실행 동의 팝업 QA 테스트용).</summary>
        public static void ResetConsent()
        {
            if (_gcpBuild)
            {
                _gcp?.SetConsent(null);
                return;
            }
            _telemetryEnabledOverride = null;
            try
            {
                PlayerPrefs.DeleteKey(TELEMETRY_PREF_KEY);
                PlayerPrefs.DeleteKey(ANONYMOUS_ID_PREF_KEY);
                PlayerPrefs.Save();
            }
            catch
            {
                // PlayerPrefs 접근 불가 환경은 무시한다.
            }

            GameLogger logger = _instance;
            if (!ReferenceEquals(logger, null) && logger._activeBackend == TelemetryBackend.PostHog)
            {
                PostHogClient client;
                lock (logger._stateLock)
                {
                    client = logger._postHogClient;
                    logger._postHogClient = null;
                    logger._activeBackend = TelemetryBackend.Disabled;
                }
                client?.StopAndFlush(0);
            }
        }

        /// <summary>
        /// 릴리스 빌드용 PostHog 설정을 코드로 지정한다.
        /// 초기화 전에 호출하면 초기화 시 적용되고, 개발/에디터 빌드에서는 LogKit 서버를 유지하므로 PostHog로 전송되지 않는다.
        /// </summary>
        public static void ConfigurePostHog(
            string apiKey = null,
            string host = null,
            bool? captureExceptions = null,
            int? maxEventsPerSession = null,
            int? maxExceptionsPerSession = null,
            TelemetryBackend? releaseBackend = null,
            bool? requireConsent = null)
        {
            lock (_configLock)
            {
                GameLogger logger = _instance;
                if (!ReferenceEquals(logger, null))
                {
                    logger.ApplyPostHogValues(apiKey, host, captureExceptions, maxEventsPerSession, maxExceptionsPerSession, releaseBackend, requireConsent);
                    return;
                }
                if (_overrides == null)
                    _overrides = new Overrides();
                if (apiKey != null) _overrides.PostHogApiKey = apiKey;
                if (host != null) _overrides.PostHogHost = host;
                if (captureExceptions.HasValue) _overrides.CaptureReleaseExceptions = captureExceptions;
                if (maxEventsPerSession.HasValue) _overrides.MaxReleaseEventsPerSession = maxEventsPerSession;
                if (maxExceptionsPerSession.HasValue) _overrides.MaxReleaseExceptionsPerSession = maxExceptionsPerSession;
                if (releaseBackend.HasValue) _overrides.ReleaseBackend = releaseBackend;
                if (requireConsent.HasValue) _overrides.RequireConsentInRelease = requireConsent;
            }
        }

        // v0.8.0 6인자 서명 호환 오버로드.
        public static void ConfigurePostHog(
            string apiKey,
            string host,
            bool? captureExceptions,
            int? maxEventsPerSession,
            int? maxExceptionsPerSession,
            TelemetryBackend? releaseBackend)
        {
            ConfigurePostHog(apiKey, host, captureExceptions, maxEventsPerSession, maxExceptionsPerSession, releaseBackend, null);
        }

        /// <summary>
        /// 릴리스 로컬 전용(Local) 모드의 보관 정책·환경/성능 진단·민감 정보 마스킹 옵션을 코드로 지정한다.
        /// 초기화 전 호출 시 초기화에 적용되며, null 항목은 기존 설정을 유지한다.
        /// </summary>
        public static void ConfigureLocal(
            int? retentionDays = null,
            int? maxSizeMegabytes = null,
            bool? recordEnvironmentInfo = null,
            bool? recordPerformanceDiagnostics = null,
            float? performanceSampleIntervalSeconds = null,
            bool? scrubSensitiveInfo = null,
            bool? writeSummaryReport = null,
            TelemetryBackend? releaseBackend = null)
        {
            lock (_configLock)
            {
                GameLogger logger = _instance;
                if (!ReferenceEquals(logger, null))
                {
                    logger.ApplyLocalValues(retentionDays, maxSizeMegabytes, recordEnvironmentInfo,
                        recordPerformanceDiagnostics, performanceSampleIntervalSeconds, scrubSensitiveInfo, writeSummaryReport, releaseBackend);
                    return;
                }
                if (_overrides == null)
                    _overrides = new Overrides();
                if (retentionDays.HasValue) _overrides.LocalRetentionDays = retentionDays;
                if (maxSizeMegabytes.HasValue) _overrides.LocalMaxSizeMegabytes = maxSizeMegabytes;
                if (recordEnvironmentInfo.HasValue) _overrides.RecordEnvironmentInfo = recordEnvironmentInfo;
                if (recordPerformanceDiagnostics.HasValue) _overrides.RecordPerformanceDiagnostics = recordPerformanceDiagnostics;
                if (performanceSampleIntervalSeconds.HasValue) _overrides.PerformanceSampleIntervalSeconds = performanceSampleIntervalSeconds;
                if (scrubSensitiveInfo.HasValue) _overrides.ScrubSensitiveInfoInLocalLogs = scrubSensitiveInfo;
                if (writeSummaryReport.HasValue) _overrides.WriteLocalSummaryReport = writeSummaryReport;
                if (releaseBackend.HasValue) _overrides.ReleaseBackend = releaseBackend;
            }
        }

        /// <summary>현재 활성 세션의 로그 폴더 경로를 반환한다. 초기화 전이면 기본 경로를 반환한다.</summary>
        public static string GetLogDirectory()
        {
            GameLogger logger = _instance;
            if (!ReferenceEquals(logger, null) && !string.IsNullOrEmpty(logger._logDirectory))
                return logger._logDirectory;
            return Path.Combine(Application.persistentDataPath, LOG_DIRECTORY_NAME);
        }

        /// <summary>릴리스 로컬 전용 로그 폴더(Application.persistentDataPath/Logs/Local) 경로를 반환한다.</summary>
        public static string GetLocalLogDirectory()
        {
            return Path.Combine(Application.persistentDataPath, LOG_DIRECTORY_NAME, LOCAL_SUBDIRECTORY_NAME);
        }

        /// <summary>
        /// 최근 로컬 전용 세션 로그(.jsonl·.metrics.json·.summary.json)를 사용자 제보용 단일 ZIP 파일로 묶어 내보낸다.
        /// 현재 기록 중인 세션이 있으면 먼저 디스크에 플러시하고 최신 요약 리포트를 갱신한 뒤 포함하며, 외부 전송은 하지 않는다.
        /// 성공 시 생성된 ZIP 경로를, 내보낼 로그가 없거나 실패 시 빈 문자열을 반환한다.
        /// </summary>
        public static string ExportLocalLogs(string destinationZipPath = null, int maxRecentSessions = 5)
        {
            try
            {
                GameLogger logger = _instance;
                string sourceDir = GetLocalLogDirectory();
                if (!ReferenceEquals(logger, null) && logger._bootstrapped && logger._activeBackend == TelemetryBackend.Local)
                {
                    logger.FlushQueue();
                    if (logger._writeLocalSummaryReport)
                        logger.WriteLocalSummaryReportSafe(endedCleanly: false);
                    sourceDir = logger._logDirectory;
                }

                if (!Directory.Exists(sourceDir))
                {
                    string fallbackDir = GetLogDirectory();
                    if (Directory.Exists(fallbackDir))
                        sourceDir = fallbackDir;
                }

                string targetZip = string.IsNullOrWhiteSpace(destinationZipPath)
                    ? Path.Combine(Application.persistentDataPath, LOG_DIRECTORY_NAME, EXPORTS_SUBDIRECTORY_NAME,
                        "logkit-logs-" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + ".zip")
                    : destinationZipPath;

                return LogFileWriter.ExportSessionLogsZip(sourceDir, targetZip, maxRecentSessions);
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>로컬 로그 폴더를 운영체제 파일 탐색기에서 연다(외부 통신 없음). 열기에 성공하면 true를 반환한다.</summary>
        public static bool OpenLocalLogFolder()
        {
            try
            {
                string folder = Directory.Exists(GetLocalLogDirectory()) ? GetLocalLogDirectory() : GetLogDirectory();
                Directory.CreateDirectory(folder);
                Application.OpenURL(new Uri(folder).AbsoluteUri);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>현재 PC의 실행 환경 스냅샷(OS·CPU·GPU·RAM·해상도·품질 등, PII 제외)을 로그 항목 1건으로 즉시 기록한다.</summary>
        public static void RecordEnvironmentSnapshot()
        {
            try
            {
                LogKitDiagnostics.EnvironmentSnapshot env = LogKitDiagnostics.CollectEnvironmentSnapshot();
                Submit(new LogEntry
                {
                    timestampUtc = DateTime.UtcNow.ToString("o"),
                    level = LEVEL_INFO,
                    category = ENV_CATEGORY,
                    message = "environment",
                    dataJson = env.ToCompactJson(),
                    stackTrace = string.Empty
                }, false);
            }
            catch
            {
                // 환경 스냅샷 수집 실패는 게임 진행을 막지 않는다.
            }
        }

        /// <summary>
        /// 로그 시스템을 즉시 초기화한다.
        /// 게임 기동 경로에서 호출하며, 초기화 실패는 조용히 무시해 게임을 중단시키지 않는다.
        /// 보통은 자동 부트스트랩(AutoBootstrap)이 대신하므로 직접 호출은 불필요하다.
        /// </summary>
        public static void Init()
        {
            EnsureInstance();
        }

        /// <summary>
        /// 게임에서 현재 계정과 고지 버전에 관한 동의를 확인한 후 메인 스레드에서 호출한다.
        /// 동의는 이번 실행에만 적용한다. true 반환 시에만 새 활동을 집계한다.
        /// 철회·계정 전환 시 false로 이전 집계를 버리고 진행 중 요청 취소를 시도한다.
        /// </summary>
        public static bool SetGcpConsent(bool granted)
        {
#if !UNITY_EDITOR
            if (granted && !_quitting) EnsureInstance();
            if (_gcp != null && (!granted || !_quitting)) return _gcp.SetConsent(granted);
#endif
            return false;
        }

        /// <summary>
        /// 이동 경로·스킬 구매 시각·경제·성장·종료 정보에 별도로 동의한 실행에서만 v2 기록기를 반환한다.
        /// 이전 요약 동의를 재사용하지 않는다. 거절·철회 또는 표본 제외 시 null을 반환한다.
        /// </summary>
        public static GcpSessionDetails SetGcpDetailedConsent(bool granted)
        {
#if !UNITY_EDITOR
            if (granted && !_quitting) EnsureInstance();
            if (_gcp != null && (!granted || !_quitting)) return _gcp.BeginDetails(granted, Debug.isDebugBuild);
#endif
            return null;
        }

        /// <summary>동의 이후 새로 발생한 활동량만 더한다. 누적치나 메뉴·일시정지 시간은 전달하지 않는다.</summary>
        public static bool AddGcpActivity(int activeSeconds, int runsEnded = 0, int attempts = 0, int hits = 0) =>
            !_quitting && _gcp?.Add(activeSeconds, runsEnded, attempts, hits) == true;

        /// <summary>
        /// 종료 준비 시 메인 스레드를 차단하지 않고 최대 한 번 제출한다.
        /// true는 제출 시작을 뜻한다. HTTP 202 수신은 GetStatusSnapshot().lastUploadStatus로 확인한다.
        /// </summary>
        public static bool SubmitGcpSummary() => _gcp?.Submit() == true;

        /// <summary>
        /// 씬 로드가 끝나면 로거를 자동으로 준비한다.
        /// 씬에 배치된 GameLogger 컴포넌트가 있으면 인스펙터 설정을 그대로 쓰고,
        /// 없으면 코드 기본값(또는 Configure로 넣은 값)으로 만든다.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrap()
        {
            EnsureInstance();
        }

        /// <summary>
        /// 인스펙터에서 설정하는 값들을 코드로 넣는다.
        /// 초기화 전에 호출하면 초기화 때 적용되고, 초기화 후에는 살아있는 인스턴스에 즉시 적용된다.
        /// null(기본값)인 항목은 기존 값(인스펙터 값 또는 코드 기본값)을 유지한다.
        /// 전송 URL·키는 되도록 기동 초반(씬 오브젝트 Awake 또는 BeforeSplashScreen 단계)에 넣는다.
        /// </summary>
        public static void Configure(
            string developmentServerUrl = null,
            string releaseServerUrl = null,
            string apiKey = null,
            bool? captureUnityLogs = null,
            float? flushIntervalSeconds = null,
            bool? uploadOnQuit = null,
            bool? retryPendingOnStartup = null,
            int? requestTimeoutSeconds = null,
            float? uploadIntervalSeconds = null,
            bool? flushOnPause = null)
        {
            lock (_configLock)
            {
                GameLogger logger = _instance;
                if (!ReferenceEquals(logger, null))
                {
                    logger.ApplyValues(developmentServerUrl, releaseServerUrl, apiKey, captureUnityLogs,
                        flushIntervalSeconds, uploadOnQuit, retryPendingOnStartup, requestTimeoutSeconds, uploadIntervalSeconds, flushOnPause);
                    logger.RebuildUploader();
                    return;
                }
                if (_overrides == null)
                    _overrides = new Overrides();
                if (developmentServerUrl != null) _overrides.DevelopmentServerUrl = developmentServerUrl;
                if (releaseServerUrl != null) _overrides.ReleaseServerUrl = releaseServerUrl;
                if (apiKey != null) _overrides.ApiKey = apiKey;
                if (captureUnityLogs.HasValue) _overrides.CaptureUnityLogs = captureUnityLogs;
                if (flushIntervalSeconds.HasValue) _overrides.FlushIntervalSeconds = flushIntervalSeconds;
                if (uploadOnQuit.HasValue) _overrides.UploadOnQuit = uploadOnQuit;
                if (retryPendingOnStartup.HasValue) _overrides.RetryPendingOnStartup = retryPendingOnStartup;
                if (requestTimeoutSeconds.HasValue) _overrides.RequestTimeoutSeconds = requestTimeoutSeconds;
                if (uploadIntervalSeconds.HasValue) _overrides.UploadIntervalSeconds = uploadIntervalSeconds;
                if (flushOnPause.HasValue) _overrides.FlushOnPause = flushOnPause;
            }
        }

        // 이전 패키지를 참조해 컴파일한 DLL과 9개 매개변수 델리게이트도 기존 서명으로 연결된다.
        public static void Configure(string developmentServerUrl, string releaseServerUrl, string apiKey,
            bool? captureUnityLogs, float? flushIntervalSeconds, bool? uploadOnQuit, bool? retryPendingOnStartup,
            int? requestTimeoutSeconds, float? uploadIntervalSeconds)
        {
            Configure(developmentServerUrl, releaseServerUrl, apiKey, captureUnityLogs, flushIntervalSeconds,
                uploadOnQuit, retryPendingOnStartup, requestTimeoutSeconds, uploadIntervalSeconds, null);
        }

        /// <summary>
        /// null이 아닌 설정 값만 인스턴스 필드에 덮어쓴다.
        /// Configure(즉시 적용)와 기동 전 오버라이드 소비가 함께 쓴다.
        /// </summary>
        private void ApplyValues(string developmentServerUrl, string releaseServerUrl, string apiKey,
            bool? captureUnityLogs, float? flushIntervalSeconds,
            bool? uploadOnQuit, bool? retryPendingOnStartup, int? requestTimeoutSeconds, float? uploadIntervalSeconds, bool? flushOnPause)
        {
            if (developmentServerUrl != null) _developmentServerUrl = developmentServerUrl;
            if (releaseServerUrl != null) _releaseServerUrl = releaseServerUrl;
            if (apiKey != null) _apiKey = apiKey;
            if (captureUnityLogs.HasValue) _captureUnityLogs = captureUnityLogs.Value;
            if (flushIntervalSeconds.HasValue) _flushIntervalSeconds = flushIntervalSeconds.Value;
            if (uploadOnQuit.HasValue) _uploadOnQuit = uploadOnQuit.Value;
            if (retryPendingOnStartup.HasValue) _retryPendingOnStartup = retryPendingOnStartup.Value;
            if (requestTimeoutSeconds.HasValue) _requestTimeoutSeconds = requestTimeoutSeconds.Value;
            if (uploadIntervalSeconds.HasValue) _uploadIntervalSeconds = uploadIntervalSeconds.Value;
            if (flushOnPause.HasValue) _flushOnPause = flushOnPause.Value;
            string url = SelectUrl(developmentServerUrl, releaseServerUrl);
            if (url != null) _urlSource = string.IsNullOrWhiteSpace(url) ? ConfigSource.Default : ConfigSource.Configure;
            if (apiKey != null) _keySource = string.IsNullOrWhiteSpace(apiKey) ? ConfigSource.Default : ConfigSource.Configure;
        }

        private void ApplyPostHogValues(
            string apiKey,
            string host,
            bool? captureExceptions,
            int? maxEventsPerSession,
            int? maxExceptionsPerSession,
            TelemetryBackend? releaseBackend,
            bool? requireConsent)
        {
            if (apiKey != null) _posthogApiKey = apiKey;
            if (host != null) _posthogHost = host;
            if (captureExceptions.HasValue) _captureReleaseExceptions = captureExceptions.Value;
            if (maxEventsPerSession.HasValue) _maxReleaseEventsPerSession = maxEventsPerSession.Value;
            if (maxExceptionsPerSession.HasValue) _maxReleaseExceptionsPerSession = maxExceptionsPerSession.Value;
            if (releaseBackend.HasValue)
            {
                _releaseBackend = releaseBackend.Value;
                _releaseBackendExplicit = true;
                _backendSource = ConfigSource.Configure;
            }
            if (requireConsent.HasValue) _requireConsentInRelease = requireConsent.Value;
        }

        private void ApplyLocalValues(
            int? retentionDays,
            int? maxSizeMegabytes,
            bool? recordEnvironmentInfo,
            bool? recordPerformanceDiagnostics,
            float? performanceSampleIntervalSeconds,
            bool? scrubSensitiveInfo,
            bool? writeSummaryReport,
            TelemetryBackend? releaseBackend)
        {
            if (retentionDays.HasValue)
            {
                _localRetentionDays = retentionDays.Value;
                _localRetentionExplicit = true;
            }
            if (maxSizeMegabytes.HasValue)
            {
                _localMaxSizeMegabytes = maxSizeMegabytes.Value;
                _localMaxSizeExplicit = true;
            }
            if (recordEnvironmentInfo.HasValue) _recordEnvironmentInfo = recordEnvironmentInfo.Value;
            if (recordPerformanceDiagnostics.HasValue) _recordPerformanceDiagnostics = recordPerformanceDiagnostics.Value;
            if (performanceSampleIntervalSeconds.HasValue) _performanceSampleIntervalSeconds = performanceSampleIntervalSeconds.Value;
            if (scrubSensitiveInfo.HasValue) _scrubSensitiveInfoInLocalLogs = scrubSensitiveInfo.Value;
            if (writeSummaryReport.HasValue) _writeLocalSummaryReport = writeSummaryReport.Value;
            if (releaseBackend.HasValue)
            {
                _releaseBackend = releaseBackend.Value;
                _releaseBackendExplicit = true;
                _backendSource = ConfigSource.Configure;
            }
        }

        /// <summary>현재 필드 값으로 전송기를 다시 만든다. 설정 변경 후 호출한다.</summary>
        private void RebuildUploader()
        {
            if (_activeBackend != TelemetryBackend.LogKit)
                return;

            lock (_stateLock)
            {
                _uploader = _uploadEnabled ? new LogUploader(ResolveServerUrl(), _apiKey, _requestTimeoutSeconds) : null;
            }
            if (_uploadEnabled && string.IsNullOrWhiteSpace(_apiKey) && Interlocked.Exchange(ref _missingKeyWarned, 1) == 0)
                Debug.LogWarning("[LogKit] 업로드 키가 비어 있습니다. Tools > LogKit > 설정 및 상태에서 업로드 키를 확인하세요.");
        }

        /// <summary>
        /// 빌드 때 넣은 LogKit 빌드 설정(LogKitBuildConfig)을 낮은 우선순위로 적용한다.
        /// Configure나 Inspector에 값이 있으면 그 값을 유지하고, 비어 있거나 기본 로컬 주소일 때만 빌드 설정을 쓴다.
        /// </summary>
        private void ApplyBuildConfig()
        {
            LogKitBuildConfig config = LogKitBuildConfig.Load();
#if !UNITY_EDITOR
            // A missing or mismatched GCP asset must never enable the normal development uploader.
            string selector = Debug.isDebugBuild ? config?.developmentBackend : config?.releaseBackend;
            if (_gcpBuild || string.Equals(selector, "gcp", StringComparison.OrdinalIgnoreCase))
            {
                _gcpBuild = true;
                _uploadEnabled = false;
                _backendSource = ConfigSource.BuildConfig;
                _releaseBackendExplicit = true;
                _releaseBackend = TelemetryBackend.Disabled;
                if (config != null && selector == "gcp" &&
                    GcpSummaryClient.IsValidEndpoint(config.gcpIngestUrl) &&
                    config.gcpBuildNo > 0 && config.gcpBuildNo <= 999999999 &&
                    config.gcpSampleBps >= 0 && config.gcpSampleBps <= 10000)
                {
                    _gcp ??= new GcpSummaryClient(config.gcpIngestUrl, config.gcpBuildNo, config.gcpSampleBps);
                    _releaseBackend = TelemetryBackend.Gcp;
                }
                return;
            }
#endif
            if (config == null)
                return;

#if DEVELOPMENT_BUILD && !UNITY_EDITOR
            // Keep the local writer, but never create an uploader for this player, even with Inspector/Configure credentials.
            if (config.disableDevelopmentUpload) _uploadEnabled = false;
#endif
            ApplyFallback(config.serverUrl, config.uploadKey, ConfigSource.BuildConfig);
            if (!string.IsNullOrWhiteSpace(config.posthogApiKey) && string.IsNullOrWhiteSpace(_posthogApiKey))
                _posthogApiKey = config.posthogApiKey.Trim();
            if (!string.IsNullOrWhiteSpace(config.posthogHost)
                && (string.IsNullOrWhiteSpace(_posthogHost) || _posthogHost == PostHogClient.DefaultHost))
                _posthogHost = config.posthogHost.Trim();
            if (!_releaseBackendExplicit && TryParseBackend(config.releaseBackend, out TelemetryBackend parsed))
            {
                _releaseBackend = parsed;
                _releaseBackendExplicit = true;
                _backendSource = ConfigSource.BuildConfig;
            }
            if (!_localRetentionExplicit && config.localRetentionDays > 0)
                _localRetentionDays = config.localRetentionDays;
            if (!_localMaxSizeExplicit && config.localMaxSizeMegabytes > 0)
                _localMaxSizeMegabytes = config.localMaxSizeMegabytes;
        }

        private static bool TryParseBackend(string value, out TelemetryBackend backend)
        {
            if (string.Equals(value, "gcp", StringComparison.OrdinalIgnoreCase))
            {
                backend = TelemetryBackend.Gcp;
                return true;
            }
            if (string.Equals(value, "local", StringComparison.OrdinalIgnoreCase))
            {
                backend = TelemetryBackend.Local;
                return true;
            }
            if (string.Equals(value, "posthog", StringComparison.OrdinalIgnoreCase))
            {
                backend = TelemetryBackend.PostHog;
                return true;
            }
            if (string.Equals(value, "disabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase))
            {
                backend = TelemetryBackend.Disabled;
                return true;
            }
            if (string.Equals(value, "logkit", StringComparison.OrdinalIgnoreCase))
            {
                backend = TelemetryBackend.LogKit;
                return true;
            }
            backend = TelemetryBackend.PostHog;
            return false;
        }

        private static bool IsFileLoggingBackend(TelemetryBackend backend) =>
            backend == TelemetryBackend.LogKit || backend == TelemetryBackend.Local;

        private TelemetryBackend ResolveActiveBackend()
        {
            if (_gcpBuild)
                return _gcp != null && _releaseBackend == TelemetryBackend.Gcp ? TelemetryBackend.Gcp : TelemetryBackend.Disabled;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            return TelemetryBackend.LogKit;
#else
            if (_releaseBackend == TelemetryBackend.Gcp || _releaseBackend == TelemetryBackend.Disabled)
                return TelemetryBackend.Disabled;
            // Local 모드는 외부 전송이 0바이트인 순수 로컬 진단 모드이므로 외부 텔레메트리 동의 상태와 무관하게 동작한다.
            if (_releaseBackend == TelemetryBackend.Local)
                return TelemetryBackend.Local;
            if (!ReadTelemetryEnabled(_requireConsentInRelease))
                return TelemetryBackend.Disabled;
            if (_releaseBackend == TelemetryBackend.PostHog)
            {
                if (!string.IsNullOrWhiteSpace(_posthogApiKey))
                    return TelemetryBackend.PostHog;
                return TelemetryBackend.Disabled;
            }
            return TelemetryBackend.LogKit;
#endif
        }

#if !UNITY_EDITOR && !DEVELOPMENT_BUILD
        private void TryActivatePostHogAfterConsent()
        {
            lock (_stateLock)
            {
                if (_gcpBuild || !_bootstrapped || _quitFlushTriggered || _activeBackend != TelemetryBackend.Disabled)
                    return;
                if (_releaseBackend != TelemetryBackend.PostHog || string.IsNullOrWhiteSpace(_posthogApiKey))
                    return;

                _sessionStartTimeUtc = DateTime.UtcNow;
                string distinctId = GetOrCreateAnonymousId();
                PostHogClient client = new PostHogClient(
                    _posthogHost,
                    _posthogApiKey,
                    distinctId,
                    _sessionId,
                    _sessionHeader.appVersion,
                    _sessionHeader.unityVersion,
                    _sessionHeader.platform,
                    _requestTimeoutSeconds,
                    _maxReleaseEventsPerSession,
                    _maxReleaseExceptionsPerSession,
                    RecordUpload);
                _postHogClient = client;
                _activeBackend = TelemetryBackend.PostHog;
                client.EnqueueSessionStart(_currentSceneName);
                client.Start();
            }
        }
#endif

        private void ApplyFallback(string url, string key, ConfigSource source)
        {
            if (string.IsNullOrWhiteSpace(_apiKey) && !string.IsNullOrWhiteSpace(key))
            {
                _apiKey = key;
                _keySource = source;
            }
            if (_urlSource == ConfigSource.Default && !string.IsNullOrWhiteSpace(url))
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                _developmentServerUrl = url;
#else
                _releaseServerUrl = url;
#endif
                _urlSource = source;
            }
        }

        private ConfigSource GetConfigSource()
        {
            if (_activeBackend != TelemetryBackend.LogKit)
                return _backendSource;
            ConfigSource source = _urlSource > _keySource ? _urlSource : _keySource;
            return !_uploadEnabled && source < ConfigSource.EditorLocal ? ConfigSource.EditorLocal : source;
        }

        /// <summary>
        /// Configure로 기동 전에 넣은 설정을 소비해 필드에 적용한다.
        /// 초기화 때 호출하며, 소비 후 오버라이드는 비워진다.
        /// </summary>
        private void ConsumeStartupOverrides()
        {
            Overrides overrides = _overrides;
            _overrides = null;
            if (overrides == null)
                return;

            ApplyValues(overrides.DevelopmentServerUrl, overrides.ReleaseServerUrl, overrides.ApiKey,
                overrides.CaptureUnityLogs, overrides.FlushIntervalSeconds,
                overrides.UploadOnQuit, overrides.RetryPendingOnStartup, overrides.RequestTimeoutSeconds,
                overrides.UploadIntervalSeconds, overrides.FlushOnPause);
            ApplyPostHogValues(overrides.PostHogApiKey, overrides.PostHogHost, overrides.CaptureReleaseExceptions,
                overrides.MaxReleaseEventsPerSession, overrides.MaxReleaseExceptionsPerSession, overrides.ReleaseBackend,
                overrides.RequireConsentInRelease);
            ApplyLocalValues(overrides.LocalRetentionDays, overrides.LocalMaxSizeMegabytes, overrides.RecordEnvironmentInfo,
                overrides.RecordPerformanceDiagnostics, overrides.PerformanceSampleIntervalSeconds,
                overrides.ScrubSensitiveInfoInLocalLogs, overrides.WriteLocalSummaryReport, null);
        }

        /// <summary>
        /// 제품 분석용 요약 이벤트를 기록한다.
        /// 개발/에디터 빌드에서는 LogKit 서버에 Event 카테고리로 기록되고, 릴리스 빌드에서는 PostHog로 배치 전송된다.
        /// properties는 직렬화 가능한 객체나 JSON 객체 문자열을 받는다.
        /// </summary>
        public static void Track(string eventName, object properties = null)
        {
            if (_gcpBuild || string.IsNullOrWhiteSpace(eventName))
                return;

            string json = string.Empty;
            if (properties != null)
            {
                try
                {
                    json = properties is string text ? text : JsonUtility.ToJson(properties);
                }
                catch
                {
                    json = string.Empty;
                }
            }
            TrackJson(eventName, json);
        }

        /// <summary>
        /// JSON 객체 문자열을 그대로 담아 제품 분석 이벤트를 기록한다(StringBuilder 직렬화 등 할당 최소화용).
        /// 개발/에디터에서는 LogKit에 기록되고 릴리스에서는 PostHog로 전송된다.
        /// </summary>
        public static void TrackJson(string eventName, string propertiesJson)
        {
            if (_gcpBuild || string.IsNullOrWhiteSpace(eventName) || _quitting)
                return;

            GameLogger logger = _instance;
            if (ReferenceEquals(logger, null))
            {
                lock (_configLock)
                {
                    logger = _instance;
                    if (ReferenceEquals(logger, null))
                    {
                        if (!_quitting && _preInitEvents.Count < PRE_INIT_EVENTS_CAPACITY)
                            _preInitEvents.Enqueue((eventName.Trim(), propertiesJson ?? string.Empty));
                        return;
                    }
                }
            }

            if (logger._quitFlushTriggered)
                return;

            if (logger._activeBackend == TelemetryBackend.PostHog)
            {
                logger._postHogClient?.EnqueueCustomEvent(eventName, logger._currentSceneName, propertiesJson);
                return;
            }

            if (IsFileLoggingBackend(logger._activeBackend))
            {
                Submit(new LogEntry
                {
                    timestampUtc = DateTime.UtcNow.ToString("o"),
                    level = LEVEL_INFO,
                    category = EVENT_CATEGORY,
                    message = eventName.Trim(),
                    dataJson = propertiesJson ?? string.Empty,
                    stackTrace = string.Empty
                }, false);
            }
        }

        /// <summary>
        /// 정보 수준의 구조화 로그를 기록한다.
        /// category와 message를 사용하며, 세션 큐에 LogEntry를 쌓는다.
        /// </summary>
        public static void Info(string category, string message) => EnqueueManual(LEVEL_INFO, category, message, null, false);

        /// <summary>
        /// 경고 수준의 구조화 로그를 기록한다.
        /// category와 message를 사용하며, 세션 큐에 LogEntry를 쌓는다.
        /// </summary>
        public static void Warn(string category, string message) => EnqueueManual(LEVEL_WARNING, category, message, null, false);

        /// <summary>
        /// 오류 수준의 구조화 로그를 기록한다.
        /// category와 message를 사용하며, 호출 스택트레이스를 함께 남긴다.
        /// </summary>
        public static void Error(string category, string message) => EnqueueManual(LEVEL_ERROR, category, message, null, true);

        public static void Info(string category, string message, object data) => Data(LEVEL_INFO, category, message, data);
        public static void Warn(string category, string message, object data) => Data(LEVEL_WARNING, category, message, data);
        public static void Error(string category, string message, object data) => Data(LEVEL_ERROR, category, message, data);
        public static MeasureScopeToken MeasureScope(string key, bool milliseconds = true) => new MeasureScopeToken(key, milliseconds);
        public static CategoryLogger For(string category) => new CategoryLogger(category);

        public static LogKitStatusSnapshot GetStatusSnapshot()
        {
            lock (_configLock)
            {
                if (_gcpBuild && _gcp != null)
                {
                    var state = _gcp.Snapshot();
                    return new LogKitStatusSnapshot
                    {
                        isInitialized = true, activeBackend = "Gcp", configSource = "BuildConfig",
                        serverUrl = state.url, hasApiKey = false, sessionId = "", logDirectory = "",
                        uploadEnabled = state.enabled, sentParts = state.code == 202 ? 1 : 0,
                        lastHttpStatusCode = state.code, lastUploadStatus = state.status,
                        lastError = "", lastUploadUtc = ""
                    };
                }
                GameLogger logger = _instance;
                if (ReferenceEquals(logger, null))
                    return new LogKitStatusSnapshot
                    {
                        queuedEntries = _preInitQueue.Count, configSource = "Default", serverUrl = DEFAULT_SERVER_URL,
                        lastUploadStatus = "None", sessionId = string.Empty, lastError = string.Empty,
                        lastUploadUtc = string.Empty, logDirectory = string.Empty, activeBackend = ActiveBackend.ToString()
                    };
                lock (logger._stateLock)
                lock (logger._queueLock)
                {
                    bool isPostHog = logger._activeBackend == TelemetryBackend.PostHog;
                    bool isLocal = logger._activeBackend == TelemetryBackend.Local;
                    bool isDisabled = logger._activeBackend == TelemetryBackend.Disabled;
                    PostHogClient ph = logger._postHogClient;
                    return new LogKitStatusSnapshot
                    {
                        isInitialized = logger._bootstrapped,
                        sessionId = logger._sessionId,
                        serverUrl = isLocal || isDisabled ? string.Empty : (isPostHog ? (ph != null ? ph.EndpointUrl : PostHogClient.NormalizeHost(logger._posthogHost) + "/batch/") : logger.ResolveServerUrl()),
                        configSource = logger.GetConfigSource().ToString(),
                        hasApiKey = isLocal || isDisabled ? false : (isPostHog ? !string.IsNullOrWhiteSpace(logger._posthogApiKey) : !string.IsNullOrWhiteSpace(logger._apiKey)),
                        uploadEnabled = isLocal || isDisabled ? false : (isPostHog ? ph != null : logger._uploadEnabled),
                        queuedEntries = isPostHog ? (ph != null ? ph.QueuedCount : 0) : logger._queue.Count,
                        sentParts = isLocal || isDisabled ? 0 : logger._sentParts,
                        lastHttpStatusCode = isLocal || isDisabled ? 0 : logger._lastHttpStatusCode,
                        lastUploadStatus = isLocal ? "LocalOnly" : (isDisabled ? "Disabled" : (isPostHog || logger._uploadEnabled ? logger._lastUploadStatus : "Disabled")),
                        lastError = logger._lastError,
                        lastUploadUtc = isLocal || isDisabled ? string.Empty : logger._lastUploadUtc,
                        logDirectory = isPostHog || isDisabled ? string.Empty : logger._logDirectory,
                        activeBackend = logger._activeBackend.ToString()
                    };
                }
            }
        }

        private void RecordUpload(UploadOutcome outcome)
        {
            bool unauthorized = outcome.statusCode == 401 || outcome.statusCode == 403;
            lock (_stateLock)
            {
                if (outcome.result == UploadResult.Success) _sentParts++;
                _lastHttpStatusCode = outcome.statusCode;
                _lastUploadStatus = unauthorized ? "Unauthorized" : outcome.result.ToString();
                _lastError = outcome.error;
                _lastUploadUtc = DateTime.UtcNow.ToString("o");
            }
            if (unauthorized && ReferenceEquals(_instance, this) && Interlocked.Exchange(ref _authWarned, 1) == 0)
            {
                string reason = outcome.statusCode == 401 ? "401: 업로드 키가 일치하지 않거나 서버 ApiKey가 비어 있습니다."
                    : "403: 업로드 키 대신 열람 키를 사용했는지 확인하세요.";
                Debug.LogWarning("[LogKit] " + reason + " Tools > LogKit > 설정 및 상태에서 업로드 키를 확인하세요.");
            }
        }

        /// <summary>
        /// 부가 데이터를 포함한 로그를 기록한다.
        /// level·category·message·data를 사용하며, data는 문자열 또는 JsonUtility로 직렬화 가능한 객체여야 한다.
        /// </summary>
        public static void Data(string level, string category, string message, object data)
        {
            EnqueueManual(level, category, message, data, level == LEVEL_ERROR);
        }

        /// <summary>
        /// 지표 카운터를 1 늘린다. 발생 횟수 집계에 쓴다.
        /// </summary>
        public static void Count(string key) => Count(key, 1L);

        /// <summary>
        /// 플레이 지표 카운터를 weight만큼 늘린다. 데미지 총량처럼 한 사건의 크기가 1보다 클 때 쓴다.
        /// </summary>
        public static void Count(string key, long weight)
        {
            if (string.IsNullOrEmpty(key) || weight <= 0)
                return;
            GameLogger logger = GetMetricLogger(key, weight, 0);
            if (ReferenceEquals(logger, null) || logger._quitFlushTriggered)
                return;

            MetricAccumulator accumulator = logger._metrics.GetOrAdd(key, _ => new MetricAccumulator());
            Interlocked.Add(ref accumulator.count, weight);
            Interlocked.Exchange(ref logger._metricsDirty, 1);
        }

        /// <summary>
        /// 값을 하나 기록해 지표의 횟수와 합계를 함께 늘린다.
        /// 횟수와 평균을 같이 보고 싶은 값에 쓴다.
        /// </summary>
        public static void Measure(string key, double value)
        {
            if (string.IsNullOrEmpty(key) || double.IsNaN(value) || double.IsInfinity(value))
                return;
            GameLogger logger = GetMetricLogger(key, 1, value);
            if (ReferenceEquals(logger, null) || logger._quitFlushTriggered)
                return;

            MetricAccumulator accumulator = logger._metrics.GetOrAdd(key, _ => new MetricAccumulator());
            lock (accumulator)
            {
                Interlocked.Increment(ref accumulator.count);
                accumulator.sum += value;
            }
            Interlocked.Exchange(ref logger._metricsDirty, 1);
        }

        private static GameLogger GetMetricLogger(string key, long count, double value)
        {
            if (_gcpBuild) return null;
            GameLogger logger = _instance;
            if (!ReferenceEquals(logger, null)) return logger;
            lock (_configLock)
            {
                logger = _instance;
                if (ReferenceEquals(logger, null) && !_quitting)
                {
                    if (!_preInitMetrics.TryGetValue(key, out MetricAccumulator accumulator))
                        _preInitMetrics[key] = accumulator = new MetricAccumulator();
                    accumulator.count += count;
                    accumulator.sum += value;
                }
                return logger;
            }
        }

        void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            DontDestroyOnLoad(gameObject);
            InitializeLogger();
        }

        void OnEnable()
        {
            if (_instance != this || _quitFlushTriggered) return;
            _captureActive = true;
            StartWorkers();
            Application.wantsToQuit += OnWantsToQuit;
    #if UNITY_EDITOR
            EditorApplication.quitting += OnEditorQuitting;
    #endif
        }

        void OnDisable()
        {
            _captureActive = false;
            Application.wantsToQuit -= OnWantsToQuit;
    #if UNITY_EDITOR
            EditorApplication.quitting -= OnEditorQuitting;
    #endif
            StopWorkers(500);
            // 종료 경로에서 이미 비우고 업로드를 시작했으면 다시 쓰지 않는다.
            // 업로드가 지운 지표 파일이 다시 만들어져 짝 없는 .metrics.json이 남는 것을 막는다.
            if (!_quitFlushTriggered)
                FlushQueue();
        }

        void Update()
        {
            if (_gcpBuild) return;
            Scene activeScene = SceneManager.GetActiveScene();
            if (activeScene.IsValid())
                _currentSceneName = activeScene.name;

            float dt = Time.unscaledDeltaTime;
            if (_activeBackend == TelemetryBackend.Local && _performanceSampler != null)
            {
                _performanceSampler.RecordFrame(dt);
                if (_performanceSampler.TryConsumeWindow(out string windowJson))
                {
                    EnqueueLocalDiagnosticEntry(PERF_CATEGORY, "window", windowJson);
                }
            }

            _flushTimer += dt;
            if (_flushTimer < _flushIntervalSeconds)
                return;

            _flushTimer = 0f;
            if (_workers != null) WorkerRun.Signal(_workers.WriterSignal);
        }

        void OnApplicationQuit()
        {
            if (_instance != this) return;
            _quitting = true;
            TriggerQuitFlush(FALLBACK_WAIT_MILLISECONDS);
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused)
            {
                _performanceSampler?.OnApplicationResumed();
                return;
            }
            if (_flushOnPause && _bootstrapped && !_quitting)
                FlushNowInternal(PAUSE_FLUSH_TIMEOUT_MILLISECONDS);
        }

        /// <summary>
        /// 지금까지 쌓인 로그를 파일에 쓰고 서버로 보낸다. 메인 메뉴 전환 등 세션 중간의 중요한 순간에 호출한다.
        /// 전송은 백그라운드에서 하고 timeoutMilliseconds까지만 기다린다. 시간이 지나도 보내지 못한 로그는 다음 주기에 이어서 보낸다.
        /// 로그 큐를 파일에 쓰는 부분은 호출한 스레드에서 실행하므로, 로딩 화면처럼 잠깐 멈춰도 되는 자리에서 부른다.
        /// </summary>
        /// <param name="timeoutMilliseconds">전송을 기다릴 최대 시간(밀리초). 0이면 기다리지 않는다.</param>
        public static void FlushNow(int timeoutMilliseconds = DEFAULT_FLUSH_TIMEOUT_MILLISECONDS)
        {
            GameLogger logger = _instance;
            if (logger == null || !logger._bootstrapped || _quitting)
                return;
            logger.FlushNowInternal(timeoutMilliseconds);
        }

        /// <summary>
        /// 큐를 파일에 쓰고 현재 세션 파일의 새 항목을 백그라운드 스레드에서 보낸다. 지정 시간까지만 기다린다.
        /// timeoutMilliseconds를 입력으로 받으며, 전송 실패는 삼켜서 게임을 멈추지 않는다.
        /// </summary>
        private void FlushNowInternal(int timeoutMilliseconds)
        {
            if (_quitFlushTriggered) return;
            if (_activeBackend == TelemetryBackend.PostHog)
            {
                _postHogClient?.FlushNow(timeoutMilliseconds);
                return;
            }
            if (_activeBackend == TelemetryBackend.Local)
            {
                FlushQueue();
                return;
            }
            if (_activeBackend != TelemetryBackend.LogKit)
                return;

            FlushQueue();

            LogUploader uploader = _uploader;
            LogShipper shipper = _shipper;
            if (uploader == null || shipper == null)
                return;

            // Ship은 내부 락으로 주기 전송과 직렬화되므로 여기서 동시에 불러도 안전하다.
            Thread thread = new Thread(() =>
            {
                try
                {
                    shipper.Ship(uploader, false, false);
                }
                catch
                {
                    // 실패한 항목은 진행 위치가 남아 다음 주기에 다시 보낸다.
                }
            }) { IsBackground = true, Name = "LogKit.FlushNow" };
            thread.Start();

            if (timeoutMilliseconds > 0)
                thread.Join(timeoutMilliseconds);
        }

        void OnDestroy()
        {
            if (_instance == this)
            {
                if (!_quitFlushTriggered)
                {
                    _quitFlushTriggered = true;
                    if (_activeBackend == TelemetryBackend.PostHog)
                    {
                        _postHogClient?.StopAndFlush(0);
                    }
                    else if (_activeBackend == TelemetryBackend.Local)
                    {
                        FinalizeLocalDiagnostics(endedCleanly: false);
                        FlushQueue();
                        if (_writeLocalSummaryReport)
                            WriteLocalSummaryReportSafe(endedCleanly: false);
                        _writer?.ReleaseLock();
                    }
                    else if (_writer != null)
                    {
                        FlushQueue();
                        if (_shipper != null) _shipper.ReleaseWhenIdle(_writer);
                        else _writer.ReleaseLock();
                    }
                }
                DisposePerformanceSampler();
                lock (_configLock) _instance = null;
            }
            else
            {
                DisposePerformanceSampler();
            }
        }

        /// <summary>
        /// 로거를 초기화한다.
        /// 세션 ID, 로그 디렉터리, 전송기, 파일 기록 워커와 주기 전송 워커를 준비하며, 기동 재전송을 시작한다. 중복 호출은 무시한다.
        /// </summary>
        private void InitializeLogger()
        {
            if (_bootstrapped)
                return;

            _sessionId = CreateSessionId();
            _sessionStartTimeUtc = DateTime.UtcNow;
            _sessionStartedAtUtc = _sessionStartTimeUtc.ToString("o");
            // Application.version 등은 메인 스레드에서만 읽을 수 있으므로 헤더를 여기서 미리 만든다.
            // 세션 파일은 워커 스레드가 처음 만들 수 있다.
            _sessionHeader = new LogSessionHeader
            {
                sessionId = _sessionId,
                startedAtUtc = _sessionStartedAtUtc,
                appVersion = Application.version,
                unityVersion = Application.unityVersion,
                isEditor = Application.isEditor,
                platform = Application.platform.ToString()
            };
            _logDirectory = Path.Combine(Application.persistentDataPath, LOG_DIRECTORY_NAME);
            Scene activeScene = SceneManager.GetActiveScene();
            _currentSceneName = activeScene.IsValid() ? activeScene.name : string.Empty;

            lock (_configLock)
            {
                if (ResolveServerUrl() != DEFAULT_SERVER_URL) _urlSource = ConfigSource.Inspector;
                if (!string.IsNullOrWhiteSpace(_apiKey)) _keySource = ConfigSource.Inspector;
                if (_releaseBackend != TelemetryBackend.PostHog) _backendSource = ConfigSource.Inspector;
                ConsumeStartupOverrides();
#if UNITY_EDITOR
                LogKitLocalConfig local = LogKitLocalConfig.Load();
                if (local != null)
                {
                    _uploadEnabled = local.uploadInEditor;
                    ApplyFallback(local.serverUrl, local.apiKey, ConfigSource.EditorLocal);
                }
                ApplyFallback(Environment.GetEnvironmentVariable("LOGKIT_SERVER_URL"),
                    Environment.GetEnvironmentVariable("LOGKIT_UPLOAD_KEY"), ConfigSource.EditorEnv);
#endif
                ApplyBuildConfig();
                _activeBackend = ResolveActiveBackend();
                if (_gcpBuild) _preInitMetrics.Clear();

                foreach (var pair in _preInitMetrics) _metrics[pair.Key] = pair.Value;
                if (_preInitMetrics.Count != 0) _metricsDirty = 1;
                _preInitMetrics.Clear();

                if (IsFileLoggingBackend(_activeBackend))
                {
                    bool isLocal = _activeBackend == TelemetryBackend.Local;
                    if (isLocal)
                    {
                        _uploadEnabled = false;
                        _logDirectory = Path.Combine(Application.persistentDataPath, LOG_DIRECTORY_NAME, LOCAL_SUBDIRECTORY_NAME);
                        _sessionHeader.localOnly = true;
                        _lastLocalPruneUtc = DateTime.UtcNow;
                    }

                    _writer = new LogFileWriter(_logDirectory, _sessionId);
                    _shipper = isLocal ? null : new LogShipper(_writer.CurrentFilePath, RecordUpload);
                    while (_preInitQueue.Count > 0)
                    {
                        var pending = _preInitQueue.Dequeue();
                        if (pending.unity && !_captureUnityLogs) continue;
                        pending.entry.scene = _currentSceneName;
                        if (isLocal && _scrubSensitiveInfoInLocalLogs)
                            SanitizeEntry(pending.entry);
                        _queue.Enqueue(pending.entry);
                    }
                    while (_preInitEvents.Count > 0)
                    {
                        var ev = _preInitEvents.Dequeue();
                        LogEntry eventEntry = new LogEntry
                        {
                            timestampUtc = DateTime.UtcNow.ToString("o"),
                            level = LEVEL_INFO,
                            category = EVENT_CATEGORY,
                            scene = _currentSceneName,
                            message = ev.eventName,
                            dataJson = ev.propertiesJson,
                            stackTrace = string.Empty
                        };
                        if (isLocal && _scrubSensitiveInfoInLocalLogs)
                            SanitizeEntry(eventEntry);
                        _queue.Enqueue(eventEntry);
                    }

                    if (isLocal)
                    {
                        if (_recordEnvironmentInfo)
                        {
                            _environmentSnapshot = LogKitDiagnostics.CollectEnvironmentSnapshot();
                            _queue.Enqueue(new LogEntry
                            {
                                timestampUtc = _sessionStartedAtUtc,
                                level = LEVEL_INFO,
                                category = ENV_CATEGORY,
                                scene = _currentSceneName,
                                message = "environment",
                                dataJson = _environmentSnapshot.ToCompactJson(),
                                stackTrace = string.Empty
                            });
                        }
                        if (_recordPerformanceDiagnostics)
                        {
                            _performanceSampler = new LogKitDiagnostics.PerformanceSampler(_performanceSampleIntervalSeconds);
                        }
                    }
                }
                else if (_activeBackend == TelemetryBackend.PostHog)
                {
                    string distinctId = GetOrCreateAnonymousId();
                    _postHogClient = new PostHogClient(
                        _posthogHost,
                        _posthogApiKey,
                        distinctId,
                        _sessionId,
                        _sessionHeader.appVersion,
                        _sessionHeader.unityVersion,
                        _sessionHeader.platform,
                        _requestTimeoutSeconds,
                        _maxReleaseEventsPerSession,
                        _maxReleaseExceptionsPerSession,
                        RecordUpload);
                    _postHogClient.EnqueueSessionStart(_currentSceneName);
                    while (_preInitEvents.Count > 0)
                    {
                        var ev = _preInitEvents.Dequeue();
                        _postHogClient.EnqueueCustomEvent(ev.eventName, _currentSceneName, ev.propertiesJson);
                    }
                    while (_preInitQueue.Count > 0)
                    {
                        var pending = _preInitQueue.Dequeue();
                        if (_captureReleaseExceptions && (pending.entry.level == "Exception" || pending.entry.level == LEVEL_ERROR || pending.entry.level == "Assert"))
                        {
                            bool handled = !pending.unity;
                            string level = pending.entry.level == "Exception" ? "fatal" : "error";
                            _postHogClient.EnqueueException(pending.entry.category, pending.entry.message, pending.entry.stackTrace, level, _currentSceneName, handled);
                        }
                    }
                }
                else
                {
                    _preInitQueue.Clear();
                    _preInitEvents.Clear();
                }

                _bootstrapped = true;
                _captureActive = isActiveAndEnabled;
                _instance = this;
                RebuildUploader();
            }

            if (_activeBackend == TelemetryBackend.LogKit)
                RetryPendingUploads();
            else if (_activeBackend == TelemetryBackend.Local)
                PruneLocalLogsInBackground();
        }

        private static string GetOrCreateAnonymousId()
        {
            try
            {
                string existing = PlayerPrefs.GetString(ANONYMOUS_ID_PREF_KEY, string.Empty);
                if (!string.IsNullOrWhiteSpace(existing))
                    return existing;
                string created = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString(ANONYMOUS_ID_PREF_KEY, created);
                PlayerPrefs.Save();
                return created;
            }
            catch
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        private void StartWorkers()
        {
            if (!_bootstrapped) return;
            if (_activeBackend == TelemetryBackend.PostHog)
            {
                _postHogClient?.Start();
                return;
            }
            if (!IsFileLoggingBackend(_activeBackend) || _workers != null) return;
            WorkerRun run = _workers = new WorkerRun();
            _writerThread = new Thread(() => WriterLoop(run)) { IsBackground = true, Name = "LogKit.Writer" };
            _writerThread.Start();
            if (_activeBackend == TelemetryBackend.LogKit && _uploadEnabled)
                new Thread(() => ShipperLoop(run)) { IsBackground = true, Name = "LogKit.Shipper" }.Start();
        }

        /// <summary>
        /// 로거 인스턴스를 보장한다.
        /// 씬에 배치된 컴포넌트를 재사용하고 없으면 새로 만들며, Play 모드가 아니거나 종료 중이면 만들지 않는다.
        /// </summary>
        private static void EnsureInstance()
        {
            if (_quitting || !Application.isPlaying || _instance != null)
                return;

            GameLogger candidate = FindFirstObjectByType<GameLogger>();
            if (candidate != null)
            {
                DontDestroyOnLoad(candidate.gameObject);
                candidate.InitializeLogger();
                if (candidate.isActiveAndEnabled) candidate.StartWorkers();
                return;
            }

            GameObject host = new GameObject("LogKit");
            host.AddComponent<GameLogger>();
        }

        private static void CaptureUnityLog(string condition, string stackTrace, LogType type)
        {
            if (_gcpBuild) return;
            GameLogger logger = _instance;
            if (_quitting)
                return;

            if (!ReferenceEquals(logger, null))
            {
                if (!logger._captureActive)
                    return;
                if (logger._activeBackend == TelemetryBackend.Disabled)
                    return;
                if (logger._activeBackend == TelemetryBackend.PostHog)
                {
                    if (!logger._captureReleaseExceptions)
                        return;
                    if (type != LogType.Exception && type != LogType.Error && type != LogType.Assert)
                        return;
                    string exType = type == LogType.Exception ? "UnityException" : (type == LogType.Assert ? "UnityAssert" : "UnityError");
                    string level = type == LogType.Exception ? "fatal" : "error";
                    logger._postHogClient?.EnqueueException(exType, condition, stackTrace, level, logger._currentSceneName, handled: false);
                    return;
                }
                if (!logger._captureUnityLogs)
                    return;
            }

            bool isError = type == LogType.Error || type == LogType.Assert || type == LogType.Exception;
            Submit(new LogEntry
            {
                timestampUtc = DateTime.UtcNow.ToString("o"),
                level = MapLevel(type),
                category = UNITY_CATEGORY,
                message = condition ?? string.Empty,
                dataJson = string.Empty,
                stackTrace = isError ? stackTrace ?? string.Empty : string.Empty
            }, true);
        }

        private bool OnWantsToQuit()
        {
            TriggerQuitFlush(QUIT_WAIT_MILLISECONDS);
            return true;
        }

    #if UNITY_EDITOR
        void OnEditorQuitting()
        {
            TriggerQuitFlush(0);
        }
    #endif

        /// <summary>
        /// 수동 로그를 큐에 넣는다.
        /// 초기화 전에는 첫 씬에서 발생한 항목을 임시 큐에 보관한다.
        /// </summary>
        private static void EnqueueManual(string level, string category, string message, object data, bool captureStackTrace)
        {
            string dataJson = string.Empty;
            if (data != null)
            {
                try
                {
                    dataJson = data is string text ? text : JsonUtility.ToJson(data);
                }
                catch
                {
                    // 직렬화할 수 없는 data는 빈 값으로 둔다.
                    dataJson = string.Empty;
                }
            }

            Submit(new LogEntry
            {
                timestampUtc = DateTime.UtcNow.ToString("o"),
                level = level,
                category = string.IsNullOrEmpty(category) ? UNITY_CATEGORY : category,
                message = message ?? string.Empty,
                dataJson = dataJson,
                stackTrace = captureStackTrace ? Environment.StackTrace : string.Empty
            }, false);
        }

        /// <summary>
        /// 로그 항목을 큐에 추가한다.
        /// entry를 사용하며, 세션당 기록량 상한은 없다. 종료 플러시 이후 항목은 버린다.
        /// </summary>
        private static void Submit(LogEntry entry, bool unity)
        {
            if (_gcpBuild) return;
            GameLogger logger = _instance;
            if (ReferenceEquals(logger, null))
            {
                lock (_configLock)
                {
                    logger = _instance;
                    if (ReferenceEquals(logger, null))
                    {
                        if (_quitting) return;
                        if (_preInitQueue.Count == PRE_INIT_CAPACITY) _preInitQueue.Dequeue();
                        _preInitQueue.Enqueue((entry, unity));
                        return;
                    }
                }
            }
            if (logger._activeBackend == TelemetryBackend.Disabled) return;
            if (logger._activeBackend == TelemetryBackend.PostHog)
            {
                if (!unity && logger._captureReleaseExceptions && (entry.level == LEVEL_ERROR || entry.level == "Exception"))
                {
                    logger._postHogClient?.EnqueueException(entry.category, entry.message, entry.stackTrace, "error", logger._currentSceneName, handled: true);
                }
                return;
            }
            if (unity && (!logger._captureActive || !logger._captureUnityLogs)) return;
            if (logger._activeBackend == TelemetryBackend.Local && logger._scrubSensitiveInfoInLocalLogs)
                SanitizeEntry(entry);
            entry.scene = logger._currentSceneName;
            lock (logger._queueLock)
                if (!logger._quitFlushTriggered) logger._queue.Enqueue(entry);
        }

        /// <summary>큐에 대기 중인 항목이 있는지 확인한다. 워커 종료 조건 판단에 쓴다.</summary>
        private bool HasQueuedEntries()
        {
            lock (_queueLock)
            {
                return _queue.Count > 0;
            }
        }

        /// <summary>
        /// 큐의 모든 항목을 꺼내 목록으로 반환한다.
        /// 큐 비움 결과를 반환하며, 비어 있으면 빈 목록을 반환한다.
        /// </summary>
        private List<LogEntry> DrainQueue()
        {
            lock (_queueLock)
            {
                List<LogEntry> drained = new List<LogEntry>(_queue.Count);
                while (_queue.Count > 0)
                    drained.Add(_queue.Dequeue());
                return drained;
            }
        }

        /// <summary>
        /// 큐의 항목과 지표 스냄샷을 세션 파일에 기록한다.
        /// 메인 스레드 종료 경로의 마지막 비움에 쓰며, 평소에는 워커 스레드가 같은 경로로 기록한다.
        /// </summary>
        private void FlushQueue()
        {
            if (!IsFileLoggingBackend(_activeBackend) || _writer == null)
                return;
            lock (_stateLock)
            {
                bool dirty = Interlocked.Exchange(ref _metricsDirty, 0) != 0;
                if (!dirty && !HasQueuedEntries()) return;
                try
                {
                    EnsureSessionFile();
                    _writer.AppendEntries(DrainQueue());
                    if (dirty) _writer.WriteMetrics(SnapshotMetrics());
                    if (_activeBackend == TelemetryBackend.Local
                        && (DateTime.UtcNow - _lastLocalPruneUtc).TotalSeconds >= LOCAL_PRUNE_INTERVAL_SECONDS)
                    {
                        _lastLocalPruneUtc = DateTime.UtcNow;
                        LogFileWriter.PruneLocalLogs(_logDirectory, _sessionId, _localRetentionDays, MaxLocalTotalBytes());
                    }
                }
                catch
                {
                    if (dirty) Interlocked.Exchange(ref _metricsDirty, 1);
                }
            }
        }

        /// <summary>
        /// 파일 기록 워커 루프를 돈다.
        /// 신호 또는 폴링 주기에 큐와 변경 지표를 기록한다. 종료 시 호출자가 마지막으로 비운다.
        /// </summary>
        private void WriterLoop(WorkerRun run)
        {
            while (run.Wait(run.WriterSignal, WRITER_SIGNAL_POLL_MILLISECONDS))
                FlushQueue();
        }

        /// <summary>
        /// 파일 기록 워커를 멈춘다.
        /// 대기 시간을 입력으로 사용하며, 종료 요청 후 큐가 빌 때까지 최대 그 시간만 기다린다.
        /// </summary>
        private void StopWorkers(int joinMilliseconds)
        {
            WorkerRun run = _workers;
            if (run == null) return;
            _workers = null;
            run.Stopped = true;
            WorkerRun.Signal(run.WriterSignal);
            WorkerRun.Signal(run.ShipperSignal);
            _writerThread.Join(joinMilliseconds);
            _writerThread = null;
        }

        /// <summary>
        /// 주기 전송 워커 루프를 돈다.
        /// 전송 주기마다 현재 세션 파일에서 아직 보내지 않은 줄을 서버로 보낸다. 실패하면 다음 주기에 이어서 보낸다.
        /// 서버가 내용을 거부하면 이 세션의 주기 전송을 멈추고, 마무리는 종료 경로가 맡는다.
        /// </summary>
        private void ShipperLoop(WorkerRun run)
        {
            int authDelay = 0;
            while (!run.Stopped)
            {
                float interval = _uploadIntervalSeconds;
                int wait = interval > 0 ? (int)Math.Min(int.MaxValue, Math.Max(1, interval * 1000.0)) : 1000;
                if (!run.Wait(run.ShipperSignal, authDelay > 0 ? authDelay : wait)) break;
                if (_uploadIntervalSeconds <= 0f) continue;

                try
                {
                    if (_shipper.Ship(_uploader, false, false, out int statusCode) == ShipResult.Rejected)
                        break;
                    authDelay = statusCode == 401 || statusCode == 403
                        ? (authDelay == 0 ? 5000 : Math.Min(60000, authDelay * 2)) : 0;
                }
                catch
                {
                    // 전송 실패는 다음 주기에 다시 시도한다.
                }
            }
        }

        /// <summary>
        /// 누적된 지표를 스냄샷 배열로 복사한다.
        /// 입력값은 없으며, 워커·전송 스레드에서 안전하게 부를 수 있는 샘플 배열을 반환한다.
        /// </summary>
        private MetricSample[] SnapshotMetrics()
        {
            if (_metrics.IsEmpty)
                return new MetricSample[0];

            List<MetricSample> samples = new List<MetricSample>(_metrics.Count);
            foreach (KeyValuePair<string, MetricAccumulator> pair in _metrics)
            {
                MetricAccumulator accumulator = pair.Value;
                MetricSample sample = new MetricSample();
                lock (accumulator)
                {
                    sample.key = pair.Key;
                    sample.count = Interlocked.Read(ref accumulator.count);
                    sample.sum = accumulator.sum;
                }
                samples.Add(sample);
            }
            return samples.ToArray();
        }

        /// <summary>
        /// 세션 파일 작성기를 준비한다.
        /// 최초 호출에서 초기화 때 만든 세션 헤더로 로그 디렉터리에 파일을 생성한다.
        /// 워커 스레드에서도 불리므로 Unity API를 직접 호출하지 않는다. 상태 락 안에서 호출한다.
        /// </summary>
        private void EnsureSessionFile()
        {
            if (_sessionFileCreated)
                return;

            Directory.CreateDirectory(_logDirectory);
            _writer.WriteSession(_sessionHeader);
            _sessionFileCreated = true;
        }

        /// <summary>
        /// 종료 경로에서 워커를 마무리하고 현재 세션의 남은 로그를 마무리 전송한다.
        /// 전송 완료 대기 시간을 사용하며, 중복 호출은 한 번만 수행한다.
        /// </summary>
        private void TriggerQuitFlush(int waitMilliseconds)
        {
            if (_quitFlushTriggered)
                return;
            _quitFlushTriggered = true;

            if (_gcpBuild)
            {
                if (_uploadOnQuit) _gcp?.Submit();
                return;
            }

            if (_activeBackend == TelemetryBackend.PostHog)
            {
                PostHogClient client = _postHogClient;
                if (client != null)
                {
                    double durationSec = Math.Max(0.0, (DateTime.UtcNow - _sessionStartTimeUtc).TotalSeconds);
                    client.EnqueueSessionEnd(_currentSceneName, durationSec, endedCleanly: true, SnapshotMetrics());
                    client.StopAndFlush(Math.Min(waitMilliseconds, 2000));
                }
                return;
            }

            if (_activeBackend == TelemetryBackend.Local)
            {
                FinalizeLocalDiagnostics(endedCleanly: true);
                StopWorkers(QUIT_WRITER_JOIN_MILLISECONDS);
                FlushQueue();
                if (_writeLocalSummaryReport)
                    WriteLocalSummaryReportSafe(endedCleanly: true);
                DisposePerformanceSampler();
                _writer?.ReleaseLock();
                return;
            }

            if (_activeBackend != TelemetryBackend.LogKit)
                return;

            StopWorkers(QUIT_WRITER_JOIN_MILLISECONDS);
            FlushQueue();
            if (_writer == null) return;
            if (!_uploadEnabled || !_uploadOnQuit || !_sessionFileCreated)
            {
                if (_shipper != null) _shipper.ReleaseWhenIdle(_writer);
                else _writer.ReleaseLock();
                return;
            }

            StartUploadThread(new List<LogShipper> { _shipper }, true, waitMilliseconds);
        }

        private void EnqueueLocalDiagnosticEntry(string category, string message, string dataJson)
        {
            LogEntry entry = new LogEntry
            {
                timestampUtc = DateTime.UtcNow.ToString("o"),
                level = LEVEL_INFO,
                category = category,
                scene = _currentSceneName,
                message = message,
                dataJson = dataJson ?? string.Empty,
                stackTrace = string.Empty
            };
            lock (_queueLock)
                if (!_quitFlushTriggered) _queue.Enqueue(entry);
        }

        private void FinalizeLocalDiagnostics(bool endedCleanly)
        {
            try
            {
                LogKitDiagnostics.PerformanceSampler sampler = _performanceSampler;
                if (sampler == null)
                    return;
                string perfSummary = sampler.BuildSessionPerformanceCompactJson();
                LogEntry summaryEntry = new LogEntry
                {
                    timestampUtc = DateTime.UtcNow.ToString("o"),
                    level = LEVEL_INFO,
                    category = PERF_CATEGORY,
                    scene = _currentSceneName,
                    message = endedCleanly ? "summary" : "summary_partial",
                    dataJson = perfSummary,
                    stackTrace = string.Empty
                };
                lock (_queueLock)
                    _queue.Enqueue(summaryEntry);
            }
            catch
            {
                // 종료 요약 실패는 종료 절차를 막지 않는다.
            }
        }

        private void WriteLocalSummaryReportSafe(bool endedCleanly)
        {
            try
            {
                if (_writer == null)
                    return;
                double durationSec = Math.Max(0.0, (DateTime.UtcNow - _sessionStartTimeUtc).TotalSeconds);
                string reportJson = LogKitDiagnostics.BuildLocalSummaryReportJson(
                    _sessionHeader,
                    DateTime.UtcNow.ToString("o"),
                    durationSec,
                    endedCleanly,
                    _environmentSnapshot,
                    _performanceSampler,
                    SnapshotMetrics());
                _writer.WriteSummaryJson(reportJson);
            }
            catch
            {
                // 디스크 부족·권한 오류 시 요약 리포트 쓰기 실패를 삼켜 게임 종료를 막지 않는다.
            }
        }

        private void DisposePerformanceSampler()
        {
            LogKitDiagnostics.PerformanceSampler sampler = _performanceSampler;
            _performanceSampler = null;
            try { sampler?.Dispose(); }
            catch { }
        }

        private void PruneLocalLogsInBackground()
        {
            string dir = _logDirectory;
            string sessionId = _sessionId;
            int days = _localRetentionDays;
            long maxBytes = MaxLocalTotalBytes();
            Thread thread = new Thread(() => LogFileWriter.PruneLocalLogs(dir, sessionId, days, maxBytes))
            {
                IsBackground = true,
                Name = "LogKit.LocalPrune"
            };
            thread.Start();
        }

        private long MaxLocalTotalBytes()
        {
            return _localMaxSizeMegabytes > 0 ? (long)_localMaxSizeMegabytes * 1024L * 1024L : 0L;
        }

        private static void SanitizeEntry(LogEntry entry)
        {
            if (entry == null) return;
            if (!string.IsNullOrEmpty(entry.message))
                entry.message = LogSanitizer.ScrubSensitiveData(entry.message);
            if (!string.IsNullOrEmpty(entry.dataJson))
                entry.dataJson = LogSanitizer.ScrubSensitiveData(entry.dataJson);
            if (!string.IsNullOrEmpty(entry.stackTrace))
                entry.stackTrace = LogSanitizer.ScrubSensitiveData(entry.stackTrace);
        }

        /// <summary>
        /// 이전 세션이 다 보내지 못한 파일(크래시·전송 실패)을 이어서 보내고 정리한다.
        /// 보존 기간이 지난 파일은 먼저 삭제한다.
        /// </summary>
        private void RetryPendingUploads()
        {
            if (!_retryPendingOnStartup)
                return;

            try
            {
                LogFileWriter.PruneExpiredFiles(_logDirectory, PENDING_RETENTION_DAYS);
                if (!_uploadEnabled) return;
                List<LogShipper> shippers = new List<LogShipper>();
                foreach (string path in LogFileWriter.GetUploadableFilePaths(_logDirectory, _sessionId))
                    shippers.Add(new LogShipper(path, RecordUpload));
                StartUploadThread(shippers, false, 0);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// 세션 파일들의 마무리 전송을 백그라운드 스레드에서 수행한다.
        /// 정상 종료 여부를 사용하며, 대기 시간이 0보다 크면 그 시간만큼 종료를 늦춘다.
        /// </summary>
        private void StartUploadThread(List<LogShipper> shippers, bool endedCleanly, int waitMilliseconds)
        {
            if (shippers.Count == 0)
                return;

            LogUploader uploader = _uploader;
            if (uploader == null)
                return;

            // 종료 중에도 전송이 끝나도록 포그라운드 스레드로 실행한다.
            Thread thread = new Thread(() => FinishSessions(uploader, shippers, endedCleanly));
            thread.IsBackground = false;
            thread.Start();

            if (waitMilliseconds > 0)
                thread.Join(waitMilliseconds);
        }

        /// <summary>
        /// 세션 파일마다 남은 로그를 모두 보내고 결과에 따라 정리한다.
        /// 다 보냈으면 파일을 지우고, 서버가 거부했거나 읽을 수 없으면 corrupt로 격리하며,
        /// 통신이 실패하면 파일과 진행 위치를 남겨 다음 기동에 이어서 보낸다.
        /// </summary>
        private void FinishSessions(LogUploader uploader, List<LogShipper> shippers, bool endedCleanly)
        {
            foreach (LogShipper shipper in shippers)
            {
                FileStream recoveryLock = null;
                try
                {
                    if (!endedCleanly)
                    {
                        recoveryLock = LogFileWriter.TryAcquireSessionLock(shipper.FilePath);
                        if (recoveryLock == null) continue;
                    }
                    switch (shipper.Ship(uploader, true, endedCleanly))
                    {
                        case ShipResult.Sent:
                            shipper.DeleteFiles();
                            break;
                        case ShipResult.Rejected:
                            shipper.Quarantine();
                            break;
                    }
                }
                catch
                {
                    // 남은 파일은 다음 기동에 다시 시도된다.
                }
                finally
                {
                    if (endedCleanly) shipper.ReleaseWhenIdle(_writer);
                    else LogFileWriter.ReleaseSessionLock(recoveryLock);
                }
            }
        }

        /// <summary>
        /// 빌드 유형에 따라 서버 주소를 고른다.
        /// 에디터와 개발 빌드는 개발 주소를, 릴리스 빌드는 릴리스 주소를 반환하며 빈 값은 기본 주소로 대체한다.
        /// </summary>
        private string ResolveServerUrl()
        {
            string url = SelectUrl(_developmentServerUrl, _releaseServerUrl);
            return string.IsNullOrWhiteSpace(url) ? DEFAULT_SERVER_URL : url;
        }

        /// <summary>
        /// 에디터와 개발 빌드는 개발 주소를 사용한다.
        /// </summary>
        private static string SelectUrl(string development, string release)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            return development;
#else
            return release;
#endif
        }

        /// <summary>
        /// Unity LogType을 로그 수준 문자열로 바꾼다.
        /// type을 사용하며, 대응되는 수준 문자열을 반환한다.
        /// </summary>
        private static string MapLevel(LogType type)
        {
            switch (type)
            {
                case LogType.Warning:
                    return LEVEL_WARNING;
                case LogType.Error:
                    return LEVEL_ERROR;
                case LogType.Assert:
                    return "Assert";
                case LogType.Exception:
                    return "Exception";
                default:
                    return LEVEL_INFO;
            }
        }

        /// <summary>
        /// 세션 ID를 만든다.
        /// GUID 앞 8자와 UTC 시작 시각을 조합해 반환한다.
        /// </summary>
        private static string CreateSessionId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        }
    }
}
