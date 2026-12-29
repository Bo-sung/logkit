// LogKit Unity 계약 실행 드라이버.
//
// 이 파일은 로컬에서 직접 실행하지 않는다. server/tests/UnityContractTests.cs 가
// GUID 격리 임시 Unity 프로젝트를 만들고(Packages/manifest.json 에 com.team.logkit 를 file: 로 등록)
// Assets/Editor/ 아래로 이 파일과 BuildFailureProbe.cs 를 복사한 뒤
//   Unity.exe -batchmode -nographics -projectPath <temp> -executeMethod LogKitContractDriver.Run -logFile <log>
// 로 호출한다. -executeMethod 인자와 일치하도록 클래스는 이름공간 없이 전역 범위에 선언한다.
//
// 결과는 LOGKIT_CONTRACT_RESULT_PATH 에 JSON 리포트로 쓰고 EditorApplication.Exit(0|1) 로 끝낸다.
// 테스트용 값은 contract- 접두사와 LOGKIT_CONTRACT_PROBE_KEY 로 넘겨받는 더미 키만 쓴다.
// 운영에서 쓰는 키·프로젝트 별명은 이 파일에 등장하지 않는다.
//
// LogKit.Editor 어셈블리는 autoReferenced = false 이고 LogKitBuildStep·LogKitBuildConfig 는 internal 이라
// 컴파일 참조로 직접 닿지 않는다. 따라서 두 형식은 리플렉션으로 찾고, GameLogger(공개 API)는 직접 호출한다.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using LogKit;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Unity Editor 배치모드에서 LogKit 패키지의 계약(지표 입력 검증, 맵 캡처 직렬화, 빌드 단계의 비밀 파일 수명)을
/// 실제로 호출해 확인하고 JSON 리포트를 남기는 실행 드라이버.
/// </summary>
public static class LogKitContractDriver
{
    /// <summary>결과 JSON을 쓸 경로. xUnit 쪽에서 넘긴다.</summary>
    public const string ResultPathVariable = "LOGKIT_CONTRACT_RESULT_PATH";

    /// <summary>예외·로그에 키가 흘러나오지 않는지 확인할 더미 업로드 키의 환경변수 이름.</summary>
    public const string ProbeKeyVariable = "LOGKIT_CONTRACT_PROBE_KEY";

    /// <summary>LOGKIT_FAIL_BUILD_PROBE 의 값. "1"일 때만 BuildFailureProbe가 실패 경로를 재현한다.</summary>
    public const string FailProbeVariable = "LOGKIT_FAIL_BUILD_PROBE";

    private const string DefaultProbeKey = "contract-probe-key";
    private const string NonLocalHost = "contract-target.invalid";
    private const int DetailLimit = 220;

    private static readonly List<CheckResult> Checks = new List<CheckResult>();

    private static string _probeKey = DefaultProbeKey;

    /// <summary>리플렉션으로 만든 격리 로거. 실행 중에 GC 최종화 대상으로 만들지 않도록 끝까지 붙든다.</summary>
    private static object _isolatedLogger;

    /// <summary>Unity가 낸 로그 메시지 안의 더미 키 노출 횟수.</summary>
    private static int _capturedMessages;

    private static int _capturedLeaks;

    /// <summary>하나의 검증 항목(이름·합부·설명)을 리포트에 담는 직렬화 봉투.</summary>
    [Serializable]
    private sealed class CheckResult
    {
        public string name = string.Empty;
        public bool passed;
        public string detail = string.Empty;
    }

    /// <summary>드라이버 실행 결과를 통째로 담는 리포트.</summary>
    [Serializable]
    private sealed class ContractReport
    {
        public bool ok;
        public string driver = string.Empty;
        public string unityVersion = string.Empty;
        public string projectPath = string.Empty;
        public CheckResult[] checks = new CheckResult[0];
    }

    /// <summary>
    /// 맵 범위 JSON의 전선 규약. 대시보드가 JSON.parse로 읽는 필드 이름과 같게 유지한 거울형으로,
    /// 패키지의 private 메타데이터 형식을 직접 참조하지 않고도 왕복을 확인한다.
    /// 값은 JsonUtility 가 채우므로 이 파일에서 대입 문장이 없다(값 초기화로 그 사실을 밝혀 둔다).
    /// </summary>
    [Serializable]
    private sealed class BoundsWireShape
    {
        public string scene = string.Empty;
        public float minX = 0f;
        public float maxX = 0f;
        public float minZ = 0f;
        public float maxZ = 0f;
        public float cutHeight = 0f;
        public int resolution = 0;
        public string source = string.Empty;
    }

    /// <summary>-executeMethod 진입점. 모든 검사를 돌리고 결과를 디스크에 남긴 뒤 종료한다.</summary>
    public static void Run()
    {
        _probeKey = (Environment.GetEnvironmentVariable(ProbeKeyVariable) ?? string.Empty).Trim();
        if (_probeKey.Length == 0)
        {
            _probeKey = DefaultProbeKey;
        }

        Application.logMessageReceived += OnUnityLogMessage;
        try
        {
            RunGroup("measure", RunMeasureChecks);
            RunGroup("mapTopView", RunMapCaptureChecks);
            RunGroup("buildStep", RunBuildStepChecks);
            RunUnityDxChecks();
            Record("logging.noSecretInUnityLog", _capturedLeaks == 0,
                _capturedMessages + " messages captured, " + _capturedLeaks + " contained the probe key");
        }
        finally
        {
            Application.logMessageReceived -= OnUnityLogMessage;
            GC.KeepAlive(_isolatedLogger);
            _isolatedLogger = null;
        }

        int failed = 0;
        foreach (CheckResult check in Checks)
        {
            if (!check.passed)
            {
                failed++;
            }
        }

        ContractReport report = new ContractReport
        {
            ok = failed == 0,
            driver = "LogKitContractDriver",
            unityVersion = Application.unityVersion,
            projectPath = Application.dataPath,
            checks = Checks.ToArray(),
        };

        string reportPath = (Environment.GetEnvironmentVariable(ResultPathVariable) ?? string.Empty).Trim();
        if (reportPath.Length == 0)
        {
            Debug.LogError("[LogKitContract] " + ResultPathVariable + "가 비어 결과 리포트를 쓰지 못했습니다.");
            EditorApplication.Exit(1);
            return;
        }

        try
        {
            WriteReport(reportPath, report);
        }
        catch (Exception exception)
        {
            Debug.LogError("[LogKitContract] 리포트 쓰기 실패: " + exception.GetType().Name);
            EditorApplication.Exit(1);
            return;
        }

        Debug.Log("[LogKitContract] checks=" + Checks.Count + " failed=" + failed + " report=" + Path.GetFileName(reportPath));
        EditorApplication.Exit(failed == 0 ? 0 : 1);
    }

    /// <summary>검사 무리에서 예상 밖의 예외가 나와도 나머지 검사가 이어지도록 한 그룹만 실패로 남긴다.</summary>
    private static void RunGroup(string group, Action body)
    {
        try
        {
            body();
        }
        catch (Exception exception)
        {
            Record(group + ".unexpectedException", false, Describe(exception));
        }
    }

    // ------------------------------------------------------------------------------------------------
    // 1) GameLogger.Measure: 비유한값이 지표에 아무 흔적도 남기지 않는지
    // ------------------------------------------------------------------------------------------------

    private static void RunMeasureChecks()
    {
        const string finiteKey = "contract-metric-finite";
        const string nonFiniteKey = "contract-metric-nonfinite";

        Type loggerType = typeof(GameLogger);
        FieldInfo metricsField = loggerType.GetField("_metrics", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo instanceField = loggerType.GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);

        if (metricsField == null || instanceField == null)
        {
            Record("measure.reflectionAvailable", false,
                "_metrics=" + (metricsField != null) + " _instance=" + (instanceField != null));
            return;
        }

        Record("measure.metricsAreDictionary", typeof(IDictionary).IsAssignableFrom(metricsField.FieldType),
            metricsField.FieldType.Name);

        // 비활성 GameObject에 AddComponent하면 UnityEngine.Object의 네이티브 포인터가 유효하면서도
        // Awake/OnEnable이 호출되지 않아 워커·네트워크·디스크 부작용 없이 Measure만 격리 검증할 수 있다.
        GameObject holder = new GameObject("LogKitContractProbe");
        holder.hideFlags = HideFlags.HideAndDontSave;
        holder.SetActive(false);
        GameLogger probe = holder.AddComponent<GameLogger>();
        _isolatedLogger = probe;

        IDictionary metrics = (IDictionary)metricsField.GetValue(probe);
        instanceField.SetValue(null, probe);

        try
        {
            Record("measure.startedWithEmptyMetrics", metrics.Count == 0, "keys=" + metrics.Count);

            // 유한값과 비유한값을 번갈아 넣는다. 비유한값은 횟수에도 합계에도 들어오면 안 된다.
            GameLogger.Measure(finiteKey, 1.5);
            GameLogger.Measure(finiteKey, double.NaN);
            GameLogger.Measure(finiteKey, -0.5);
            GameLogger.Measure(finiteKey, double.PositiveInfinity);
            GameLogger.Measure(finiteKey, 0.0);
            GameLogger.Measure(finiteKey, double.NegativeInfinity);

            long count;
            double sum;
            bool present = TryReadAccumulator(metrics, finiteKey, out count, out sum);
            Record("measure.finiteValuesAccumulate", present && count == 3L && Nearly(sum, 1.0),
                "count=" + count.ToString(CultureInfo.InvariantCulture)
                + " sum=" + sum.ToString("0.####", CultureInfo.InvariantCulture)
                + " expectedCount=3 expectedSum=1");

            GameLogger.Measure(nonFiniteKey, double.NaN);
            GameLogger.Measure(nonFiniteKey, double.PositiveInfinity);
            GameLogger.Measure(nonFiniteKey, double.NegativeInfinity);

            bool nonFiniteKeyExists = metrics.Contains(nonFiniteKey);
            Record("measure.nonFiniteCreatesNoKey", !nonFiniteKeyExists, "key=" + nonFiniteKey + " exists=" + nonFiniteKeyExists);
            Record("measure.metricKeyCountStaysOne", metrics.Count == 1, "keys=" + metrics.Count);
            Record("measure.sumStaysFinite", !double.IsNaN(sum) && !double.IsInfinity(sum),
                "sum=" + sum.ToString("0.####", CultureInfo.InvariantCulture));

            GameLogger.Measure(string.Empty, 2.5);
            Record("measure.emptyKeyCreatesNothing", metrics.Count == 1, "keys=" + metrics.Count);

            TryReadAccumulator(metrics, finiteKey, out count, out sum);
            Record("measure.invalidKeyDidNotPolluteFirstKey", count == 3L && Nearly(sum, 1.0),
                "count=" + count.ToString(CultureInfo.InvariantCulture)
                + " sum=" + sum.ToString("0.####", CultureInfo.InvariantCulture));
        }
        finally
        {
            instanceField.SetValue(null, null);
            _isolatedLogger = null;
            if (holder != null)
            {
                UnityEngine.Object.DestroyImmediate(holder);
            }
        }
    }

    private static bool TryReadAccumulator(IDictionary metrics, string key, out long count, out double sum)
    {
        count = -1L;
        sum = double.NaN;
        if (!metrics.Contains(key))
        {
            return false;
        }

        object accumulator = metrics[key];
        if (accumulator == null)
        {
            return false;
        }

        Type type = accumulator.GetType();
        count = Convert.ToInt64(ReadField(type, accumulator, "count"), CultureInfo.InvariantCulture);
        sum = Convert.ToDouble(ReadField(type, accumulator, "sum"), CultureInfo.InvariantCulture);
        return true;
    }

    private static void RunUnityDxChecks()
    {
        RunGroup("dx.localConfig", CheckLocalConfig);
        RunGroup("dx.logger", CheckLoggerExtensionsAndReset);
        RunGroup("dx.sessionLock", CheckSessionLock);
        RunGroup("dx.controlWindow", CheckControlWindow);
    }

    private static void CheckLocalConfig()
    {
        const string url = "http://logkit.example.invalid:5000/api/logs";
        const string handoff = "UPLOAD_KEY=dummy-up-key\nREAD_KEY=dummy-read-key\n" + url;
        bool parsed = LogKitLocalConfig.TryParseHandoffText(handoff, out string serverUrl, out string uploadKey);
        Record("dx.localConfig.handoffUrl", parsed && serverUrl == url, "parsed=" + parsed);
        Record("dx.localConfig.handoffUploadKey", parsed && uploadKey == "dummy-up-key", "UPLOAD_KEY 선택");

        string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "UserSettings", "LogKitLocal.json");
        var config = new LogKitLocalConfig { serverUrl = url, apiKey = "dummy-up-key", uploadInEditor = false };
        try
        {
            LogKitLocalConfig.Save(config);
            Record("dx.localConfig.fileCreated", File.Exists(path), "UserSettings/LogKitLocal.json");
            byte[] bytes = File.ReadAllBytes(path);
            bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            Record("dx.localConfig.noUtf8Bom", !hasBom, "bytes=" + bytes.Length);

            LogKitLocalConfig loaded = LogKitLocalConfig.Load();
            Record("dx.localConfig.roundTrip", loaded != null && loaded.serverUrl == config.serverUrl
                && loaded.apiKey == config.apiKey && loaded.uploadInEditor == config.uploadInEditor, "저장한 세 필드 복원");
            LogKitLocalConfig.Delete();
            Record("dx.localConfig.deleted", !File.Exists(path) && LogKitLocalConfig.Load() == null, "삭제 후 설정 없음");
        }
        finally
        {
            LogKitLocalConfig.Delete();
        }
    }

    private static void CheckLoggerExtensionsAndReset()
    {
        Type type = typeof(GameLogger);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo instance = type.GetField("_instance", flags);
        FieldInfo quitting = type.GetField("_quitting", flags);
        MethodInfo reset = type.GetMethod("ResetStaticState", flags);
        object previousInstance = instance.GetValue(null);
        object previousQuitting = quitting.GetValue(null);
        var holder = new GameObject("LogKitDxContractProbe");
        try
        {
            holder.SetActive(false);
            GameLogger probe = holder.AddComponent<GameLogger>();
            instance.SetValue(null, probe);

            using (MeasureScopeToken scope = GameLogger.MeasureScope("dx-scope"))
            {
                scope.Dispose(); // using 종료 시 두 번째 Dispose 호출
            }
            var metrics = (IDictionary)ReadField(type, probe, "_metrics");
            bool present = TryReadAccumulator(metrics, "dx-scope", out long count, out double sum);
            Record("dx.logger.scopeCount", present && count == 1, "count=" + count);
            Record("dx.logger.scopeDuration", present && sum >= 0 && !double.IsInfinity(sum) && !double.IsNaN(sum),
                "sum=" + sum.ToString(CultureInfo.InvariantCulture));

            CategoryLogger log = GameLogger.For("DxCat");
            var warnSample = new MetricSample { key = "k", count = 1, sum = 2 };
            var errorSample = new MetricSample { key = "k2", count = 1, sum = 3 };
            log.Info("m1");
            log.Warn("m2", warnSample);
            GameLogger.Error("DxCat", "m3", errorSample);
            LogEntry[] entries = ((Queue<LogEntry>)ReadField(type, probe, "_queue")).ToArray();
            Record("dx.logger.infoQueued", entries.Length >= 1 && entries[0].category == "DxCat"
                && entries[0].message == "m1" && entries[0].level == "Info", "entries=" + entries.Length);
            Record("dx.logger.warnQueued", entries.Length >= 2 && entries[1].category == "DxCat"
                && entries[1].message == "m2" && entries[1].level == "Warning"
                && entries[1].dataJson == JsonUtility.ToJson(warnSample), "entries=" + entries.Length);
            Record("dx.logger.errorQueued", entries.Length == 3 && entries[2].category == "DxCat"
                && entries[2].message == "m3" && entries[2].level == "Error"
                && entries[2].dataJson == JsonUtility.ToJson(errorSample), "entries=" + entries.Length);

            LogKitStatusSnapshot snapshot = GameLogger.GetStatusSnapshot();
            Record("dx.logger.statusSnapshot", !snapshot.isInitialized && snapshot.queuedEntries == 3,
                "queuedEntries=" + snapshot.queuedEntries);

            quitting.SetValue(null, true);
            reset.Invoke(null, null);
            Record("dx.logger.resetQuitting", !(bool)quitting.GetValue(null), "_quitting 복구");
            Record("dx.logger.resetInstance", instance.GetValue(null) == null, "_instance 해제");
        }
        finally
        {
            instance.SetValue(null, previousInstance);
            quitting.SetValue(null, previousQuitting);
            UnityEngine.Object.DestroyImmediate(holder);
        }
    }

    private static void CheckSessionLock()
    {
        string dir = Path.Combine(Path.GetTempPath(), "logkit-dx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path;
            using (var writer = new LogFileWriter(dir, "active-session"))
            {
                writer.WriteSession(new LogSessionHeader { sessionId = "active-session" });
                path = writer.CurrentFilePath;
                Record("dx.sessionLock.held", LogFileWriter.IsSessionLocked(path), "활성 세션 잠금");
                Record("dx.sessionLock.excluded", !LogFileWriter.GetUploadableFilePaths(dir, "other-session").Contains(path),
                    "다른 세션의 업로드 목록에서 제외");
            }
            Record("dx.sessionLock.released", !LogFileWriter.IsSessionLocked(path), "작성기 종료 후 잠금 해제");
            Record("dx.sessionLock.uploadable", LogFileWriter.GetUploadableFilePaths(dir, "other-session").Contains(path),
                "종료 후 다른 세션의 업로드 목록에 포함");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void CheckControlWindow()
    {
        Type windowType = FindType("LogKit.EditorTools.LogKitControlWindow");
        Record("dx.controlWindow.typeLoaded", windowType != null, "LogKitControlWindow");
        if (windowType == null) return;

        // Unity는 OnEnable 예외를 호출자에게 전달하지 않고 로그로만 남길 수 있다.
        int errors = 0;
        Application.LogCallback capture = (message, stack, type) =>
        {
            if (type == LogType.Error || type == LogType.Assert || type == LogType.Exception) errors++;
        };
        Application.logMessageReceived += capture;
        ScriptableObject window = null;
        try
        {
            window = ScriptableObject.CreateInstance(windowType);
            Record("dx.controlWindow.initialized", window is EditorWindow && errors == 0, "errors=" + errors);
        }
        finally
        {
            Application.logMessageReceived -= capture;
            if (window != null) UnityEngine.Object.DestroyImmediate(window);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // 2) MapTopViewCapture: 범위 JSON 왕복 + 레거시 API 키 EditorPrefs 회수(V05 계약)
    // ------------------------------------------------------------------------------------------------

    private static void RunMapCaptureChecks()
    {
        Type windowType = FindType("LogKit.EditorTools.MapTopViewCapture");
        if (windowType == null)
        {
            Record("mapTopView.typeLoaded", false, "LogKit.Editor 어셈블리에서 MapTopViewCapture 를 찾지 못했다");
            return;
        }

        Record("mapTopView.typeLoaded", true, windowType.Assembly.GetName().Name);

        const string weirdScene = "scene\"a\\b\nc";
        MethodInfo buildJson = windowType.GetMethod("BuildBoundsJson", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (buildJson == null)
        {
            Record("mapTopView.boundsJsonMethod", false, "private static BuildBoundsJson 을 찾지 못했다");
            return;
        }

        string json = (string)buildJson.Invoke(null, new object[]
        {
            weirdScene, -12.5f, 37.25f, -4.5f, 20.5f, 3f, 2048,
        });

        bool escaped = json.IndexOf("\\\"", StringComparison.Ordinal) >= 0
            && json.IndexOf("\\\\", StringComparison.Ordinal) >= 0
            && json.IndexOf("\\n", StringComparison.Ordinal) >= 0;
        Record("mapTopView.boundsJsonEscapesScene", escaped, "jsonLength=" + json.Length.ToString(CultureInfo.InvariantCulture));

        BoundsWireShape wire = JsonUtility.FromJson<BoundsWireShape>(json);
        bool roundTrips = wire != null
            && wire.scene == weirdScene
            && Nearly(wire.minX, -12.5f) && Nearly(wire.maxX, 37.25f)
            && Nearly(wire.minZ, -4.5f) && Nearly(wire.maxZ, 20.5f)
            && Nearly(wire.cutHeight, 3f)
            && wire.resolution == 2048
            && wire.source == "unity-capture";
        Record("mapTopView.boundsJsonRoundTrip", roundTrips,
            wire == null ? "FromJson returned null"
                : "scene=" + Shorten(wire.scene) + " minX=" + wire.minX.ToString("0.###", CultureInfo.InvariantCulture)
                  + " maxX=" + wire.maxX.ToString("0.###", CultureInfo.InvariantCulture)
                  + " resolution=" + wire.resolution.ToString(CultureInfo.InvariantCulture)
                  + " source=" + wire.source);

        string prefix = ConstString(windowType, "Prefix");
        if (prefix == null)
        {
            Record("mapTopView.prefPrefixAvailable", false, "const Prefix 를 찾지 못했다");
            return;
        }

        Record("mapTopView.prefPrefixAvailable", prefix.StartsWith("LogKit.", StringComparison.Ordinal), "prefix=" + prefix);

        string legacyApiKey = prefix + "apiKey";
        string sentinelKey = prefix + "outputFolder";
        EditorPrefs.SetString(legacyApiKey, _probeKey);
        EditorPrefs.SetString(sentinelKey, "contract-maps-folder");

        Record("mapTopView.legacyKeyPlanted", EditorPrefs.HasKey(legacyApiKey), "planted=" + EditorPrefs.HasKey(legacyApiKey));

        object window = OpenWindow(windowType, out string strategy);
        bool isolated = strategy == "isolated";
        MethodInfo onEnable = windowType.GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        MethodInfo onDisable = windowType.GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        if (window == null || onEnable == null)
        {
            Record("mapTopView.onEnableContract", false,
                "window=" + (window != null) + " OnEnable=" + (onEnable != null) + " strategy=" + strategy);
        }
        else
        {
            // CreateInstance 가 OnEnable 을 부르지 않는 Unity 경로에 대비해 계약 확인용으로 한 번 더 부른다.
            // OnEnable 은 EditorPrefs 만 만지므로 중복 호출은 안전하다.
            onEnable.Invoke(window, null);
            Record("mapTopView.windowStrategy", true, strategy);
            Record("mapTopView.legacyApiKeyRetractedOnEnable", !EditorPrefs.HasKey(legacyApiKey),
                "hasKeyAfterOnEnable=" + EditorPrefs.HasKey(legacyApiKey));
            Record("mapTopView.otherPrefsArePreserved", EditorPrefs.HasKey(sentinelKey),
                "sentinel=" + sentinelKey + " still set=" + EditorPrefs.HasKey(sentinelKey));

            if (isolated)
            {
                // 격리 대상은 폐기할 네이티브 개체가 없으므로 OnDisable 을 직접 부른다(값은 EditorPrefs 에 적히고 키는 회수된다).
                if (onDisable != null)
                {
                    onDisable.Invoke(window, null);
                }

                Record("mapTopView.onDisableContract", onDisable != null,
                    "OnDisable=" + (onDisable != null) + " strategy=" + strategy);
            }
            else
            {
                try
                {
                    UnityEngine.Object.DestroyImmediate((UnityEngine.Object)window);
                }
                catch (Exception exception)
                {
                    Record("mapTopView.windowClose", false, Describe(exception));
                }
            }

            Record("mapTopView.legacyApiKeyStaysGoneAfterDisable", !EditorPrefs.HasKey(legacyApiKey),
                "hasKeyAfterDisable=" + EditorPrefs.HasKey(legacyApiKey));
        }

        CleanupMapCapturePrefs(prefix);
    }

    /// <summary>
    /// 배치모드에서도 쓸 수 있는 창 인스턴스를 만든다.
    /// ScriptableObject.CreateInstance → 수명주기를 건너뛴 격리 대상 → EditorWindow.GetWindow 순서로 시도하고,
    /// 어떤 경로를 택했는지 strategy 에 남긴다. 격리 대상도 OnEnable·OnDisable 본문(EditorPrefs 만 만진다)을
    /// 그대로 실행하므로 레거시 키 회수 계약은 같은 방법으로 확인된다.
    /// </summary>
    private static object OpenWindow(Type windowType, out string strategy)
    {
        try
        {
            object window = ScriptableObject.CreateInstance(windowType);
            if (window != null)
            {
                strategy = "CreateInstance";
                return window;
            }
        }
        catch (Exception)
        {
            // 배치모드·그래픽 장치 없음에서 창 생성이 실패할 수 있어 다음 경로로 넘어간다.
        }

        try
        {
            object isolated = FormatterServices.GetUninitializedObject(windowType);
            PrimeStringFields(windowType, isolated);
            strategy = "isolated";
            return isolated;
        }
        catch (Exception isolatedFailure)
        {
            try
            {
                MethodInfo getWindow = typeof(EditorWindow).GetMethod("GetWindow", Type.EmptyTypes);
                MethodInfo generic = getWindow == null ? null : getWindow.MakeGenericMethod(windowType);
                if (generic != null)
                {
                    object window = generic.Invoke(null, null);
                    if (window != null)
                    {
                        strategy = "GetWindow";
                        return window;
                    }
                }
            }
            catch (Exception getWindowFailure)
            {
                Record("mapTopView.windowOpen", false, Describe(isolatedFailure) + " / " + Describe(getWindowFailure));
                strategy = "failed";
                return null;
            }
        }

        strategy = "failed";
        return null;
    }

    /// <summary>
    /// 격리 대상의 문자열 필드만 빈 문자열로 채운다. 생성자를 건너뛰면 [SerializeField] 문자열이 null로 남아
    /// OnEnable·OnDisable 의 EditorPrefs 호출이 ArgumentNullException 을 던질 수 있다.
    /// 이 형식 자신에 선언된 필드만 건드리고 UnityEngine.Object 의 내부 필드는 건드리지 않는다.
    /// </summary>
    private static void PrimeStringFields(Type type, object target)
    {
        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (field.FieldType == typeof(string) && field.GetValue(target) == null)
            {
                field.SetValue(target, string.Empty);
            }
        }
    }

    private static void CleanupMapCapturePrefs(string prefix)
    {
        string[] keys = { "apiKey", "resolution", "cutHeight", "maxRendererSize", "padding", "brighten", "outputFolder", "serverUrl", "upload" };
        foreach (string suffix in keys)
        {
            try
            {
                EditorPrefs.DeleteKey(prefix + suffix);
            }
            catch (Exception)
            {
                // 임시 프로젝트의 EditorPrefs 청소 실패는 계약 결과와 무관하므로 넘어간다.
            }
        }
    }

    // ------------------------------------------------------------------------------------------------
    // 3) LogKitBuildStep: 전처리·후처리·실패 회수와 비밀 파일 수명
    // ------------------------------------------------------------------------------------------------

    private static void RunBuildStepChecks()
    {
        Type stepType = FindType("LogKit.EditorTools.LogKitBuildStep");
        Type configType = FindType("LogKit.LogKitBuildConfig");
        Type probeType = FindType("BuildFailureProbe");

        if (stepType == null || configType == null)
        {
            Record("buildStep.typesLoaded", false,
                "LogKitBuildStep=" + (stepType != null) + " LogKitBuildConfig=" + (configType != null));
            return;
        }

        Record("buildStep.probeTypeLoaded", probeType != null,
            "BuildFailureProbe=" + (probeType != null) + " step assembly=" + stepType.Assembly.GetName().Name);

        string urlVariable = ConstString(stepType, "ServerUrlVariable");
        string keyVariable = ConstString(stepType, "UploadKeyVariable");
        string optionalVariable = ConstString(stepType, "OptionalVariable");
        string allowVariable = ConstString(stepType, "AllowLocalhostVariable");
        Record("buildStep.variablesExposed",
            urlVariable != null && keyVariable != null && optionalVariable != null && allowVariable != null,
            "url=" + urlVariable + " key=" + keyVariable + " optional=" + optionalVariable + " allow=" + allowVariable);

        string resourceName = ConstString(configType, "RESOURCE_NAME");
        if (string.IsNullOrEmpty(resourceName) || urlVariable == null)
        {
            Record("buildStep.contractNamesAvailable", false, "RESOURCE_NAME 또는 환경변수 이름을 읽지 못했다");
            return;
        }

        Record("buildStep.contractNamesAvailable", resourceName.Length > 0, "resourceName=" + resourceName);

        string resourcesDirectory = Path.Combine(Application.dataPath, "Resources");
        string configPath = Path.Combine(resourcesDirectory, resourceName + ".json");
        string assetsFolder = Application.dataPath;

        object step = Activator.CreateInstance(stepType, true);
        object probe = probeType != null ? Activator.CreateInstance(probeType, true) : null;
        object buildReport = FormatterServices.GetUninitializedObject(typeof(BuildReport));

        MethodInfo preprocess = stepType.GetMethod("OnPreprocessBuild");
        MethodInfo postprocess = stepType.GetMethod("OnPostprocessBuild");
        if (preprocess == null || postprocess == null)
        {
            Record("buildStep.hooksAvailable", false,
                "OnPreprocessBuild=" + (preprocess != null) + " OnPostprocessBuild=" + (postprocess != null));
            return;
        }

        Record("buildStep.hooksAvailable", true, "callbackOrder=" + ReadProperty(step, stepType, "callbackOrder"));

        // 3-1) LOGKIT_OPTIONAL=1: 진입 즉시 잔류 비밀 파일을 회수한다.
        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(optionalVariable, "1");
        Directory.CreateDirectory(resourcesDirectory);
        File.WriteAllText(configPath, SeedConfigJson("http://" + NonLocalHost + ":5000/api/logs"), new UTF8Encoding(false));
        Record("buildStep.plantedResidueExists", File.Exists(configPath), "residue=" + CountResidue(assetsFolder, resourceName));

        Exception optionalFailure = InvokeHook(preprocess, step, buildReport);
        Record("buildStep.optionalSkipsAndRetracesResidue", optionalFailure == null && CountResidue(assetsFolder, resourceName) == 0,
            optionalFailure == null ? "residue=" + CountResidue(assetsFolder, resourceName) : Describe(optionalFailure));

        // 3-2) LOGKIT_OPTIONAL 없이 변수 누락: 어떤 변수가 없는지 이름만 알려주고 키는 남기지 않는다.
        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(keyVariable, _probeKey);
        Exception missingUrl = InvokeHook(preprocess, step, buildReport);
        Record("buildStep.missingUrlFailsWithVariableName",
            missingUrl != null && NameOf(missingUrl) == "BuildFailedException"
            && Contains(missingUrl.Message, urlVariable) && !Contains(missingUrl.Message, _probeKey),
            missingUrl == null ? "no exception" : "type=" + NameOf(missingUrl) + " namesUrlVariable=" + Contains(missingUrl.Message, urlVariable));

        Environment.SetEnvironmentVariable(keyVariable, null);
        Environment.SetEnvironmentVariable(urlVariable, "http://" + NonLocalHost + ":5000/api/logs");
        Exception missingKey = InvokeHook(preprocess, step, buildReport);
        Record("buildStep.missingKeyFailsWithoutLeakingIt",
            missingKey != null && !Contains(missingKey.Message, _probeKey) && Contains(missingKey.Message, keyVariable),
            missingKey == null ? "no exception" : "type=" + NameOf(missingKey) + " leaked=" + Contains(missingKey.Message, _probeKey));

        // 3-3) 잘못된 URL 형식과 로컬 주소: LOGKIT_ALLOW_LOCALHOST 없이 거부.
        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(urlVariable, "contract url without scheme");
        Environment.SetEnvironmentVariable(keyVariable, _probeKey);
        Exception malformed = InvokeHook(preprocess, step, buildReport);
        Record("buildStep.malformedUrlRejected",
            malformed != null && NameOf(malformed) == "BuildFailedException" && CountResidue(assetsFolder, resourceName) == 0,
            malformed == null ? "no exception" : "type=" + NameOf(malformed));

        string[] localUrls =
        {
            "http://localhost:5000/api/logs",
            "http://127.0.0.1:5000/api/logs",
            "http://[::1]:5000/api/logs",
            "http://0.0.0.0:5000/api/logs",
        };

        foreach (string url in localUrls)
        {
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            Environment.SetEnvironmentVariable(urlVariable, url);
            Environment.SetEnvironmentVariable(keyVariable, _probeKey);
            Exception local = InvokeHook(preprocess, step, buildReport);
            Record("buildStep.localhostRejectedWithoutOptIn[" + HostOf(url) + "]",
                local != null && NameOf(local) == "BuildFailedException"
                && Contains(local.Message, allowVariable) && !Contains(local.Message, _probeKey)
                && CountResidue(assetsFolder, resourceName) == 0,
                local == null ? "accepted without opt-in" : "type=" + NameOf(local) + " namesAllowVariable=" + Contains(local.Message, allowVariable));
        }

        // 3-4) LOGKIT_ALLOW_LOCALHOST=1 이면 통과하고 설정 파일을 남긴다.
        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(urlVariable, localUrls[0]);
        Environment.SetEnvironmentVariable(keyVariable, _probeKey);
        Environment.SetEnvironmentVariable(allowVariable, "1");
        Exception allowed = InvokeHook(preprocess, step, buildReport);
        Record("buildStep.localhostAcceptedWithOptIn", allowed == null && File.Exists(configPath),
            allowed == null ? "file=" + File.Exists(configPath) : Describe(allowed));

        Exception afterLocal = InvokeHook(postprocess, step, buildReport);
        Record("buildStep.postprocessClearsLocalOptInFile", afterLocal == null && CountResidue(assetsFolder, resourceName) == 0,
            afterLocal == null ? "residue=" + CountResidue(assetsFolder, resourceName) : Describe(afterLocal));

        // 3-5) 로컬이 아닌 주소: 직렬화된 serverUrl·uploadKey 정확성 + Resources 로드 + 후처리 회수.
        string remoteUrl = "http://" + NonLocalHost + ":5000/api/logs";
        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(urlVariable, remoteUrl);
        Environment.SetEnvironmentVariable(keyVariable, _probeKey);
        Exception remote = InvokeHook(preprocess, step, buildReport);

        string serialized = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
        object loaded = null;
        try
        {
            loaded = string.IsNullOrEmpty(serialized) ? null : JsonUtility.FromJson(serialized, configType);
        }
        catch (Exception exception)
        {
            Record("buildStep.serializedJsonParses", false, Describe(exception));
        }

        string serializedUrl = ReadStringField(loaded, "serverUrl");
        string serializedKey = ReadStringField(loaded, "uploadKey");
        Record("buildStep.serializesUrlAndKey",
            remote == null && serializedUrl == remoteUrl && serializedKey == _probeKey,
            "urlMatches=" + (serializedUrl == remoteUrl) + " keyMatches=" + (serializedKey == _probeKey)
            + " bytes=" + serialized.Length.ToString(CultureInfo.InvariantCulture));

        Record("buildStep.fromResourcesLoadMatches", LoadFromResourcesMatches(configType, remoteUrl),
            "LogKitBuildConfig.Load() 가 Resources에서 같은 값을 읽는지 확인하지 못했다");

        Exception remotePost = InvokeHook(postprocess, step, buildReport);
        Record("buildStep.postprocessRemovesFileAndMeta", remotePost == null && CountResidue(assetsFolder, resourceName) == 0,
            "residue=" + CountResidue(assetsFolder, resourceName));

        Exception firstClean = InvokeHook(postprocess, step, buildReport);
        Exception secondClean = InvokeHook(postprocess, step, buildReport);
        Record("buildStep.postprocessIsIdempotent", firstClean == null && secondClean == null
            && CountResidue(assetsFolder, resourceName) == 0,
            "residue=" + CountResidue(assetsFolder, resourceName));

        // 3-6) 실패 경로: 프로브가 던진 뒤에도 비밀 파일이 남는다(OnPostprocessBuild 생략).
        // 그 잔류가 다음 OnPreprocessBuild 진입 즉시 회수되는지까지 한 번에 본다.
        if (probe != null)
        {
            MethodInfo probePreprocess = probeType.GetMethod("OnPreprocessBuild");
            if (probePreprocess == null)
            {
                Record("buildStep.probeHookAvailable", false, "BuildFailureProbe.OnPreprocessBuild 를 찾지 못했다");
            }
            else
            {
                int stepOrder = ParseInt(ReadProperty(step, stepType, "callbackOrder"));
                int probeOrder = ParseInt(ReadProperty(probe, probeType, "callbackOrder"));
                Record("buildStep.probeRunsAfterBuildStep", probeOrder > stepOrder,
                    "stepOrder=" + stepOrder.ToString(CultureInfo.InvariantCulture)
                    + " probeOrder=" + probeOrder.ToString(CultureInfo.InvariantCulture));

                ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
                Environment.SetEnvironmentVariable(FailProbeVariable, "1");

                // 비밀 파일이 없는 상태에서 프로브를 만나면 조용히 넘어가면 안 된다.
                Exception probeWithoutSecret = InvokeHook(probePreprocess, probe, buildReport);
                Record("buildStep.probeFailsWithoutPlantedSecret",
                    probeWithoutSecret != null && NameOf(probeWithoutSecret) == "BuildFailedException",
                    "residue=" + CountResidue(assetsFolder, resourceName)
                    + " type=" + NameOf(probeWithoutSecret));

                Exception seeded = SeedRemoteBuild(step, preprocess, buildReport, urlVariable, keyVariable, remoteUrl);
                Exception probeFailure = seeded ?? InvokeHook(probePreprocess, probe, buildReport);
                Record("buildStep.probeFailureThrowsBuildFailed",
                    seeded == null && probeFailure != null && NameOf(probeFailure) == "BuildFailedException"
                    && !Contains(probeFailure.Message, _probeKey),
                    seeded != null ? "seed failed: " + Describe(seeded) : "type=" + NameOf(probeFailure));

                Record("buildStep.probeFailureLeavesPendingSecret", CountResidue(assetsFolder, resourceName) > 0,
                    "residue=" + CountResidue(assetsFolder, resourceName));

                ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
                Environment.SetEnvironmentVariable(optionalVariable, "1");
                Exception recover = InvokeHook(preprocess, step, buildReport);
                Record("buildStep.nextPreprocessRetracesPendingSecret", recover == null && CountResidue(assetsFolder, resourceName) == 0,
                    recover == null ? "residue=" + CountResidue(assetsFolder, resourceName) : Describe(recover));

                Environment.SetEnvironmentVariable(FailProbeVariable, null);
            }
        }

        // 3-6b) PostHog 릴리즈 빌드 계약:
        // - 릴리즈 빌드 + LOGKIT_POSTHOG_API_KEY 설정 시 serverUrl·uploadKey는 비워지고 posthog만 기록
        // - Personal Key(phx_)는 거부
        // - LOGKIT_RELEASE_BACKEND=disabled 는 비밀 없이 disabled만 기록
        // - 개발 빌드(EditorUserBuildSettings.development=true)는 LOGKIT_POSTHOG_API_KEY가 있어도 LogKit만 기록
        string phKeyVar = ConstString(stepType, "PostHogApiKeyVariable");
        string phHostVar = ConstString(stepType, "PostHogHostVariable");
        string relBackendVar = ConstString(stepType, "ReleaseBackendVariable");
        bool prevDevSetting = EditorUserBuildSettings.development;
        try
        {
            EditorUserBuildSettings.development = false;
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);

            // Personal API key(phx_) 거부
            Environment.SetEnvironmentVariable(phKeyVar, "phx_forbidden_personal_key");
            Exception phxRejected = InvokeHook(preprocess, step, buildReport);
            Record("buildStep.posthogRejectsPersonalKey",
                phxRejected != null && NameOf(phxRejected) == "BuildFailedException"
                && !Contains(phxRejected.Message, "phx_forbidden_personal_key")
                && CountResidue(assetsFolder, resourceName) == 0,
                phxRejected == null ? "accepted phx_" : "type=" + NameOf(phxRejected));

            // 릴리즈 PostHog 설정: 내부 LogKit URL/키가 환경변수에 함께 있어도 절대로 릴리즈 JSON에 섞이지 않아야 한다.
            Environment.SetEnvironmentVariable(urlVariable, remoteUrl);
            Environment.SetEnvironmentVariable(keyVariable, _probeKey);
            Environment.SetEnvironmentVariable(phKeyVar, "phc_contract_test_token_12345");
            Environment.SetEnvironmentVariable(phHostVar, "https://eu.i.posthog.com/");
            Exception phOk = InvokeHook(preprocess, step, buildReport);
            string phJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object phLoaded = string.IsNullOrEmpty(phJson) ? null : JsonUtility.FromJson(phJson, configType);
            Record("buildStep.posthogReleaseExcludesLogKitSecrets",
                phOk == null && phLoaded != null
                && ReadStringField(phLoaded, "releaseBackend") == "posthog"
                && ReadStringField(phLoaded, "posthogHost") == "https://eu.i.posthog.com"
                && ReadStringField(phLoaded, "posthogApiKey") == "phc_contract_test_token_12345"
                && string.IsNullOrEmpty(ReadStringField(phLoaded, "serverUrl"))
                && string.IsNullOrEmpty(ReadStringField(phLoaded, "uploadKey")),
                phOk != null ? Describe(phOk) : "backend=" + ReadStringField(phLoaded, "releaseBackend") + " host=" + ReadStringField(phLoaded, "posthogHost"));
            InvokeHook(postprocess, step, buildReport);

            // disabled 백엔드: 비밀 파일 없이 disabled만 기록
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            Environment.SetEnvironmentVariable(relBackendVar, "disabled");
            Exception disabledOk = InvokeHook(preprocess, step, buildReport);
            string disJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object disLoaded = string.IsNullOrEmpty(disJson) ? null : JsonUtility.FromJson(disJson, configType);
            Record("buildStep.releaseDisabledWritesNoSecrets",
                disabledOk == null && disLoaded != null
                && ReadStringField(disLoaded, "releaseBackend") == "disabled"
                && string.IsNullOrEmpty(ReadStringField(disLoaded, "serverUrl"))
                && string.IsNullOrEmpty(ReadStringField(disLoaded, "uploadKey"))
                && string.IsNullOrEmpty(ReadStringField(disLoaded, "posthogApiKey")),
                disabledOk != null ? Describe(disabledOk) : "backend=" + ReadStringField(disLoaded, "releaseBackend"));
            InvokeHook(postprocess, step, buildReport);

            // 개발 빌드는 PostHog 키가 환경변수에 있어도 LogKit 서버만 넣는다.
            EditorUserBuildSettings.development = true;
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            Environment.SetEnvironmentVariable(urlVariable, remoteUrl);
            Environment.SetEnvironmentVariable(keyVariable, _probeKey);
            Environment.SetEnvironmentVariable(phKeyVar, "phc_contract_test_token_12345");
            Exception devOk = InvokeHook(preprocess, step, buildReport);
            string devJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object devLoaded = string.IsNullOrEmpty(devJson) ? null : JsonUtility.FromJson(devJson, configType);
            Record("buildStep.developmentBuildUsesLogKitOnly",
                devOk == null && devLoaded != null
                && ReadStringField(devLoaded, "serverUrl") == remoteUrl
                && ReadStringField(devLoaded, "uploadKey") == _probeKey
                && string.IsNullOrEmpty(ReadStringField(devLoaded, "posthogApiKey")),
                devOk != null ? Describe(devOk) : "hasServerUrl=" + !string.IsNullOrEmpty(ReadStringField(devLoaded, "serverUrl")) + " hasPhKey=" + !string.IsNullOrEmpty(ReadStringField(devLoaded, "posthogApiKey")));
            InvokeHook(postprocess, step, buildReport);

            string devUploadVar = ConstString(stepType, "DevelopmentUploadVariable");
            string previousDevUpload = Environment.GetEnvironmentVariable(devUploadVar);
            try
            {
                Environment.SetEnvironmentVariable(devUploadVar, "disabled");
                Exception devOff = InvokeHook(preprocess, step, buildReport);
                object cfg = File.Exists(configPath) ? JsonUtility.FromJson(File.ReadAllText(configPath), configType) : null;
                Record("buildStep.developmentUploadOffExcludesCredentials",
                    devOff == null && cfg != null && Equals(configType.GetField("disableDevelopmentUpload")?.GetValue(cfg), true)
                    && string.IsNullOrEmpty(ReadStringField(cfg, "serverUrl"))
                    && string.IsNullOrEmpty(ReadStringField(cfg, "uploadKey"))
                    && string.IsNullOrEmpty(ReadStringField(cfg, "posthogApiKey")),
                    devOff != null ? Describe(devOff) : "dev upload switch");
            }
            finally
            {
                Environment.SetEnvironmentVariable(devUploadVar, previousDevUpload);
                InvokeHook(postprocess, step, buildReport);
            }

            string retDaysVar = ConstString(stepType, "LocalRetentionDaysVariable");
            string maxMbVar = ConstString(stepType, "LocalMaxSizeMbVariable");

            // 릴리스 Local 전용 모드: LOGKIT_RELEASE_BACKEND=local 단독 설정 시 비밀 없이 성공
            EditorUserBuildSettings.development = false;
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            ClearBuildEnvironment(retDaysVar, maxMbVar, null, null);
            Environment.SetEnvironmentVariable(relBackendVar, "local");
            Exception localAloneOk = InvokeHook(preprocess, step, buildReport);
            string laJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object laLoaded = string.IsNullOrEmpty(laJson) ? null : JsonUtility.FromJson(laJson, configType);
            Record("buildStep.releaseLocalAloneWritesNoSecrets",
                localAloneOk == null && laLoaded != null
                && ReadStringField(laLoaded, "releaseBackend") == "local"
                && string.IsNullOrEmpty(ReadStringField(laLoaded, "serverUrl"))
                && string.IsNullOrEmpty(ReadStringField(laLoaded, "uploadKey"))
                && string.IsNullOrEmpty(ReadStringField(laLoaded, "posthogHost"))
                && string.IsNullOrEmpty(ReadStringField(laLoaded, "posthogApiKey")),
                localAloneOk != null ? Describe(localAloneOk) : "backend=" + ReadStringField(laLoaded, "releaseBackend"));
            InvokeHook(postprocess, step, buildReport);

            // 릴리스 Local 전용 모드: 다른 URL/키가 환경변수에 함께 있어도 모두 제외하고 보관 설정만 기록
            Environment.SetEnvironmentVariable(relBackendVar, "local");
            Environment.SetEnvironmentVariable(urlVariable, remoteUrl);
            Environment.SetEnvironmentVariable(keyVariable, _probeKey);
            Environment.SetEnvironmentVariable(phKeyVar, "phc_contract_test_token_12345");
            Environment.SetEnvironmentVariable(phHostVar, "https://eu.i.posthog.com");
            Environment.SetEnvironmentVariable(retDaysVar, "14");
            Environment.SetEnvironmentVariable(maxMbVar, "250");
            Exception localStripOk = InvokeHook(preprocess, step, buildReport);
            string lsJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object lsLoaded = string.IsNullOrEmpty(lsJson) ? null : JsonUtility.FromJson(lsJson, configType);
            Record("buildStep.releaseLocalStripsExistingSecretsAndReadsRetention",
                localStripOk == null && lsLoaded != null
                && ReadStringField(lsLoaded, "releaseBackend") == "local"
                && string.IsNullOrEmpty(ReadStringField(lsLoaded, "serverUrl"))
                && string.IsNullOrEmpty(ReadStringField(lsLoaded, "uploadKey"))
                && string.IsNullOrEmpty(ReadStringField(lsLoaded, "posthogApiKey"))
                && Equals(configType.GetField("localRetentionDays")?.GetValue(lsLoaded), 14)
                && Equals(configType.GetField("localMaxSizeMegabytes")?.GetValue(lsLoaded), 250),
                localStripOk != null ? Describe(localStripOk) : "retention=" + configType.GetField("localRetentionDays")?.GetValue(lsLoaded));
            InvokeHook(postprocess, step, buildReport);

            // GCP uses a distinct, keyless TextAsset, even with credentials for both other backends present.
            string ingestVar = ConstString(stepType, "GcpIngestUrlVariable");
            string buildVar = ConstString(stepType, "GcpBuildNoVariable");
            string sampleVar = ConstString(stepType, "GcpSampleBpsVariable");
            const string summaryUrl = "https://logkit-test-xyz.a.run.app/v1/session-summary";
            try
            {
                Environment.SetEnvironmentVariable(relBackendVar, "gcp");
                Environment.SetEnvironmentVariable(ingestVar, summaryUrl);
                Environment.SetEnvironmentVariable(buildVar, "990001");
                Environment.SetEnvironmentVariable(sampleVar, "10000");
                Exception gcpError = InvokeHook(preprocess, step, buildReport);
                string expected = "{\"releaseBackend\":\"gcp\",\"gcpIngestUrl\":\"" + summaryUrl +
                    "\",\"gcpBuildNo\":990001,\"gcpSampleBps\":10000}";
                Record("buildStep.gcpOnlyPublicConfig", gcpError == null && File.Exists(configPath) &&
                    File.ReadAllText(configPath) == expected, gcpError == null ? "unexpected GCP asset" : Describe(gcpError));
                InvokeHook(postprocess, step, buildReport);

                EditorUserBuildSettings.development = true;
                Environment.SetEnvironmentVariable(devUploadVar, "enabled");
                Exception ordinaryDev = InvokeHook(preprocess, step, buildReport);
                object ordinaryConfig = File.Exists(configPath) ? JsonUtility.FromJson(File.ReadAllText(configPath), configType) : null;
                Record("buildStep.releaseGcpDoesNotSelectDevelopmentGcp", ordinaryDev == null && ordinaryConfig != null &&
                    ReadStringField(ordinaryConfig, "uploadKey") == _probeKey &&
                    string.IsNullOrEmpty(ReadStringField(ordinaryConfig, "gcpIngestUrl")), "development must keep its own choice");
                InvokeHook(postprocess, step, buildReport);

                Environment.SetEnvironmentVariable(relBackendVar, "posthog");
                Environment.SetEnvironmentVariable(devUploadVar, "gcp");
                Exception devGcp = InvokeHook(preprocess, step, buildReport);
                string devExpected = expected.Replace("releaseBackend", "developmentBackend");
                Record("buildStep.developmentGcpOnlyPublicConfig", devGcp == null && File.Exists(configPath) &&
                    File.ReadAllText(configPath) == devExpected, devGcp == null ? "unexpected dev asset" : Describe(devGcp));
                InvokeHook(postprocess, step, buildReport);
                Environment.SetEnvironmentVariable(buildVar, "0");
                Environment.SetEnvironmentVariable(optionalVariable, "1");
                Exception devInvalid = InvokeHook(preprocess, step, buildReport);
                Record("buildStep.developmentGcpRejectsInvalidBuild", devInvalid != null &&
                    NameOf(devInvalid) == "BuildFailedException" && CountResidue(assetsFolder, resourceName) == 0,
                    "invalid dev settings must stop without fallback");
                Environment.SetEnvironmentVariable(optionalVariable, null);
                Environment.SetEnvironmentVariable(buildVar, "990001");
                EditorUserBuildSettings.development = false;
                Environment.SetEnvironmentVariable(relBackendVar, "disabled");
                Exception otherRelease = InvokeHook(preprocess, step, buildReport);
                object otherConfig = File.Exists(configPath) ? JsonUtility.FromJson(File.ReadAllText(configPath), configType) : null;
                Record("buildStep.developmentGcpDoesNotSelectReleaseGcp", otherRelease == null && otherConfig != null &&
                    ReadStringField(otherConfig, "releaseBackend") == "disabled" &&
                    string.IsNullOrEmpty(ReadStringField(otherConfig, "gcpIngestUrl")), "release must keep its own choice");
                InvokeHook(postprocess, step, buildReport);
                Environment.SetEnvironmentVariable(devUploadVar, previousDevUpload);
                Environment.SetEnvironmentVariable(relBackendVar, "gcp");
                Environment.SetEnvironmentVariable(sampleVar, null);
                Exception noRate = InvokeHook(preprocess, step, buildReport);
                Record("buildStep.gcpNoRateStopsCollection", noRate == null && File.Exists(configPath) &&
                    File.ReadAllText(configPath) == expected.Replace("10000}", "0}"), "missing rate must mean zero");
                InvokeHook(postprocess, step, buildReport);
                Environment.SetEnvironmentVariable(optionalVariable, "1");
                foreach (string bad in new[] { ingestVar, buildVar, sampleVar })
                {
                    string prior = Environment.GetEnvironmentVariable(bad);
                    Environment.SetEnvironmentVariable(bad, bad == ingestVar ? summaryUrl + "?bad=1" : bad == buildVar ? "0" : "10001");
                    Exception invalid = InvokeHook(preprocess, step, buildReport);
                    Record("buildStep.reject." + bad, invalid != null && NameOf(invalid) == "BuildFailedException" &&
                        CountResidue(assetsFolder, resourceName) == 0, "invalid GCP setting must stop even an optional build");
                    Environment.SetEnvironmentVariable(bad, prior);
                }
            }
            finally
            {
                ClearBuildEnvironment(ingestVar, buildVar, sampleVar, optionalVariable);
                Environment.SetEnvironmentVariable(devUploadVar, previousDevUpload);
                Environment.SetEnvironmentVariable(relBackendVar, "local");
                InvokeHook(postprocess, step, buildReport);
            }

            // 개발 빌드는 LOGKIT_RELEASE_BACKEND=local 이 있어도 기존 LogKit 개발 설정을 유지
            EditorUserBuildSettings.development = true;
            Exception devUnaffected = InvokeHook(preprocess, step, buildReport);
            string duJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            object duLoaded = string.IsNullOrEmpty(duJson) ? null : JsonUtility.FromJson(duJson, configType);
            Record("buildStep.releaseLocalDoesNotAffectDevelopmentBuild",
                devUnaffected == null && duLoaded != null
                && ReadStringField(duLoaded, "serverUrl") == remoteUrl
                && ReadStringField(duLoaded, "uploadKey") == _probeKey
                && string.IsNullOrEmpty(ReadStringField(duLoaded, "releaseBackend")),
                devUnaffected != null ? Describe(devUnaffected) : "hasUrl=" + !string.IsNullOrEmpty(ReadStringField(duLoaded, "serverUrl")));
            InvokeHook(postprocess, step, buildReport);

            // 잘못된 LOGKIT_RELEASE_BACKEND 오타는 릴리스 빌드 실패로 차단
            EditorUserBuildSettings.development = false;
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            ClearBuildEnvironment(retDaysVar, maxMbVar, null, null);
            Environment.SetEnvironmentVariable(relBackendVar, "invalid_typo");
            Exception badBackend = InvokeHook(preprocess, step, buildReport);
            Record("buildStep.releaseRejectsInvalidBackendName",
                badBackend != null && NameOf(badBackend) == "BuildFailedException" && CountResidue(assetsFolder, resourceName) == 0,
                badBackend == null ? "accepted invalid backend" : "type=" + NameOf(badBackend));

            // UserSettings/LogKitLocal.json 에서 releaseBackend=local 폴백 동작
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            LogKitLocalConfig.Save(new LogKitLocalConfig
            {
                serverUrl = remoteUrl,
                apiKey = _probeKey,
                uploadInEditor = true,
                releaseBackend = "local",
                localRetentionDays = 10,
                localMaxSizeMegabytes = 50,
                posthogApiKey = "phc_should_not_be_injected"
            });
            try
            {
                Exception cfgLocalOk = InvokeHook(preprocess, step, buildReport);
                string clJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
                object clLoaded = string.IsNullOrEmpty(clJson) ? null : JsonUtility.FromJson(clJson, configType);
                Record("buildStep.localConfigReleaseUsesLocalBackend",
                    cfgLocalOk == null && clLoaded != null
                    && ReadStringField(clLoaded, "releaseBackend") == "local"
                    && string.IsNullOrEmpty(ReadStringField(clLoaded, "serverUrl"))
                    && string.IsNullOrEmpty(ReadStringField(clLoaded, "uploadKey"))
                    && string.IsNullOrEmpty(ReadStringField(clLoaded, "posthogApiKey"))
                    && Equals(configType.GetField("localRetentionDays")?.GetValue(clLoaded), 10)
                    && Equals(configType.GetField("localMaxSizeMegabytes")?.GetValue(clLoaded), 50),
                    cfgLocalOk != null ? Describe(cfgLocalOk) : "backend=" + ReadStringField(clLoaded, "releaseBackend"));
                InvokeHook(postprocess, step, buildReport);
            }
            finally
            {
                LogKitLocalConfig.Delete();
                ClearBuildEnvironment(retDaysVar, maxMbVar, null, null);
            }

            // 로컬 UserSettings/LogKitLocal.json 폴백: 환경변수 없이 릴리스/개발 빌드 모두 자동 주입
            EditorUserBuildSettings.development = false;
            ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
            LogKitLocalConfig.Save(new LogKitLocalConfig
            {
                serverUrl = remoteUrl,
                apiKey = _probeKey,
                uploadInEditor = true,
                posthogHost = "https://us.i.posthog.com",
                posthogApiKey = "phc_local_fallback_token"
            });
            try
            {
                Exception localRelOk = InvokeHook(preprocess, step, buildReport);
                string lrJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
                object lrLoaded = string.IsNullOrEmpty(lrJson) ? null : JsonUtility.FromJson(lrJson, configType);
                Record("buildStep.localConfigReleaseUsesPostHogOnly",
                    localRelOk == null && lrLoaded != null
                    && ReadStringField(lrLoaded, "releaseBackend") == "posthog"
                    && ReadStringField(lrLoaded, "posthogApiKey") == "phc_local_fallback_token"
                    && string.IsNullOrEmpty(ReadStringField(lrLoaded, "serverUrl"))
                    && string.IsNullOrEmpty(ReadStringField(lrLoaded, "uploadKey")),
                    localRelOk != null ? Describe(localRelOk) : "backend=" + ReadStringField(lrLoaded, "releaseBackend"));
                InvokeHook(postprocess, step, buildReport);

                EditorUserBuildSettings.development = true;
                Exception localDevOk = InvokeHook(preprocess, step, buildReport);
                string ldJson = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
                object ldLoaded = string.IsNullOrEmpty(ldJson) ? null : JsonUtility.FromJson(ldJson, configType);
                Record("buildStep.localConfigDevUsesLogKitOnly",
                    localDevOk == null && ldLoaded != null
                    && ReadStringField(ldLoaded, "serverUrl") == remoteUrl
                    && ReadStringField(ldLoaded, "uploadKey") == _probeKey
                    && string.IsNullOrEmpty(ReadStringField(ldLoaded, "posthogApiKey")),
                    localDevOk != null ? Describe(localDevOk) : "hasUrl=" + !string.IsNullOrEmpty(ReadStringField(ldLoaded, "serverUrl")));
                InvokeHook(postprocess, step, buildReport);
            }
            finally
            {
                LogKitLocalConfig.Delete();
            }
        }
        finally
        {
            EditorUserBuildSettings.development = prevDevSetting;
            ClearBuildEnvironment(phKeyVar, phHostVar, relBackendVar, null);
        }

        // 3-6c) PostHogClient 런타임 계약(PII 마스킹·$exception·중복제거·세션 상한·session_end 지표)
        RunPostHogClientChecks();

        // 3-6d) Local 전용 모드 런타임 계약(민감정보 마스킹·업로드 차단·보관 정리·환경/성능 진단·ZIP 내보내기)
        RunGroup("local", RunLocalModeChecks);

        ClearBuildEnvironment(optionalVariable, urlVariable, keyVariable, allowVariable);
        Environment.SetEnvironmentVariable(FailProbeVariable, null);

        // 3-7) 예외 메시지와 Unity 로그 어디에도 더미 키가 나오지 않는지 마지막으로 확인한다.
        int leakInMessages = 0;
        foreach (CheckResult check in Checks)
        {
            if (Contains(check.detail, _probeKey))
            {
                leakInMessages++;
            }
        }

        Record("buildStep.checkDetailsNeverCarryTheKey", leakInMessages == 0, "details carrying the key=" + leakInMessages.ToString(CultureInfo.InvariantCulture));

        InvokeHook(postprocess, step, buildReport);
        Record("buildStep.finishedWithNoResidue", CountResidue(assetsFolder, resourceName) == 0,
            "residue=" + CountResidue(assetsFolder, resourceName));
    }

    private static void RunPostHogClientChecks()
    {
        Type clientType = typeof(GameLogger).Assembly.GetType("LogKit.PostHogClient");
        Record("posthog.typeLoaded", clientType != null, clientType == null ? "missing" : clientType.FullName);
        if (clientType == null) return;

        BindingFlags anyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        BindingFlags anyInst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        MethodInfo scrub = clientType.GetMethod("ScrubPiiPaths", anyStatic);
        string scrubbed = (string)scrub.Invoke(null, new object[] { @"Error at C:\Users\JohnDoe\AppData\foo.cs and /Users/Jane/bar.cs and /home/alice/baz.cs" });
        Record("posthog.scrubsPiiUserPaths",
            !Contains(scrubbed, "JohnDoe") && !Contains(scrubbed, "Jane") && !Contains(scrubbed, "alice") && Contains(scrubbed, "<redacted>"),
            Shorten(scrubbed));

        MethodInfo normalizeHost = clientType.GetMethod("NormalizeHost", anyStatic);
        string norm = (string)normalizeHost.Invoke(null, new object[] { "https://eu.i.posthog.com/batch/" });
        Record("posthog.normalizesHost", norm == "https://eu.i.posthog.com", "norm=" + norm);

        ConstructorInfo ctor = clientType.GetConstructors(anyInst)[0];
        object client = ctor.Invoke(new object[]
        {
            "https://us.i.posthog.com", "phc_contract_test", "anon-1", "sess-1", "1.0.0", "6000.3", "WindowsPlayer",
            5, 2, 2, null
        });

        MethodInfo enqCustom = clientType.GetMethod("EnqueueCustomEvent", anyInst);
        bool ev1 = (bool)enqCustom.Invoke(client, new object[] { "run_end", "Main", "{\"gold\":100}" });
        bool ev2 = (bool)enqCustom.Invoke(client, new object[] { "rebirth", "Main", "{\"tier\":2}" });
        bool ev3 = (bool)enqCustom.Invoke(client, new object[] { "over_cap", "Main", "{}" });
        Record("posthog.enforcesCustomEventCap", ev1 && ev2 && !ev3, "ev1=" + ev1 + " ev2=" + ev2 + " ev3=" + ev3);

        MethodInfo enqEx = clientType.GetMethod("EnqueueException", anyInst);
        bool ex1 = (bool)enqEx.Invoke(client, new object[] { "NullReferenceException", "boom at C:\\Users\\SecretName\\a.cs", "Foo.Bar() (at Assets/Foo.cs:42)", "fatal", "Main", false });
        bool exDup = (bool)enqEx.Invoke(client, new object[] { "NullReferenceException", "boom at C:\\Users\\SecretName\\a.cs", "Foo.Bar() (at Assets/Foo.cs:42)", "fatal", "Main", false });
        bool ex2 = (bool)enqEx.Invoke(client, new object[] { "InvalidOperationException", "other", "Baz.Qux() (at Assets/Baz.cs:10)", "error", "Main", true });
        bool ex3 = (bool)enqEx.Invoke(client, new object[] { "ArgumentException", "third", "", "error", "Main", true });
        Record("posthog.deduplicatesAndCapsExceptions", ex1 && !exDup && ex2 && !ex3, "ex1=" + ex1 + " dup=" + exDup + " ex2=" + ex2 + " ex3=" + ex3);

        MethodInfo buildEnd = clientType.GetMethod("BuildSessionEndPropertiesJson", anyStatic);
        string endJson = (string)buildEnd.Invoke(null, new object[]
        {
            123.46, true, 2, new[] { new MetricSample { key = "StompCount", count = 10, sum = 250.0 } }
        });
        Record("posthog.sessionEndIncludesMetrics",
            Contains(endJson, "\"duration_sec\":123.5") && Contains(endJson, "\"StompCount\":{\"count\":10,\"sum\":250,\"avg\":25}"),
            Shorten(endJson));

        // Strict Opt-in consent lifecycle + Editor stays on LogKit regardless of telemetry consent.
        bool hadDecision = GameLogger.HasConsentDecision;
        bool prevTel = GameLogger.IsTelemetryEnabled;
        try
        {
            GameLogger.ResetConsent();
            bool undecidedDefault = !GameLogger.HasConsentDecision && !GameLogger.IsTelemetryEnabled
                && !PlayerPrefs.HasKey("LogKit.AnonymousId");
            GameLogger.ConfigurePostHog(requireConsent: false);
            bool optOutModeDefault = !GameLogger.HasConsentDecision && GameLogger.IsTelemetryEnabled;
            GameLogger.ConfigurePostHog(requireConsent: true);
            Record("posthog.consentDefaultsToUndecidedAndDisabled",
                undecidedDefault && optOutModeDefault && !GameLogger.IsTelemetryEnabled,
                "undecidedDefault=" + undecidedDefault + " optOutModeDefault=" + optOutModeDefault);

            GameLogger.SetTelemetryEnabled(true);
            bool optedIn = GameLogger.HasConsentDecision && GameLogger.IsTelemetryEnabled;
            PlayerPrefs.SetString("LogKit.AnonymousId", "contract-anon-id");
            GameLogger.SetTelemetryEnabled(false);
            bool optedOut = GameLogger.HasConsentDecision && !GameLogger.IsTelemetryEnabled
                && !PlayerPrefs.HasKey("LogKit.AnonymousId");
            Record("posthog.optInAndOptOutDeleteAnonymousId",
                optedIn && optedOut,
                "optedIn=" + optedIn + " optedOut=" + optedOut);

            GameLogger.SetTelemetryEnabled(true);
            GameLogger.Track("contract_test_event", new BoundsWireShape { scene = "Main" });
            GameLogger.TrackJson("contract_test_json", "{\"ok\":true}");
            Record("posthog.editorStaysOnLogKitAndOptOutWorks",
                GameLogger.ActiveBackend == TelemetryBackend.LogKit && optedOut && GameLogger.IsTelemetryEnabled,
                "backend=" + GameLogger.ActiveBackend + " optedOut=" + optedOut);
        }
        finally
        {
            GameLogger.ConfigurePostHog(requireConsent: true);
            if (hadDecision)
                GameLogger.SetTelemetryEnabled(prevTel);
            else
                GameLogger.ResetConsent();
        }
    }

    private static void RunLocalModeChecks()
    {
        BindingFlags anyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        BindingFlags anyInst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        Assembly runtimeAsm = typeof(GameLogger).Assembly;

        // 1) TelemetryBackend enum 호환 값
        Record("local.enumValuePreservesBackwardCompat",
            (int)TelemetryBackend.LogKit == 0
            && (int)TelemetryBackend.PostHog == 1
            && (int)TelemetryBackend.Disabled == 2
            && (int)TelemetryBackend.Local == 3,
            "Local=" + (int)TelemetryBackend.Local);

        // 2) LogSanitizer 민감 정보·PII 마스킹 (어셈블리 Version 및 스택 프레임 보존)
        Type sanitizerType = runtimeAsm.GetType("LogKit.LogSanitizer");
        MethodInfo scrubSensitive = sanitizerType?.GetMethod("ScrubSensitiveData", anyStatic);
        string dirtySample = "path=C:\\Users\\AliceUser\\file.cs unix=/home/bobuser/x.log "
            + "ph=phc_dummy_token_987654321 auth=Bearer eyJSecretTokenVal "
            + "json={\"apiKey\":\"secret-api-val\",\"password\":\"myPass123\"} "
            + "url=http://203.0.113.45:5000/api?key=querySecret "
            + "steam=76561198012345678 mail=tester@example.com "
            + "keep=UnityEngine, Version=4.0.0.0 frame=Foo@Assets/Bar.cs:12";
        string cleaned = scrubSensitive != null ? (string)scrubSensitive.Invoke(null, new object[] { dirtySample }) : string.Empty;
        Record("local.sanitizerScrubsPiiAndSecrets",
            !Contains(cleaned, "AliceUser") && !Contains(cleaned, "bobuser")
            && !Contains(cleaned, "phc_dummy_token_987654321") && !Contains(cleaned, "eyJSecretTokenVal")
            && !Contains(cleaned, "secret-api-val") && !Contains(cleaned, "myPass123")
            && !Contains(cleaned, "203.0.113.45") && !Contains(cleaned, "querySecret")
            && !Contains(cleaned, "76561198012345678") && !Contains(cleaned, "tester@example.com")
            && Contains(cleaned, "Version=4.0.0.0") && Contains(cleaned, "Foo@Assets/Bar.cs:12"),
            Shorten(cleaned));

        // 3) localOnly=true 세션은 업로드 목록과 LogShipper 모두에서 완전 차단 (파일 손상·격리·삭제 금지)
        string tempDir = Path.Combine(Path.GetTempPath(), "logkit-local-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string localPath;
            string normalPath;
            using (var lw = new LogFileWriter(tempDir, "sess-local-only"))
            {
                lw.WriteSession(new LogSessionHeader { sessionId = "sess-local-only", startedAtUtc = DateTime.UtcNow.ToString("o"), localOnly = true });
                lw.AppendEntries(new List<LogEntry> { new LogEntry { timestampUtc = DateTime.UtcNow.ToString("o"), level = "Info", category = "Test", message = "stay-local" } });
                localPath = lw.CurrentFilePath;
            }
            using (var nw = new LogFileWriter(tempDir, "sess-normal"))
            {
                nw.WriteSession(new LogSessionHeader { sessionId = "sess-normal", startedAtUtc = DateTime.UtcNow.ToString("o"), localOnly = false });
                nw.AppendEntries(new List<LogEntry> { new LogEntry { timestampUtc = DateTime.UtcNow.ToString("o"), level = "Info", category = "Test", message = "can-upload" } });
                normalPath = nw.CurrentFilePath;
            }

            List<string> uploadables = LogFileWriter.GetUploadableFilePaths(tempDir, "current-sess");
            Record("local.localOnlyHeaderBlocksUploadableList",
                LogFileWriter.IsLocalOnlySession(localPath)
                && !LogFileWriter.IsLocalOnlySession(normalPath)
                && !uploadables.Contains(localPath)
                && uploadables.Contains(normalPath),
                "uploadables=" + uploadables.Count);

            var dummyUploader = new LogUploader("http://127.0.0.1:1/unreachable", "dummy", 1);
            var shipper = new LogShipper(localPath);
            ShipResult shipResult = shipper.Ship(dummyUploader, final: true, endedCleanly: true);
            Record("local.shipperRefusesLocalOnlyWithoutUploadOrQuarantine",
                shipResult == ShipResult.NotReady && File.Exists(localPath) && !File.Exists(localPath + ".corrupt"),
                "shipResult=" + shipResult + " exists=" + File.Exists(localPath));

            // 4) PruneLocalLogs: 비정상 종료 잔여 .lock/.tmp 정리 + 크래시 본문 보존 + 기간/용량 초과 오래된 세션 삭제 + 활성 세션 보호
            string pruneDir = Path.Combine(tempDir, "prune");
            Directory.CreateDirectory(pruneDir);
            DateTime fakeNow = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            using (var activeWriter = new LogFileWriter(pruneDir, "sess-active"))
            {
                activeWriter.WriteSession(new LogSessionHeader { sessionId = "sess-active", localOnly = true });

                // 크래시 잔여 세션 (최근, stale unlocked .lock + .tmp 동반)
                string crashJsonl = Path.Combine(pruneDir, "sess-crash.jsonl");
                string crashMetrics = Path.Combine(pruneDir, "sess-crash.metrics.json");
                string crashLock = Path.Combine(pruneDir, "sess-crash.lock");
                string crashTmp = Path.Combine(pruneDir, "sess-crash.metrics.json.tmp");
                File.WriteAllText(crashJsonl, "{\"sessionId\":\"sess-crash\",\"localOnly\":true}\n");
                File.WriteAllText(crashMetrics, "{\"metrics\":[]}");
                File.WriteAllText(crashLock, string.Empty);
                File.WriteAllText(crashTmp, "partial");
                File.SetLastWriteTimeUtc(crashJsonl, fakeNow.AddHours(-1));
                File.SetLastWriteTimeUtc(crashMetrics, fakeNow.AddHours(-1));

                // 보관 기간 초과 세션 (10일 전)
                string expiredJsonl = Path.Combine(pruneDir, "sess-expired.jsonl");
                string expiredSummary = Path.Combine(pruneDir, "sess-expired.summary.json");
                File.WriteAllText(expiredJsonl, "{\"sessionId\":\"sess-expired\",\"localOnly\":true}\n");
                File.WriteAllText(expiredSummary, "{}");
                File.SetLastWriteTimeUtc(expiredJsonl, fakeNow.AddDays(-10));
                File.SetLastWriteTimeUtc(expiredSummary, fakeNow.AddDays(-10));

                // 용량 초과 유발용 오래된 세션 (3일 전, 4KB)
                string bigOldJsonl = Path.Combine(pruneDir, "sess-big-old.jsonl");
                File.WriteAllText(bigOldJsonl, new string('A', 4096));
                File.SetLastWriteTimeUtc(bigOldJsonl, fakeNow.AddDays(-3));

                MethodInfo pruneInternal = typeof(LogFileWriter).GetMethod(
                    "PruneLocalLogs",
                    BindingFlags.Static | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(string), typeof(string), typeof(int), typeof(long), typeof(DateTime) },
                    null);
                pruneInternal.Invoke(null, new object[] { pruneDir, "sess-active", 7, 2048L, fakeNow });

                Record("local.pruneCleansStaleArtifactsAndRespectsAgeAndSize",
                    File.Exists(activeWriter.CurrentFilePath) && LogFileWriter.IsSessionLocked(activeWriter.CurrentFilePath)
                    && File.Exists(crashJsonl) && File.Exists(crashMetrics)
                    && !File.Exists(crashLock) && !File.Exists(crashTmp)
                    && !File.Exists(expiredJsonl) && !File.Exists(expiredSummary)
                    && !File.Exists(bigOldJsonl),
                    "active=" + File.Exists(activeWriter.CurrentFilePath)
                    + " crashKept=" + File.Exists(crashJsonl)
                    + " staleLockGone=" + !File.Exists(crashLock)
                    + " expiredGone=" + !File.Exists(expiredJsonl)
                    + " bigOldGone=" + !File.Exists(bigOldJsonl));

                // 5) ExportSessionLogsZip: 현재 잠긴 활성 세션 포함 ZIP 생성 확인
                activeWriter.WriteMetrics(new[] { new MetricSample { key = "WindowAvgFps", count = 3, sum = 180.0 } });
                activeWriter.WriteSummaryJson("{\"schemaVersion\":1,\"sessionId\":\"sess-active\"}");
                string zipPath = Path.Combine(tempDir, "export-test.zip");
                string exported = LogFileWriter.ExportSessionLogsZip(pruneDir, zipPath, 5);
                int zipEntries = 0;
                bool hasActiveJsonl = false;
                bool hasActiveSummary = false;
                if (!string.IsNullOrEmpty(exported) && File.Exists(exported))
                {
                    using (var zfs = new FileStream(exported, FileMode.Open, FileAccess.Read))
                    using (var archive = new ZipArchive(zfs, ZipArchiveMode.Read))
                    {
                        zipEntries = archive.Entries.Count;
                        foreach (ZipArchiveEntry ze in archive.Entries)
                        {
                            if (ze.Name == "sess-active.jsonl") hasActiveJsonl = true;
                            if (ze.Name == "sess-active.summary.json") hasActiveSummary = true;
                        }
                    }
                }
                Record("local.exportZipIncludesActiveSessionAndSummary",
                    !string.IsNullOrEmpty(exported) && hasActiveJsonl && hasActiveSummary && zipEntries >= 3,
                    "entries=" + zipEntries + " activeJsonl=" + hasActiveJsonl + " summary=" + hasActiveSummary);
            }

            // 6) LogKitDiagnostics: 실행 환경 스냅샷(PII 제외) + 성능 집계 정확성 + 요약 리포트 + 정상상태 0-할당 확인
            Type diagType = runtimeAsm.GetType("LogKit.LogKitDiagnostics");
            MethodInfo collectEnv = diagType?.GetMethod("CollectEnvironmentSnapshot", anyStatic);
            object envObj = collectEnv?.Invoke(null, null);
            string envJson = envObj != null ? (string)envObj.GetType().GetMethod("ToCompactJson", anyInst).Invoke(envObj, null) : string.Empty;
            Record("local.diagnosticsEnvironmentExcludesDeviceIdentifiers",
                !string.IsNullOrEmpty(envJson)
                && Contains(envJson, "\"os\":")
                && Contains(envJson, "\"logicalProcessors\":")
                && Contains(envJson, "\"graphicsApi\":")
                && Contains(envJson, "\"unityVersion\":")
                && !Contains(envJson, "deviceName")
                && !Contains(envJson, "deviceUniqueIdentifier"),
                Shorten(envJson));

            Type samplerType = diagType?.GetNestedType("PerformanceSampler", BindingFlags.NonPublic | BindingFlags.Public);
            object sampler = samplerType != null ? Activator.CreateInstance(samplerType, anyInst, null, new object[] { 1f }, null) : null;
            try
            {
                MethodInfo recordFrame = samplerType.GetMethod("RecordFrame", anyInst);
                MethodInfo tryConsume = samplerType.GetMethod("TryConsumeWindow", anyInst);
                for (int i = 0; i < 95; i++) recordFrame.Invoke(sampler, new object[] { 0.016f });
                for (int i = 0; i < 4; i++) recordFrame.Invoke(sampler, new object[] { 0.025f });
                recordFrame.Invoke(sampler, new object[] { 0.050f });

                object[] consumeArgs = new object[] { null };
                bool consumed = (bool)tryConsume.Invoke(sampler, consumeArgs);
                string winJson = (string)consumeArgs[0];

                MethodInfo buildSummary = diagType.GetMethod("BuildLocalSummaryReportJson", anyStatic);
                string summaryJson = (string)buildSummary.Invoke(null, new object[]
                {
                    new LogSessionHeader { sessionId = "diag-sess", startedAtUtc = DateTime.UtcNow.ToString("o"), localOnly = true },
                    DateTime.UtcNow.ToString("o"),
                    1.67,
                    true,
                    envObj,
                    sampler,
                    new[]
                    {
                        new MetricSample { key = "WindowAvgFps", count = 2, sum = 120.0 },
                        new MetricSample { key = "WindowLow1pFps", count = 2, sum = 90.0 },
                        new MetricSample { key = "WindowMaxFrameMs", count = 2, sum = 44.0 },
                        new MetricSample { key = "WindowActiveChunks", count = 2, sum = 30.0 }
                    }
                });

                Record("local.diagnosticsPerformanceComputesExactStatsAndSummary",
                    consumed && !string.IsNullOrEmpty(winJson)
                    && Contains(winJson, "\"frames\":100")
                    && Contains(winJson, "\"low1pFps\":20")
                    && Contains(winJson, "\"p95FrameMs\":16")
                    && Contains(winJson, "\"p99FrameMs\":25")
                    && Contains(winJson, "\"maxFrameMs\":50")
                    && Contains(summaryJson, "\"WindowAvgFps\": {\"count\":2,\"sum\":120,\"avg\":60}")
                    && Contains(summaryJson, "\"WindowLow1pFps\": {\"count\":2,\"sum\":90,\"avg\":45}")
                    && Contains(summaryJson, "\"WindowMaxFrameMs\": {\"count\":2,\"sum\":44,\"avg\":22}")
                    && Contains(summaryJson, "\"WindowActiveChunks\": {\"count\":2,\"sum\":30,\"avg\":15}"),
                    Shorten(winJson));

                // 정상 상태 GC 할당 / CPU 측정 (2000 프레임 RecordFrame)
                for (int i = 0; i < 64; i++) recordFrame.Invoke(sampler, new object[] { 0.016f });
                Action<float> recordDelegate = (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), sampler, recordFrame);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long memBefore = GC.GetTotalMemory(true);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < 2000; i++) recordDelegate(0.0166f);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                long memAfter = GC.GetTotalMemory(false);
                long allocDelta = Math.Max(0L, memAfter - memBefore);
                double usPerFrame = ((t1 - t0) * 1000000.0 / System.Diagnostics.Stopwatch.Frequency) / 2000.0;
                Record("local.performanceSamplerZeroAllocSteadyState",
                    allocDelta <= 1024 && usPerFrame < 100.0,
                    "allocBytes2000Frames=" + allocDelta + " usPerFrame=" + usPerFrame.ToString("0.00", CultureInfo.InvariantCulture));
            }
            finally
            {
                (sampler as IDisposable)?.Dispose();
            }

            // 7) 격리된 GameLogger Local 백엔드 통합: 기존 게임 메트릭 + Track + PII 마스킹 + 0 업로더 + 종료 플러시/요약 리포트
            Type loggerType = typeof(GameLogger);
            FieldInfo instanceField = loggerType.GetField("_instance", anyStatic);
            object prevInstance = instanceField.GetValue(null);
            GameObject holder = new GameObject("LogKitLocalModeProbe");
            holder.hideFlags = HideFlags.HideAndDontSave;
            holder.SetActive(false);
            string rtDir = Path.Combine(tempDir, "runtime-local");
            Directory.CreateDirectory(rtDir);
            try
            {
                GameLogger probe = holder.AddComponent<GameLogger>();
                loggerType.GetField("_activeBackend", anyInst).SetValue(probe, TelemetryBackend.Local);
                loggerType.GetField("_uploadEnabled", anyInst).SetValue(probe, false);
                loggerType.GetField("_bootstrapped", anyInst).SetValue(probe, true);
                loggerType.GetField("_captureActive", anyInst).SetValue(probe, true);
                loggerType.GetField("_logDirectory", anyInst).SetValue(probe, rtDir);
                loggerType.GetField("_sessionId", anyInst).SetValue(probe, "rt-local-sess");
                loggerType.GetField("_sessionStartTimeUtc", anyInst).SetValue(probe, DateTime.UtcNow.AddSeconds(-5));
                loggerType.GetField("_sessionStartedAtUtc", anyInst).SetValue(probe, DateTime.UtcNow.AddSeconds(-5).ToString("o"));
                loggerType.GetField("_sessionHeader", anyInst).SetValue(probe, new LogSessionHeader
                {
                    sessionId = "rt-local-sess",
                    startedAtUtc = DateTime.UtcNow.AddSeconds(-5).ToString("o"),
                    appVersion = "1.0.0",
                    unityVersion = Application.unityVersion,
                    isEditor = false,
                    platform = "WindowsPlayer",
                    localOnly = true
                });
                loggerType.GetField("_writer", anyInst).SetValue(probe, new LogFileWriter(rtDir, "rt-local-sess"));
                loggerType.GetField("_environmentSnapshot", anyInst).SetValue(probe, envObj);
                loggerType.GetField("_performanceSampler", anyInst).SetValue(probe, Activator.CreateInstance(samplerType, anyInst, null, new object[] { 10f }, null));
                instanceField.SetValue(null, probe);

                GameLogger.Measure("WindowAvgFps", 62.5);
                GameLogger.Measure("WindowLow1pFps", 48.2);
                GameLogger.Measure("WindowMaxFrameMs", 22.4);
                GameLogger.Measure("WindowActiveChunks", 16);
                GameLogger.Track("run_end", new BoundsWireShape { scene = "Main" });
                GameLogger.Info("Diag", "User C:\\Users\\SecretPlayer\\save.dat steam=76561198099999999 ip=198.51.100.7 Bearer tokXYZ");

                LogKitStatusSnapshot snap = GameLogger.GetStatusSnapshot();
                GameLogger.FlushNow(1000);
                loggerType.GetMethod("TriggerQuitFlush", anyInst).Invoke(probe, new object[] { 1000 });

                string rtJsonl = Path.Combine(rtDir, "rt-local-sess.jsonl");
                string rtMetrics = Path.Combine(rtDir, "rt-local-sess.metrics.json");
                string rtSummary = Path.Combine(rtDir, "rt-local-sess.summary.json");
                string jsonlText = File.Exists(rtJsonl) ? File.ReadAllText(rtJsonl) : string.Empty;
                string metricsText = File.Exists(rtMetrics) ? File.ReadAllText(rtMetrics) : string.Empty;
                string summaryText = File.Exists(rtSummary) ? File.ReadAllText(rtSummary) : string.Empty;

                bool noUploader = loggerType.GetField("_uploader", anyInst).GetValue(probe) == null
                    && loggerType.GetField("_shipper", anyInst).GetValue(probe) == null
                    && loggerType.GetField("_postHogClient", anyInst).GetValue(probe) == null;

                Record("local.isolatedRuntimeRecordsGameMetricsAndScrubsPiiWithoutNetwork",
                    noUploader
                    && snap.activeBackend == "Local" && snap.lastUploadStatus == "LocalOnly" && !snap.uploadEnabled && string.IsNullOrEmpty(snap.serverUrl)
                    && Contains(jsonlText, "\"localOnly\":true")
                    && Contains(jsonlText, "\"message\":\"run_end\"")
                    && !Contains(jsonlText, "SecretPlayer") && !Contains(jsonlText, "76561198099999999")
                    && !Contains(jsonlText, "198.51.100.7") && !Contains(jsonlText, "tokXYZ")
                    && Contains(metricsText, "WindowAvgFps") && Contains(metricsText, "WindowLow1pFps")
                    && Contains(metricsText, "WindowMaxFrameMs") && Contains(metricsText, "WindowActiveChunks")
                    && Contains(summaryText, "\"environment\":") && Contains(summaryText, "\"performance\":")
                    && !LogFileWriter.IsSessionLocked(rtJsonl),
                    "jsonl=" + jsonlText.Length + "B metrics=" + metricsText.Length + "B summary=" + summaryText.Length + "B");
            }
            finally
            {
                instanceField.SetValue(null, prevInstance);
                if (holder != null) UnityEngine.Object.DestroyImmediate(holder);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static Exception SeedRemoteBuild(object step, MethodInfo preprocess, object buildReport, string urlVariable, string keyVariable, string url)
    {
        ClearBuildEnvironment(null, urlVariable, keyVariable, null);
        Environment.SetEnvironmentVariable(urlVariable, url);
        Environment.SetEnvironmentVariable(keyVariable, _probeKey);
        return InvokeHook(preprocess, step, buildReport);
    }

    private static void ClearBuildEnvironment(string optionalVariable, string urlVariable, string keyVariable, string allowVariable)
    {
        string[] names = { optionalVariable, urlVariable, keyVariable, allowVariable };
        foreach (string name in names)
        {
            if (!string.IsNullOrEmpty(name))
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    /// <summary>에디터에서 Resources.Load로 설정을 읽을 수 있는지 확인한다. 배치모드에서도 Resources 폴더 직렬화가 동작해야 한다.</summary>
    private static bool LoadFromResourcesMatches(Type configType, string expectedUrl)
    {
        MethodInfo load = configType.GetMethod("Load", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (load == null)
        {
            return false;
        }

        AssetDatabase.Refresh();
        object loaded = load.Invoke(null, null);
        return loaded != null && ReadStringField(loaded, "serverUrl") == expectedUrl;
    }

    // ------------------------------------------------------------------------------------------------
    // 공통 헬퍼
    // ------------------------------------------------------------------------------------------------

    private static void OnUnityLogMessage(string condition, string stackTrace, LogType type)
    {
        _capturedMessages++;
        if (Contains(condition, _probeKey) || Contains(stackTrace, _probeKey))
        {
            _capturedLeaks++;
        }
    }

    private static void Record(string name, bool passed, string detail)
    {
        Checks.Add(new CheckResult { name = name, passed = passed, detail = Sanitize(detail ?? string.Empty) });
    }

    private static void WriteReport(string path, ContractReport report)
    {
        string json = JsonUtility.ToJson(report, true);
        // 리포트는 잘라 내지 않는다(잘린 JSON은 파서부터 깨진다). 더미 키만 지운다.
        json = Redact(json);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Application.dataPath);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    /// <summary>문자열에서 더미 키를 지우고 길이만 남긴다. 리포트·설명이 새어 나오는 통로가 되지 않게 한다.</summary>
    private static string Redact(string text)
    {
        return text.Replace(_probeKey, "[probe-key:" + _probeKey.Length.ToString(CultureInfo.InvariantCulture) + " chars]");
    }

    /// <summary>설명 문자열에서 더미 키를 지우고 길이도 묶는다. 항목 설명용이며 JSON 본문에는 쓰지 않는다.</summary>
    private static string Sanitize(string text)
    {
        string result = Redact(text);
        return result.Length <= DetailLimit ? result : result.Substring(0, DetailLimit) + "...";
    }

    private static string Describe(Exception exception)
    {
        if (exception == null)
        {
            return "none";
        }

        return NameOf(exception) + ": " + Sanitize(exception.Message ?? string.Empty);
    }

    private static string NameOf(Exception exception)
    {
        return exception == null ? string.Empty : exception.GetType().Name;
    }

    private static string Shorten(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= 24 ? text : text.Substring(0, 24) + "...";
    }

    private static Exception InvokeHook(MethodInfo hook, object target, object reportArgument)
    {
        try
        {
            hook.Invoke(target, new[] { reportArgument });
            return null;
        }
        catch (TargetInvocationException wrapped) when (wrapped.InnerException != null)
        {
            return wrapped.InnerException;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static Type FindType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type found = assembly.GetType(fullName, false);
            if (found != null)
            {
                return found;
            }
        }

        return Type.GetType(fullName, false);
    }

    private static string ConstString(Type type, string fieldName)
    {
        FieldInfo field = type.GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return field == null ? null : field.GetValue(null) as string;
    }

    private static object ReadField(Type type, object target, string fieldName)
    {
        FieldInfo field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field == null)
        {
            throw new MissingFieldException(type.FullName, fieldName);
        }

        return field.GetValue(target);
    }

    private static string ReadStringField(object target, string fieldName)
    {
        if (target == null)
        {
            return null;
        }

        object value = ReadField(target.GetType(), target, fieldName);
        return value as string;
    }

    private static string ReadProperty(object target, Type type, string propertyName)
    {
        PropertyInfo property = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (property == null)
        {
            return "<missing>";
        }

        return Convert.ToString(property.GetValue(target, null), CultureInfo.InvariantCulture);
    }

    private static int ParseInt(string text)
    {
        int value;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : int.MinValue;
    }

    private static int CountResidue(string assetsFolder, string resourceName)
    {
        if (!Directory.Exists(assetsFolder))
        {
            return 0;
        }

        int total = Directory.GetFiles(assetsFolder, resourceName + ".json", SearchOption.AllDirectories).Length;
        total += Directory.GetFiles(assetsFolder, resourceName + ".json.meta", SearchOption.AllDirectories).Length;
        return total;
    }

    private static string SeedConfigJson(string url)
    {
        return "{\"serverUrl\":\"" + url + "\",\"uploadKey\":\"" + _probeKey + "\"}";
    }

    private static string HostOf(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri parsed) ? parsed.Host : url;
    }

    private static bool Contains(string text, string value)
    {
        return !string.IsNullOrEmpty(value) && text != null && text.IndexOf(value, StringComparison.Ordinal) >= 0;
    }

    private static bool Nearly(double actual, double expected)
    {
        return Math.Abs(actual - expected) <= 1e-9;
    }

    private static bool Nearly(float actual, float expected)
    {
        return Math.Abs(actual - expected) <= 1e-5f;
    }
}
