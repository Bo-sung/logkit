using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// Unity 패키지 쪽 계약(LogKitBuildStep·MapTopViewCapture·GameLogger.Measure)을 확인하는 회귀 테스트.
///
/// ① Unity 없이도 도는 정적 계약 검증과 ② LOGKIT_TEST_UNITY 에 Unity 6000.x 에디터 실행 파일을 지정한 때만
/// 도는 실제 Editor 배치모드 검증을 한 클래스에 둔다. 배치모드 검증은 GUID로 격리한 임시 프로젝트를 만들고
/// tools/tests/unity 의 드라이버 두 파일을 Assets/Editor/ 에 복사해
/// <c>-batchmode -nographics -projectPath &lt;temp&gt; -executeMethod LogKitContractDriver.Run -logFile &lt;log&gt;</c>
/// 를 실행한 뒤 드라이버가 남긴 JSON 리포트와 Unity 로그를 확인한다.
///
/// 환경변수를 주지 않으면 배치모드 항목은 UnityFact 때문에 <b>Skipped</b> 로 남아 미실시가 통과로 보이지 않는다.
/// 테스트용 값은 contract- 접두사와 GUID로 만든 더미만 쓰고, 운영에서 쓰는 키·프로젝트 별명은 넣지 않는다.
/// </summary>
public sealed class UnityContractTests
{
    /// <summary>Unity Editor 실행 파일 경로. 미설정이면 배치모드 항목은 스킵된다.</summary>
    private const string EditorPathVariable = "LOGKIT_TEST_UNITY";

    /// <summary>드라이버에게 넘기는 결과 JSON 경로. 드라이버의 상수와 같아야 한다.</summary>
    private const string ResultPathVariable = "LOGKIT_CONTRACT_RESULT_PATH";

    /// <summary>드라이버가 예외·로그에 흘리지 않는지 확인할 더미 업로드 키. 드라이버의 상수와 같아야 한다.</summary>
    private const string ProbeKeyVariable = "LOGKIT_CONTRACT_PROBE_KEY";

    /// <summary>Unity 1회 실행 대기 상한(초). 미설정 시 1500초.</summary>
    private const string TimeoutVariable = "LOGKIT_UNITY_TIMEOUT_SECONDS";

    private const string ExecuteMethodName = "LogKitContractDriver.Run";
    private const string PackageName = "com.team.logkit";
    private const string DriverFolder = "tools/tests/unity";
    private const string DriverFile = "LogKitContractDriver.cs";
    private const string ProbeFile = "BuildFailureProbe.cs";

    /// <summary>드라이버가 항목을 하나도 실행하지 않고 끝나는 사고를 잡기 위한 최소 검사 수.</summary>
    private const int MinimumDriverChecks = 99;

    private const int DefaultTimeoutSeconds = 1500;

    /// <summary>BOM을 붙이지 않는 UTF-8. Unity가 읽는 파일에 BOM이 있으면 파서가 흔들릴 수 있다.</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // -----------------------------------------------------------------------------------------------
    // ① Unity 없이 도는 정적 계약 검증
    // -----------------------------------------------------------------------------------------------

    /// <summary>package.json 의 이름·Unity 버전·의존성 필드 규약을 확인한다.</summary>
    [Fact]
    public void PackageJson_DeclaresLogKitForUnitySix()
    {
        JsonNode package = JsonNode.Parse(Read("package/package.json"))!;
        Assert.Equal(PackageName, package["name"]!.GetValue<string>());
        Assert.NotNull(package["version"]);
        Assert.NotNull(package["dependencies"]);

        string unity = package["unity"]!.GetValue<string>();
        Assert.True(Version.TryParse(unity, out Version? parsed) && parsed!.Major >= 6000,
            "package.json 의 unity 값이 Unity 6 이 아니다(드라이버가 Unity 6 API 를 쓴다): " + unity);
    }

    /// <summary>asmdef 계약: Editor 어셈블리는 Editor 전용이고 Runtime 을 참조, Runtime 은 자동 참조.</summary>
    [Fact]
    public void PackageAssemblyDefinitions_KeepEditorAndRuntimeContract()
    {
        JsonNode editor = JsonNode.Parse(Read("package/Editor/LogKit.Editor.asmdef"))!;
        Assert.Equal("LogKit.Editor", editor["name"]!.GetValue<string>());
        Assert.False(editor["autoReferenced"]!.GetValue<bool>(),
            "Editor 어셈블리가 자동 참조되면 실행 파일에 Editor 코드가 새어 들어간다");
        Assert.True(editor["includePlatforms"]!.AsArray().Any(node => node!.GetValue<string>() == "Editor"),
            "LogKit.Editor asmdef 에 includePlatforms = Editor 가 없다");
        Assert.True(
            editor["references"]!.AsArray().Any(node => node!.GetValue<string>() == "LogKit.Runtime"),
            "LogKit.Editor 가 LogKit.Runtime 를 참조하지 않으면 LogKitBuildConfig 의 internal 설정에 닿지 못한다");

        JsonNode runtime = JsonNode.Parse(Read("package/Runtime/LogKit.Runtime.asmdef"))!;
        Assert.Equal("LogKit.Runtime", runtime["name"]!.GetValue<string>());
        Assert.True(runtime["autoReferenced"]!.GetValue<bool>(),
            "LogKit.Runtime 가 autoReferenced=false 면 Assets/Editor 의 계약 드라이버가 GameLogger 를 참조하지 못한다");
    }

    /// <summary>package/ 아래의 파일과 폴더에 .meta 가 1:1로 대응하고 guid 가 겹치지 않는지 확인한다.</summary>
    [Fact]
    public void PackageAssets_HaveUnityMetaFilesOneToOne()
    {
        string package = Path.Combine(RepositoryRoot(), "package");
        Assert.True(Directory.Exists(package), "package 폴더가 없다: " + package);

        List<string> missingMeta = new();
        List<string> orphanMeta = new();
        List<string> guids = new();

        IEnumerable<string> entries = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateDirectories(package, "*", SearchOption.AllDirectories));

        foreach (string entry in entries)
        {
            if (entry.EndsWith(".meta", StringComparison.Ordinal))
            {
                string target = entry.Substring(0, entry.Length - 5);
                if (!File.Exists(target) && !Directory.Exists(target))
                {
                    orphanMeta.Add(Path.GetRelativePath(package, entry));
                }

                string guid = MetaGuid(entry);
                Assert.True(guid.Length == 32, "guid 형식이 잘못된 .meta: " + Path.GetRelativePath(package, entry));
                guids.Add(guid);

                if (entry.EndsWith(".cs.meta", StringComparison.Ordinal))
                {
                    // C# 스크립트의 .meta 는 MonoImporter 여야 Unity가 스크립트로 인식한다.
                    Assert.Contains("MonoImporter", File.ReadAllText(entry), StringComparison.Ordinal);
                }

                continue;
            }

            if (!File.Exists(entry + ".meta"))
            {
                missingMeta.Add(Path.GetRelativePath(package, entry));
            }
        }

        Assert.Empty(missingMeta);
        Assert.Empty(orphanMeta);

        List<string> duplicateGuids = guids
            .GroupBy(guid => guid, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        Assert.Empty(duplicateGuids);
    }

    /// <summary>
    /// 드라이버가 -executeMethod 로 실제로 호출되는 형태인지, 리포트의 JSON 필드가 이 테스트의 파서와
    /// 여전히 맞는지 확인한다. 필드 이름이 어긋나면 리포트를 읽고도 아무것도 확인하지 못하게 된다.
    /// </summary>
    [Fact]
    public void ContractDriver_ExposesExecuteMethodEntryPointAndReportShape()
    {
        string driver = Read(DriverFolder + "/" + DriverFile);

        Assert.Contains("public static class LogKitContractDriver", driver, StringComparison.Ordinal);
        Assert.Contains("public static void Run()", driver, StringComparison.Ordinal);
        Assert.Contains("-executeMethod " + ExecuteMethodName, driver, StringComparison.Ordinal);
        Assert.Contains(ResultPathVariable, driver, StringComparison.Ordinal);
        Assert.Contains(ProbeKeyVariable, driver, StringComparison.Ordinal);

        // 이름공간이 없어야 -executeMethod 인자 LogKitContractDriver.Run 과 일치한다.
        Assert.DoesNotContain("namespace ", driver, StringComparison.Ordinal);
        // Editor 배치모드 종료는 EditorApplication.Exit 로 해야 종료 코드가 남는다.
        Assert.DoesNotContain("Application.Quit", driver, StringComparison.Ordinal);

        // 이 테스트가 파싱하는 리포트 규약.
        Assert.Contains("public bool ok;", driver, StringComparison.Ordinal);
        Assert.Contains("public CheckResult[] checks", driver, StringComparison.Ordinal);
        Assert.Contains("public string name", driver, StringComparison.Ordinal);
        Assert.Contains("public bool passed;", driver, StringComparison.Ordinal);
        Assert.Contains("public string detail", driver, StringComparison.Ordinal);
    }

    /// <summary>
    /// 실패 프로브는 LogKitBuildStep(callbackOrder = 0) 뒤에 실행되고, LOGKIT_FAIL_BUILD_PROBE=1 일 때만
    /// BuildFailedException 을 던져 OnPostprocessBuild 를 생략시켜야 한다.
    /// </summary>
    [Fact]
    public void BuildFailureProbeSource_FailsAfterBuildStepOnlyWhenArmed()
    {
        string probe = Read(DriverFolder + "/" + ProbeFile);
        string step = Read("package/Editor/LogKitBuildStep.cs");

        Assert.Contains("IPreprocessBuildWithReport", probe, StringComparison.Ordinal);
        Assert.Contains("LOGKIT_FAIL_BUILD_PROBE", probe, StringComparison.Ordinal);
        Assert.Contains("BuildFailedException", probe, StringComparison.Ordinal);
        Assert.Contains("!= \"1\"", probe, StringComparison.Ordinal);

        Assert.Equal(1000, CallbackOrder(probe));
        Assert.True(CallbackOrder(probe) > CallbackOrder(step),
            "프로브가 LogKitBuildStep 보다 먼저 실행되면 설정 파일이 아직 없는 상태에서 던진다");

        // 평소(환경변수 미설정)에는 완전히 조용해야 한다.
        Assert.True(
            probe.IndexOf("GetEnvironmentVariable(FailVariable)", StringComparison.Ordinal)
                < probe.IndexOf("throw new BuildFailedException", StringComparison.Ordinal),
            "LOGKIT_FAIL_BUILD_PROBE 를 보지 않고 던지도록 적혀 있으면 일반 빌드가 깨진다");
    }

    /// <summary>빌드 단계가 잔류 비밀 파일을 모든 검사보다 먼저 회수하고, 로그에 키 값 대신 길이만 남기는지 본다.</summary>
    [Fact]
    public void BuildStepSource_RetracesResidueFirstAndNeverLogsTheKey()
    {
        string step = Read("package/Editor/LogKitBuildStep.cs");
        foreach (string variable in new[] { "LOGKIT_SERVER_URL", "LOGKIT_UPLOAD_KEY", "LOGKIT_OPTIONAL", "LOGKIT_ALLOW_LOCALHOST" })
        {
            Assert.Contains(variable, step, StringComparison.Ordinal);
        }

        string body = MethodBody(step, "public void OnPreprocessBuild");
        int cleanup = body.IndexOf("CleanupConfigAsset()", StringComparison.Ordinal);
        int firstRead = body.IndexOf("GetEnvironmentVariable(ServerUrlVariable)", StringComparison.Ordinal);
        Assert.True(cleanup >= 0, "OnPreprocessBuild 가 CleanupConfigAsset() 으로 잔류를 먼저 회수하지 않는다");
        Assert.True(firstRead >= 0, "OnPreprocessBuild 가 LOGKIT_SERVER_URL 을 읽지 않는다");
        Assert.True(cleanup < firstRead, "잔류 회수가 환경변수 읽기보다 늦으면 실패한 이전 빌드의 키가 잠시라도 계약 검사에 노출된다");

        Assert.Contains("IsLoopback", body, StringComparison.Ordinal);
        Assert.Contains("AllowLocalhostVariable", body, StringComparison.Ordinal);
        Assert.Contains("SetPendingCleanup(true)", body, StringComparison.Ordinal);

        foreach (string statement in StatementsWith(body, "Debug.Log"))
        {
            // "key.Length" 는 길이만 적는 정상 형태이고, 그 밖의 " + key" 는 키 값을 그대로 뽑아내는 형태다.
            Assert.DoesNotContain(" + key", statement.Replace("key.Length", string.Empty), StringComparison.Ordinal);
        }

        Assert.Contains(StatementsWith(body, "Debug.Log"), statement => statement.Contains("key.Length", StringComparison.Ordinal));

        foreach (string statement in StatementsWith(body, "throw new BuildFailedException"))
        {
            Assert.DoesNotContain(" + key", statement.Replace("key.Length", string.Empty), StringComparison.Ordinal);
        }
    }

    /// <summary>V05 계약: 맵 캡처 창은 API 키 EditorPrefs 에 절대 저장하지 않고 레거시 키를 회수한다.</summary>
    [Fact]
    public void MapTopViewCaptureSource_NeverPersistsTheApiKey()
    {
        string source = Read("package/Editor/MapTopViewCapture.cs");
        string retract = "EditorPrefs.DeleteKey(Prefix + \"apiKey\")";

        Assert.True(CountOf(source, retract) >= 1, "레거시 API 키를 지우는 호출이 더 이상 없다");
        Assert.Contains(retract, MethodBody(source, "private void OnEnable()"), StringComparison.Ordinal);
        Assert.DoesNotContain("EditorPrefs.SetString(Prefix + \"apiKey\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("EditorPrefs.GetString(Prefix + \"apiKey\"", source, StringComparison.Ordinal);

        // 키 입력창은 가려 쓴 입력(PasswordField)이어야 하고, 분석 서버 주소 기본값에 로컬 주소가 박혀 있으면 안 된다.
        Assert.Contains(Lines(source), line => line.Contains("PasswordField", StringComparison.Ordinal)
            && line.Contains("_apiKey", StringComparison.Ordinal));
        Assert.Contains(Lines(source), line => line.Contains("string _serverUrl", StringComparison.Ordinal)
            && line.Contains("string.Empty", StringComparison.Ordinal));
        Assert.DoesNotContain("localhost", source, StringComparison.Ordinal);
    }

    /// <summary>Measure 은 새 키를 만들기 전에 비유한값을 걸러야 한다(합계 오염이 아니라 키·횟수 오염까지 막는다).</summary>
    [Fact]
    public void MeasureSource_RejectsNonFiniteBeforeCreatingKeys()
    {
        string body = MethodBody(Read("package/Runtime/GameLogger.cs"), "public static void Measure(");

        bool rejects = body.Contains("!double.IsFinite(value)", StringComparison.Ordinal)
            || (body.Contains("double.IsNaN(value)", StringComparison.Ordinal)
                && body.Contains("double.IsInfinity(value)", StringComparison.Ordinal));
        Assert.True(rejects, "Measure 가 NaN·Infinity 를 걸러지 않는다: " + body.Trim());

        int guard = body.IndexOf("return;", StringComparison.Ordinal);
        int getOrAdd = body.IndexOf("_metrics.GetOrAdd", StringComparison.Ordinal);
        Assert.True(getOrAdd >= 0, "Measure 가 _metrics 에 누적하지 않는다");
        Assert.True(guard >= 0 && guard < getOrAdd, "비유한값 거부()가 키 생성보다 늦어 빈 지표 키가 남는다");
    }

    [Fact]
    public void UnityDxSources_ExcludeProductionStringsAndMaskTheUploadKey()
    {
        string window = Read("package/Editor/LogKitControlWindow.cs");
        string localConfig = Read("package/Runtime/LogKitLocalConfig.cs");
        string extensions = Read("package/Runtime/GameLoggerExtensions.cs");
        Assert.Contains(Lines(window), line => line.Contains("EditorGUILayout.PasswordField(", StringComparison.Ordinal)
            && line.Contains("_apiKey", StringComparison.Ordinal));

        foreach (string token in ProductionStrings().Concat(new[] { "172." + "21.", "Unity" + "CI", "localhost:" + "5001" }))
        {
            Assert.DoesNotContain(token, window, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, localConfig, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, extensions, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void PostHogReleaseContracts_KeepAnonymousEventsPiiScrubbingAndPublicTokenGuard()
    {
        string posthog = Read("package/Runtime/PostHogClient.cs");
        string step = Read("package/Editor/LogKitBuildStep.cs");
        string logger = Read("package/Runtime/GameLogger.cs");

        Assert.Contains("\\\"$process_person_profile\\\":false", posthog, StringComparison.Ordinal);
        Assert.Contains("\\\"$exception_list\\\"", posthog, StringComparison.Ordinal);
        Assert.Contains("ScrubPiiPaths", posthog, StringComparison.Ordinal);
        Assert.Contains("_seenExceptions.Add(", posthog, StringComparison.Ordinal);

        Assert.Contains("LOGKIT_POSTHOG_API_KEY", step, StringComparison.Ordinal);
        Assert.Contains("LOGKIT_POSTHOG_HOST", step, StringComparison.Ordinal);
        Assert.Contains("LOGKIT_RELEASE_BACKEND", step, StringComparison.Ordinal);
        Assert.Contains("StartsWith(\"phc_\"", step, StringComparison.Ordinal);

        Assert.Contains("public static void Track(", logger, StringComparison.Ordinal);
        Assert.Contains("public static void TrackJson(", logger, StringComparison.Ordinal);
        Assert.Contains("public static void ConfigurePostHog(", logger, StringComparison.Ordinal);
        Assert.Contains("public static void SetTelemetryEnabled(", logger, StringComparison.Ordinal);
        Assert.Contains("public static bool HasConsentDecision", logger, StringComparison.Ordinal);
        Assert.Contains("public static void ResetConsent()", logger, StringComparison.Ordinal);
        Assert.Contains("private bool _requireConsentInRelease = true;", logger, StringComparison.Ordinal);
        Assert.Contains("PlayerPrefs.DeleteKey(ANONYMOUS_ID_PREF_KEY);", logger, StringComparison.Ordinal);
        Assert.Contains("TryActivatePostHogAfterConsent", logger, StringComparison.Ordinal);

        string privacyTemplate = Read("docs/PRIVACY_POLICY_TEMPLATE.md");
        Assert.Contains("PostHog", privacyTemplate, StringComparison.Ordinal);
        Assert.Contains("Discard client IP", privacyTemplate, StringComparison.Ordinal);
        Assert.Contains("SetTelemetryEnabled", privacyTemplate, StringComparison.Ordinal);

        foreach (string token in ProductionStrings())
        {
            Assert.DoesNotContain(token, posthog, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, privacyTemplate, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void LocalOnlyReleaseContracts_KeepNoUploadRetentionDiagnosticsAndSanitizer()
    {
        string logger = Read("package/Runtime/GameLogger.cs");
        string writer = Read("package/Runtime/LogFileWriter.cs");
        string shipper = Read("package/Runtime/LogShipper.cs");
        string step = Read("package/Editor/LogKitBuildStep.cs");
        string sanitizer = Read("package/Runtime/LogSanitizer.cs");
        string diagnostics = Read("package/Runtime/LogKitDiagnostics.cs");
        string extensions = Read("package/Runtime/GameLoggerExtensions.cs");

        Assert.Contains("Local = 3", extensions, StringComparison.Ordinal);
        Assert.Contains("public static void ConfigureLocal(", logger, StringComparison.Ordinal);
        Assert.Contains("public static string ExportLocalLogs(", logger, StringComparison.Ordinal);
        Assert.Contains("public static string GetLocalLogDirectory()", logger, StringComparison.Ordinal);
        Assert.Contains("if (_releaseBackend == TelemetryBackend.Local)", logger, StringComparison.Ordinal);
        Assert.Contains("PruneLocalLogs", writer, StringComparison.Ordinal);
        Assert.Contains("IsLocalOnlySession", writer, StringComparison.Ordinal);
        Assert.Contains("ExportSessionLogsZip", writer, StringComparison.Ordinal);
        Assert.Contains("if (header.localOnly)", shipper, StringComparison.Ordinal);
        Assert.Contains("LOGKIT_LOCAL_RETENTION_DAYS", step, StringComparison.Ordinal);
        Assert.Contains("LOGKIT_LOCAL_MAX_SIZE_MB", step, StringComparison.Ordinal);
        Assert.Contains("releaseBackend == \"local\"", step, StringComparison.Ordinal);
        Assert.Contains("ScrubSensitiveData", sanitizer, StringComparison.Ordinal);
        Assert.Contains("CollectEnvironmentSnapshot", diagnostics, StringComparison.Ordinal);
        Assert.Contains("BuildLocalSummaryReportJson", diagnostics, StringComparison.Ordinal);

        // 개인 식별 기기명/기기 고유 ID는 수집하지 않는다.
        Assert.DoesNotContain("SystemInfo.deviceName", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("SystemInfo.deviceUniqueIdentifier", diagnostics, StringComparison.Ordinal);

        foreach (string token in ProductionStrings())
        {
            Assert.DoesNotContain(token, sanitizer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, diagnostics, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Unity 쪽 소스와 계약 드라이버에 운영 키·프로젝트 별명이 그대로 들어가지 않는지 확인한다.</summary>
    [Fact]
    public void UnitySideSources_DoNotReuseProductionStrings()
    {
        string[] files =
        {
            DriverFolder + "/" + DriverFile,
            DriverFolder + "/" + ProbeFile,
            "package/Editor/LogKitBuildStep.cs",
            "package/Editor/MapTopViewCapture.cs",
            "package/Runtime/GameLogger.cs",
            "package/Runtime/LogSanitizer.cs",
            "package/Runtime/LogKitDiagnostics.cs",
            "package/package.json",
        };

        foreach (string file in files)
        {
            string text = Read(file);
            foreach (string token in ProductionStrings())
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal),
                    file + " 에 운영 문자열이 그대로 들어가 있다: " + Mask(token));
            }
        }
    }

    /// <summary>
    /// LOGKIT_TEST_UNITY 가 비어 있거나 실행 파일이 없으면 UnityFact 는 Skip 이유를 적는다.
    /// 배치모드 검사를 실행할 수 있는 환경에서는 스킵하면 안 된다.
    /// </summary>
    [Fact]
    public void UnityFactAttribute_RecordsSkipReasonWhenEditorIsUnavailable()
    {
        UnityFactAttribute attribute = new();
        string editor = Environment.GetEnvironmentVariable(EditorPathVariable) ?? string.Empty;

        if (editor.Length == 0 || !File.Exists(editor))
        {
            Assert.False(string.IsNullOrEmpty(attribute.Skip),
                EditorPathVariable + " 없이 Unity 항목이 실행되도록 놓치면 배치모드 미실시가 통과로 보인다");
            Assert.Contains(EditorPathVariable, attribute.Skip!, StringComparison.Ordinal);
            return;
        }

        Assert.True(string.IsNullOrEmpty(attribute.Skip), "실행할 Unity 에디터가 지정됐으면 스킵하면 안 된다");
    }

    // -----------------------------------------------------------------------------------------------
    // ② LOGKIT_TEST_UNITY 를 지정한 때만 도는 실제 Unity Editor 배치모드 검증
    // -----------------------------------------------------------------------------------------------

    /// <summary>
    /// 임시 Unity 프로젝트에서 LogKitContractDriver.Run 을 배치모드로 실행해 Measure·맵 캡처·빌드 단계 계약을
    /// 실제로 검증한다. 실패 항목은 리포트에서 이름과 설명 그대로 끌어오고, Unity 로그와 리포트 어디에도
    /// 테스트용 더미 키가 나오지 않는지 확인한다.
    /// </summary>
    [UnityFact]
    [Trait("Category", "Unity")]
    public void UnityContractDriver_PassesEveryCheckInEditorBatchmode()
    {
        string editor = Environment.GetEnvironmentVariable(EditorPathVariable) ?? string.Empty;
        Assert.True(File.Exists(editor), EditorPathVariable + " 값이 실행 파일로 보이지 않는다: " + editor);
        int timeoutSeconds = TimeoutSeconds();

        string root = Path.Combine(Path.GetTempPath(),
            "logkit-unity-contract-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        string probeKey = "contract-probe-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        string reportPath = Path.Combine(root, "contract-result.json");
        string runLog = Path.Combine(root, "unity-run.log");

        try
        {
            PrepareUnityProject(root);
            Dictionary<string, string> childEnvironment = ChildEnvironment(reportPath, probeKey);
            EnsureProjectCreated(editor, root, childEnvironment, timeoutSeconds);

            int exitCode = RunUnity(
                editor,
                root,
                runLog,
                childEnvironment,
                timeoutSeconds,
                new[] { "-batchmode", "-nographics", "-projectPath", root, "-executeMethod", ExecuteMethodName, "-logFile", runLog, "-quit" });

            string failureContext = (File.Exists(reportPath) ? "REPORT: " + File.ReadAllText(reportPath) + Environment.NewLine : string.Empty)
                + "LOG TAIL:" + Environment.NewLine + Tail(runLog);
            Assert.True(exitCode == 0, "Unity exit code " + exitCode + Environment.NewLine + failureContext);
            Assert.True(File.Exists(reportPath),
                "드라이버 결과 리포트가 없다. 리포트 경로: " + reportPath + Environment.NewLine + Tail(runLog));

            string reportText = File.ReadAllText(reportPath);
            string logText = Tail(runLog, characters: 400000);

            Assert.Contains("[LogKitContract]", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("error CS", logText, StringComparison.Ordinal);

            DriverReport report = ParseDriverReport(reportText);
            Assert.True(report.Total >= MinimumDriverChecks,
                "드라이버가 검사 항목을 " + report.Total + "개만 남겼다(기대 " + MinimumDriverChecks + "개 이상)");
            Assert.True(report.Ok, "Unity 계약 검사 실패:" + Environment.NewLine + string.Join(Environment.NewLine, report.Failures));

            Assert.DoesNotContain(probeKey, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(probeKey, reportText, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTree(root);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 임시 Unity 프로젝트 실행 지원
    // -----------------------------------------------------------------------------------------------

    /// <summary>Packages/manifest.json 에 패키지를 file: 참조로 걸고 Assets/Editor 에 드라이버 두 개를 복사한다.</summary>
    private static void PrepareUnityProject(string root)
    {
        string editorFolder = Path.Combine(root, "Assets", "Editor");
        Directory.CreateDirectory(editorFolder);
        Directory.CreateDirectory(Path.Combine(root, "Packages"));

        foreach (string fileName in new[] { DriverFile, ProbeFile })
        {
            string source = Path.Combine(RepositoryRoot(), DriverFolder, fileName);
            Assert.True(File.Exists(source), "계약 드라이버 소스가 없다: " + source);
            File.Copy(source, Path.Combine(editorFolder, fileName), overwrite: true);
        }

        File.WriteAllText(Path.Combine(root, "Packages", "manifest.json"), ManifestJson(), Utf8NoBom);
    }

    /// <summary>com.team.logkit 를 file: 참조로 걸은 Packages/manifest.json 본문. 경로는 슬래시로 표기한다.</summary>
    private static string ManifestJson()
    {
        string packagePath = Path.Combine(RepositoryRoot(), "package")
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

        JsonObject manifest = new()
        {
            ["dependencies"] = new JsonObject
            {
                [PackageName] = "file:" + packagePath,
            },
        };

        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 자식 Unity 에 걸 환경변수. 결과 경로와 더미 키를 주고, 부모 환경(CI 빌드 변수)에서
    /// 빌드 계약 변수가 물려들면 드라이버의 검사 순서가 흐트러지므로 전부 빈 값으로 지운다.
    /// </summary>
    private static Dictionary<string, string> ChildEnvironment(string reportPath, string probeKey)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ResultPathVariable] = reportPath,
            [ProbeKeyVariable] = probeKey,
            ["LOGKIT_SERVER_URL"] = string.Empty,
            ["LOGKIT_UPLOAD_KEY"] = string.Empty,
            ["LOGKIT_OPTIONAL"] = string.Empty,
            ["LOGKIT_ALLOW_LOCALHOST"] = string.Empty,
            ["LOGKIT_FAIL_BUILD_PROBE"] = string.Empty,
            ["LOGKIT_GCP_INGEST_URL"] = string.Empty,
            ["LOGKIT_GCP_BUILD_NO"] = string.Empty,
            ["LOGKIT_GCP_SAMPLE_BPS"] = string.Empty,
            ["LOGKIT_RELEASE_BACKEND"] = string.Empty,
            ["LOGKIT_DEVELOPMENT_UPLOAD"] = string.Empty,
            ["LOGKIT_POSTHOG_API_KEY"] = string.Empty,
            ["LOGKIT_POSTHOG_HOST"] = string.Empty,
        };
    }

    /// <summary>빈 폴더에 임시 Unity 프로젝트를 만든다. -createProject 를 인지하지 못하는 에디터는 -projectPath 열기로 대체한다.</summary>
    private static void EnsureProjectCreated(string editor, string root, Dictionary<string, string> childEnvironment, int timeoutSeconds)
    {
        string versionFile = Path.Combine(root, "ProjectSettings", "ProjectVersion.txt");
        if (File.Exists(versionFile))
        {
            return;
        }

        string createLog = Path.Combine(root, "unity-create.log");
        RunUnity(editor, root, createLog, childEnvironment, timeoutSeconds,
            new[] { "-batchmode", "-nographics", "-createProject", root, "-logFile", createLog, "-quit" });

        if (!File.Exists(versionFile))
        {
            RunUnity(editor, root, createLog, childEnvironment, timeoutSeconds,
                new[] { "-batchmode", "-nographics", "-projectPath", root, "-logFile", createLog, "-quit" });
        }

        Assert.True(File.Exists(versionFile),
            "임시 Unity 프로젝트를 만들지 못했다. 로그 끝부분:" + Environment.NewLine + Tail(createLog));
    }

    /// <summary>Unity 에디터를 한 번 실행해 종료 코드를 돌려준다. stdout 은 받지 않고 -logFile 로만 남긴다.</summary>
    private static int RunUnity(
        string editor,
        string workingDirectory,
        string logPath,
        Dictionary<string, string> childEnvironment,
        int timeoutSeconds,
        IReadOnlyList<string> arguments)
    {
        ProcessStartInfo startInfo = new(editor)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (KeyValuePair<string, string> pair in childEnvironment)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        using Process process = new() { StartInfo = startInfo };
        process.Start();

        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 이미 끝난 프로세스면 대기만 실패한 것으로 다룬다.
            }

            throw new TimeoutException(
                Path.GetFileName(editor) + " 실행이 " + timeoutSeconds.ToString(CultureInfo.InvariantCulture)
                + "초를 넘어 끝나지 않았다. 로그 끝부분:" + Environment.NewLine + Tail(logPath));
        }

        return process.ExitCode;
    }

    /// <summary>드라이버 리포트 JSON에서 실패 항목 이름·설명과 전체 항목 수를 뽑는다.</summary>
    private static DriverReport ParseDriverReport(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        bool ok = root.TryGetProperty("ok", out JsonElement okElement) && okElement.ValueKind == JsonValueKind.True;
        List<string> failures = new();
        int total = 0;

        if (root.TryGetProperty("checks", out JsonElement checks) && checks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement check in checks.EnumerateArray())
            {
                total++;
                bool passed = check.TryGetProperty("passed", out JsonElement passedElement)
                    && passedElement.ValueKind == JsonValueKind.True;
                if (passed)
                {
                    continue;
                }

                string name = Text(check, "name");
                string detail = Text(check, "detail");
                failures.Add(name + " :: " + detail);
            }
        }

        return new DriverReport(ok, total, failures);
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>프로세스 최종화 대기 등으로 임시 폴더 삭제가 한두 번 실패해도 견디도록 재시도한다.</summary>
    private static void DeleteTree(string root)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < 5)
            {
                Thread.Sleep(200 * attempt);
            }
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 소스·환경 읽기 보조
    // -----------------------------------------------------------------------------------------------

    /// <summary>저장소 루트(LogKit.sln 과 package/package.json 를 함께 가진 폴더). bin 경로에서 거슬러 올라간다.</summary>
    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LogKit.sln"))
                && File.Exists(Path.Combine(directory.FullName, "package", "package.json")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "LogKit 저장소 루트를 찾지 못했다(package/package.json 와 LogKit.sln 을 가진 폴더): " + AppContext.BaseDirectory);
    }

    private static string Read(string relativePath)
    {
        string path = Path.Combine(RepositoryRoot(), relativePath);
        Assert.True(File.Exists(path), "읽을 파일이 없다: " + path);
        return File.ReadAllText(path);
    }

    private static int TimeoutSeconds()
    {
        string raw = (Environment.GetEnvironmentVariable(TimeoutVariable) ?? string.Empty).Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) && seconds > 0
            ? seconds
            : DefaultTimeoutSeconds;
    }

    /// <summary>로그 파일의 끝부분 characters 글자. 파일이 없거나 잠기면 그 사실만 문구에 남긴다.</summary>
    private static string Tail(string path, int characters = 3000)
    {
        if (!File.Exists(path))
        {
            return "<로그 파일 없음: " + path + ">";
        }

        try
        {
            string text = File.ReadAllText(path);
            return text.Length <= characters ? text : text.Substring(text.Length - characters);
        }
        catch (IOException)
        {
            return "<로그를 읽지 못함: " + path + ">";
        }
        catch (UnauthorizedAccessException)
        {
            return "<로그에 접근할 수 없음: " + path + ">";
        }
    }

    /// <summary>.meta 의 guid 값(32자리 16진수). 없으면 빈 문자열.</summary>
    private static string MetaGuid(string metaPath)
    {
        foreach (string line in File.ReadLines(metaPath))
        {
            if (!line.StartsWith("guid:", StringComparison.Ordinal))
            {
                continue;
            }

            string value = line.Substring("guid:".Length).Trim();
            return value;
        }

        return string.Empty;
    }

    /// <summary>text 안에 value 가 몇 번 나오는 센다.</summary>
    private static int CountOf(string text, string value)
    {
        Assert.True(value.Length > 0);
        int count = 0;
        int index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    /// <summary>anchor 뒤에서 만나는 첫 메서드의 중괄호 안 본문 문자열.</summary>
    private static string MethodBody(string source, string anchor)
    {
        int start = source.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0, "소스에서 선언을 찾지 못했다: " + anchor);

        int open = source.IndexOf('{', start);
        Assert.True(open >= 0, anchor + " 이후에 메서드 본문이 없다");

        int depth = 0;
        for (int index = open; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source.Substring(open + 1, index - open - 1);
                }
            }
        }

        throw new InvalidOperationException("메서드 본문의 중괄호를 닫지 못했다: " + anchor);
    }

    /// <summary>줄 단위로 쪼갠 소스. CRLF 포함 여부와 상관없이 포함 검사에 쓴다.</summary>
    private static IEnumerable<string> Lines(string source) => source.Split('\n');

    /// <summary>token 을 포함한 문장(token 부터 다음 세미콜론까지)을 모두 모아준다.</summary>
    private static IEnumerable<string> StatementsWith(string source, string token)
    {
        int index = source.IndexOf(token, StringComparison.Ordinal);
        while (index >= 0)
        {
            int end = source.IndexOf(';', index);
            yield return end < 0 ? source.Substring(index) : source.Substring(index, end - index + 1);
            index = source.IndexOf(token, index + token.Length, StringComparison.Ordinal);
        }
    }

    /// <summary>IPreprocessBuildWithReport.callbackOrder 선언의 정수 값(설명문의 callbackOrder 언급을 피한다).</summary>
    private static int CallbackOrder(string source)
    {
        const string anchor = "int callbackOrder";
        int index = source.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, "callbackOrder 를 찾지 못했다");

        int digit = source.IndexOfAny("0123456789".ToCharArray(), index);
        Assert.True(digit >= 0, "callbackOrder 에 숫자가 없다: " + source.Substring(index, Math.Min(60, source.Length - index)));

        int end = digit;
        while (end < source.Length && char.IsAsciiDigit(source[end]))
        {
            end++;
        }

        return int.Parse(source.AsSpan(digit, end - digit), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    /// <summary>운영에서 쓰는 키·프로젝트 별명. 검사 목록에만 쓰고 소스에 그대로 남지 않게 조각으로 붙인다.</summary>
    private static IEnumerable<string> ProductionStrings()
    {
        yield return string.Concat("dev", "-log-", "key");
        yield return string.Concat("gg", "gg");
        yield return string.Concat("poc", "_ts");
    }

    /// <summary>실패 문구에 운영 문자열을 그대로 옮기지 않고 처음과 끝만 남긴다.</summary>
    private static string Mask(string token) =>
        token[0].ToString(CultureInfo.InvariantCulture) + "***(" + token.Length.ToString(CultureInfo.InvariantCulture) + "자)";

    /// <summary>드라이버 리포트에서 뽑은 요약: 전체 통과 여부, 항목 수, 실패 항목의 이름과 설명.</summary>
    private readonly record struct DriverReport(bool Ok, int Total, IReadOnlyList<string> Failures);
}

/// <summary>
/// Unity Editor 배치모드에 필요한 Fact. LOGKIT_TEST_UNITY 에 실행 가능한 Unity 6000.x 에디터 경로가 없으면
/// Skip 이유를 채워 <b>Skipped</b> 로 남긴다. 미실시를 통과로 위장하지 않기 위한 장치로,
/// Assert.Skip(xUnit 2.9.2 에 없음) 대신 쓴다.
/// </summary>
internal sealed class UnityFactAttribute : FactAttribute
{
    public UnityFactAttribute()
    {
        string editor = Environment.GetEnvironmentVariable("LOGKIT_TEST_UNITY") ?? string.Empty;
        if (editor.Length == 0)
        {
            Skip = "Set LOGKIT_TEST_UNITY to a Unity 6000.x Editor executable to run Unity batchmode contract tests.";
            return;
        }

        if (!File.Exists(editor))
        {
            Skip = "LOGKIT_TEST_UNITY does not point at an existing Unity Editor executable: " + editor;
        }
    }
}
