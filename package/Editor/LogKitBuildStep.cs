using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace LogKit.EditorTools
{
    /// <summary>
    /// 빌드 계약: 빌드 환경변수 LOGKIT_SERVER_URL(로그 서버 주소)과 LOGKIT_UPLOAD_KEY(프로젝트 업로드 키)를 읽어
    /// Assets/Resources/LogKitBuildConfig.json을 만들고, 빌드가 끝나거나 실패·취소·종료될 때 반드시 지운다.
    /// 프로젝트마다 빌드 단계를 만들 필요가 없다.
    /// 값이 없으면 빌드를 실패시킨다. 로컬에서 빌드할 때만 LOGKIT_OPTIONAL=1로 건너뛸 수 있다.
    /// 로컬 주소(localhost/loopback/0.0.0.0)는 LOGKIT_ALLOW_LOCALHOST=1일 때만 허용한다.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class LogKitBuildStep : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public const string ServerUrlVariable = "LOGKIT_SERVER_URL";
        public const string UploadKeyVariable = "LOGKIT_UPLOAD_KEY";
        public const string OptionalVariable = "LOGKIT_OPTIONAL";
        public const string AllowLocalhostVariable = "LOGKIT_ALLOW_LOCALHOST";
        public const string PostHogApiKeyVariable = "LOGKIT_POSTHOG_API_KEY";
        public const string PostHogHostVariable = "LOGKIT_POSTHOG_HOST";
        public const string DevelopmentUploadVariable = "LOGKIT_DEVELOPMENT_UPLOAD";
        public const string DevelopmentGcpMode = "gcp";
        public const string ReleaseBackendVariable = "LOGKIT_RELEASE_BACKEND";
        public const string GcpIngestUrlVariable = "LOGKIT_GCP_INGEST_URL";
        public const string GcpBuildNoVariable = "LOGKIT_GCP_BUILD_NO";
        public const string GcpSampleBpsVariable = "LOGKIT_GCP_SAMPLE_BPS";

        // Keep the field order stable. Unity CI verifies this complete TextAsset in the Player.
        [Serializable]
        private sealed class GcpAsset
        {
            public string releaseBackend = "gcp";
            public string gcpIngestUrl;
            public int gcpBuildNo;
            public int gcpSampleBps;
        }

        [Serializable]
        private sealed class DevelopmentGcpAsset
        {
            public string developmentBackend = DevelopmentGcpMode;
            public string gcpIngestUrl;
            public int gcpBuildNo;
            public int gcpSampleBps;
        }

        public const string LocalRetentionDaysVariable = "LOGKIT_LOCAL_RETENTION_DAYS";
        public const string LocalMaxSizeMbVariable = "LOGKIT_LOCAL_MAX_SIZE_MB";

        private const string ResourcesFolderName = "Resources";
        private const string FileName = LogKit.LogKitBuildConfig.RESOURCE_NAME + ".json";
        private const string AssetPath = "Assets/" + ResourcesFolderName + "/" + FileName;
        private const string PendingCleanupSessionKey = "LogKit.BuildStep.PendingCleanup";

        private static bool _pendingCleanup;

        static LogKitBuildStep()
        {
            // Import workers share Assets/ with the build owner. They must not delete its config.
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            _pendingCleanup = ReadPendingCleanupState();

            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
            EditorApplication.quitting -= OnEditorQuitting;
            EditorApplication.quitting += OnEditorQuitting;

            if (!BuildPipeline.isBuildingPlayer)
            {
                CleanupConfigAsset();
            }
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            // 이전 빌드의 실패·중단으로 남았을 수 있는 잔류 비밀 파일을 모든 검사보다 먼저 회수한다.
            CleanupConfigAsset();

            bool isDevelopment = IsDevelopmentBuild(report);
            string devUpload = (Environment.GetEnvironmentVariable(DevelopmentUploadVariable) ?? "").Trim();
            string releaseBackend = (Environment.GetEnvironmentVariable(ReleaseBackendVariable) ?? string.Empty).Trim().ToLowerInvariant();
            if (isDevelopment ? string.Equals(devUpload, DevelopmentGcpMode, StringComparison.OrdinalIgnoreCase) : releaseBackend == "gcp")
            {
                WriteGcpConfig(isDevelopment);
                return;
            }
            if (isDevelopment && string.Equals(devUpload, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                // Before local credential fallback: a developer machine must not re-enable CI uploads.
                SetPendingCleanup(true);
                WriteBuildConfigAsset(new LogKit.LogKitBuildConfig { disableDevelopmentUpload = true });
                Debug.Log("[LogKit] Development build: local logging only; external upload disabled.");
                return;
            }
            bool allowLocalhost = Environment.GetEnvironmentVariable(AllowLocalhostVariable) == "1";
            string posthogKey = (Environment.GetEnvironmentVariable(PostHogApiKeyVariable) ?? string.Empty).Trim();
            string posthogHost = (Environment.GetEnvironmentVariable(PostHogHostVariable) ?? string.Empty).Trim();
            string url = (Environment.GetEnvironmentVariable(ServerUrlVariable) ?? string.Empty).Trim();
            string key = (Environment.GetEnvironmentVariable(UploadKeyVariable) ?? string.Empty).Trim();
            int localRetentionDays = TryParsePositiveInt(Environment.GetEnvironmentVariable(LocalRetentionDaysVariable));
            int localMaxSizeMb = TryParsePositiveInt(Environment.GetEnvironmentVariable(LocalMaxSizeMbVariable));

            LogKit.LogKitLocalConfig localConfig = LogKit.LogKitLocalConfig.Load();
            if (!isDevelopment && releaseBackend.Length == 0 && posthogKey.Length == 0 && url.Length == 0 && key.Length == 0
                && localConfig != null)
            {
                if (!string.IsNullOrWhiteSpace(localConfig.releaseBackend))
                    releaseBackend = localConfig.releaseBackend.Trim().ToLowerInvariant();

                if (releaseBackend == "local")
                {
                    if (localRetentionDays <= 0 && localConfig.localRetentionDays > 0)
                        localRetentionDays = localConfig.localRetentionDays;
                    if (localMaxSizeMb <= 0 && localConfig.localMaxSizeMegabytes > 0)
                        localMaxSizeMb = localConfig.localMaxSizeMegabytes;
                }
                else if ((releaseBackend.Length == 0 || releaseBackend == "posthog") && !string.IsNullOrWhiteSpace(localConfig.posthogApiKey))
                {
                    posthogKey = localConfig.posthogApiKey.Trim();
                    if (posthogHost.Length == 0 && !string.IsNullOrWhiteSpace(localConfig.posthogHost))
                        posthogHost = localConfig.posthogHost.Trim();
                }
            }

            if (isDevelopment && localConfig != null)
            {
                if (url.Length == 0 && !string.IsNullOrWhiteSpace(localConfig.serverUrl))
                    url = localConfig.serverUrl.Trim();
                if (key.Length == 0 && !string.IsNullOrWhiteSpace(localConfig.apiKey))
                    key = localConfig.apiKey.Trim();
            }

            if (!isDevelopment && releaseBackend.Length > 0
                && releaseBackend != "disabled" && releaseBackend != "none"
                && releaseBackend != "local" && releaseBackend != "posthog" && releaseBackend != "logkit")
            {
                throw new BuildFailedException(
                    "[LogKit] " + ReleaseBackendVariable + " 값이 올바르지 않습니다('" + releaseBackend
                    + "'). local, disabled, posthog, logkit 또는 CI 전용 gcp를 사용하세요.");
            }

            if (!isDevelopment && (releaseBackend == "disabled" || releaseBackend == "none"))
            {
                SetPendingCleanup(true);
                WriteBuildConfigAsset(new LogKit.LogKitBuildConfig
                {
                    serverUrl = string.Empty,
                    uploadKey = string.Empty,
                    releaseBackend = "disabled",
                    posthogHost = string.Empty,
                    posthogApiKey = string.Empty
                });
                Debug.Log("[LogKit] 릴리즈 빌드 텔레메트리를 비활성화했습니다(" + ReleaseBackendVariable + "=" + releaseBackend + ").");
                return;
            }

            if (!isDevelopment && releaseBackend == "local")
            {
                SetPendingCleanup(true);
                WriteBuildConfigAsset(new LogKit.LogKitBuildConfig
                {
                    serverUrl = string.Empty,
                    uploadKey = string.Empty,
                    releaseBackend = "local",
                    posthogHost = string.Empty,
                    posthogApiKey = string.Empty,
                    localRetentionDays = localRetentionDays,
                    localMaxSizeMegabytes = localMaxSizeMb
                });
                string retentionNote = (localRetentionDays > 0 ? ", 보관 " + localRetentionDays + "일" : string.Empty)
                    + (localMaxSizeMb > 0 ? ", 최대 " + localMaxSizeMb + "MB" : string.Empty);
                Debug.Log("[LogKit] 릴리즈 빌드 설정(Local 전용)을 넣었습니다: 외부 전송 비활성화, 서버 주소·인증 키 제외됨" + retentionNote);
                return;
            }

            if (!isDevelopment && (posthogKey.Length > 0 || releaseBackend == "posthog"))
            {
                if (posthogKey.Length == 0)
                {
                    if (Environment.GetEnvironmentVariable(OptionalVariable) == "1")
                    {
                        Debug.LogWarning("[LogKit] " + PostHogApiKeyVariable + "가 없어 릴리즈 PostHog 설정을 건너뜁니다(" + OptionalVariable + "=1).");
                        return;
                    }

                    throw new BuildFailedException(
                        "[LogKit] 릴리즈 빌드 PostHog 환경변수가 없습니다: " + PostHogApiKeyVariable
                        + ". CI 빌드 변수에 넣거나, Tools > LogKit > 설정 및 상태에 저장하거나, 로컬 빌드라면 " + OptionalVariable + "=1을 설정하세요.");
                }

                if (!posthogKey.StartsWith("phc_", StringComparison.Ordinal))
                {
                    throw new BuildFailedException(
                        "[LogKit] " + PostHogApiKeyVariable + " 형식이 잘못되었습니다. PostHog Project API Key는 'phc_'로 시작해야 합니다(Personal API Key phx_ 사용 금지).");
                }

                string effectiveHost = posthogHost.Length == 0 ? LogKit.PostHogClient.DefaultHost : posthogHost;
                if (!Uri.TryCreate(effectiveHost, UriKind.Absolute, out Uri phUri)
                    || (phUri.Scheme != Uri.UriSchemeHttps && !(phUri.Scheme == Uri.UriSchemeHttp && allowLocalhost))
                    || string.IsNullOrEmpty(phUri.Host))
                {
                    throw new BuildFailedException(
                        "[LogKit] " + PostHogHostVariable + " 형식이 잘못되었습니다. https:// 절대 URL을 설정하세요(예: https://us.i.posthog.com).");
                }

                bool phLocal = phUri.IsLoopback || phUri.Host == "0.0.0.0" || phUri.Host == "[::]";
                if (phLocal && !allowLocalhost)
                {
                    throw new BuildFailedException(
                        "[LogKit] " + PostHogHostVariable + "가 로컬 주소입니다. 로컬 테스트라면 " + AllowLocalhostVariable + "=1을 설정하세요.");
                }

                SetPendingCleanup(true);
                WriteBuildConfigAsset(new LogKit.LogKitBuildConfig
                {
                    serverUrl = string.Empty,
                    uploadKey = string.Empty,
                    releaseBackend = "posthog",
                    posthogHost = LogKit.PostHogClient.NormalizeHost(effectiveHost),
                    posthogApiKey = posthogKey
                });
                Debug.Log("[LogKit] 릴리즈 빌드 설정(PostHog)을 넣었습니다: 호스트 " + phUri.Host + ", 프로젝트 토큰 " + posthogKey.Length + "자 (LogKit 내부 서버 주소·키는 제외됨)");
                return;
            }

            if (url.Length == 0 || key.Length == 0)
            {
                if (Environment.GetEnvironmentVariable(OptionalVariable) == "1")
                {
                    Debug.LogWarning("[LogKit] " + ServerUrlVariable + " 또는 " + UploadKeyVariable + "이 없어 빌드 설정을 넣지 않습니다(" + OptionalVariable + "=1).");
                    return;
                }

                string missing = url.Length == 0 && key.Length == 0
                    ? ServerUrlVariable + ", " + UploadKeyVariable
                    : (url.Length == 0 ? ServerUrlVariable : UploadKeyVariable);

                throw new BuildFailedException(
                    "[LogKit] 빌드 환경변수가 없습니다: " + missing
                    + ". CI 빌드 변수에 넣거나, 로컬 빌드라면 " + OptionalVariable + "=1을 설정하세요.");
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(uri.Host))
            {
                throw new BuildFailedException(
                    "[LogKit] " + ServerUrlVariable + " 형식이 잘못되었습니다. http:// 또는 https:// 절대 URL을 설정하세요.");
            }

            bool local = uri.IsLoopback || uri.Host == "0.0.0.0" || uri.Host == "[::]";
            if (local && !allowLocalhost)
            {
                throw new BuildFailedException(
                    "[LogKit] " + ServerUrlVariable + "이 로컬 주소입니다. 다른 PC에서 실행될 빌드에 로컬 주소가 들어갑니다. 로컬 테스트라면 " + AllowLocalhostVariable + "=1을 설정하세요.");
            }

            SetPendingCleanup(true);
            WriteBuildConfigAsset(new LogKit.LogKitBuildConfig
            {
                serverUrl = url,
                uploadKey = key,
                releaseBackend = isDevelopment ? string.Empty : "logkit",
                posthogHost = string.Empty,
                posthogApiKey = string.Empty
            });
            Debug.Log("[LogKit] 빌드 설정을 넣었습니다: 서버 " + uri.Host + ":" + uri.Port + ", 업로드 키 " + key.Length + "자");
        }

        private static void WriteGcpConfig(bool isDevelopment)
        {
            // Never read developer settings or optional-build switches for this backend.
            string url = (Environment.GetEnvironmentVariable(GcpIngestUrlVariable) ?? "").Trim();
            string number = (Environment.GetEnvironmentVariable(GcpBuildNoVariable) ?? "").Trim();
            string rate = (Environment.GetEnvironmentVariable(GcpSampleBpsVariable) ?? "").Trim();
            if (!GcpSummaryClient.IsValidEndpoint(url))
                throw new BuildFailedException("[LogKit] LOGKIT_GCP_INGEST_URL requires https://<service>.run.app/v1/session-summary");
            if (!GcpSummaryClient.TryParseBuildNumber(number, out int build))
                throw new BuildFailedException("[LogKit] LOGKIT_GCP_BUILD_NO must be an integer in 1..999999999.");
            if (!GcpSummaryClient.TryParseSampleRate(rate, out int bps))
                throw new BuildFailedException("[LogKit] LOGKIT_GCP_SAMPLE_BPS must be an integer in 0..10000.");
            SetPendingCleanup(true);
            if (isDevelopment)
                WriteBuildConfigAsset(new DevelopmentGcpAsset { gcpIngestUrl = url, gcpBuildNo = build, gcpSampleBps = bps });
            else
                WriteBuildConfigAsset(new GcpAsset { gcpIngestUrl = url, gcpBuildNo = build, gcpSampleBps = bps });
            Debug.Log("[LogKit] GCP summary only, build=" + build + ", sample_bps=" + bps + ". No player credentials.");
        }

        private static void WriteBuildConfigAsset(object buildConfig)
        {
            string directory = Path.Combine(Application.dataPath, ResourcesFolderName);
            string filePath = Path.Combine(directory, FileName);
            string json = JsonUtility.ToJson(buildConfig);

            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(filePath, json, new UTF8Encoding(false));
                AssetDatabase.Refresh();
            }
            catch
            {
                CleanupConfigAsset();
                throw;
            }
        }

        private static int TryParsePositiveInt(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return 0;
            return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value) && value > 0
                ? value
                : 0;
        }

        private static bool IsDevelopmentBuild(BuildReport report)
        {
            try
            {
                if (report != null)
                    return (report.summary.options & BuildOptions.Development) != 0;
            }
            catch (Exception)
            {
                // 계약 테스트 드라이버처럼 생성자를 거치지 않은 BuildReport는 EditorUserBuildSettings로 대체한다.
            }

            return EditorUserBuildSettings.development;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            CleanupConfigAsset();
        }

        /// <summary>
        /// Assets/Resources/LogKitBuildConfig.json과 그 .meta 파일을 멱등하게 삭제한다.
        /// Resources 폴더나 파일 중 하나만 존재하거나 모두 없어도 예외 없이 동작한다.
        /// </summary>
        internal static void CleanupConfigAsset()
        {
            CleanupConfigAsset(refreshAssetDatabase: true);
        }

        private static void CleanupConfigAsset(bool refreshAssetDatabase)
        {
            SetPendingCleanup(false);

            string filePath = GetConfigFilePath();
            string metaPath = filePath + ".meta";
            bool fileExists = File.Exists(filePath);
            bool metaExists = File.Exists(metaPath);

            if (!fileExists && !metaExists)
                return;

            if (fileExists && refreshAssetDatabase)
            {
                try
                {
                    AssetDatabase.DeleteAsset(AssetPath);
                }
                catch (Exception)
                {
                    // 도메인 리로드·종료 시점 등 AssetDatabase 호출이 실패하면 직접 파일 삭제로 이어간다.
                }
            }

            bool deletedViaFileIo = false;
            deletedViaFileIo |= TryDeleteFile(filePath);
            deletedViaFileIo |= TryDeleteFile(metaPath);

            if (deletedViaFileIo && refreshAssetDatabase)
            {
                try
                {
                    AssetDatabase.Refresh();
                }
                catch (Exception)
                {
                    // 파일은 이미 디스크에서 제거되었으므로 리프레시 불가 시점은 무시한다.
                }
            }
        }

        private static void OnEditorUpdate()
        {
            if (_pendingCleanup && !BuildPipeline.isBuildingPlayer)
            {
                CleanupConfigAsset();
            }
        }

        private static void OnEditorQuitting()
        {
            CleanupConfigAsset(refreshAssetDatabase: false);
        }

        private static string GetConfigFilePath()
        {
            return Path.Combine(Application.dataPath, ResourcesFolderName, FileName);
        }

        private static bool TryDeleteFile(string path)
        {
            if (!File.Exists(path))
                return false;

            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[LogKit] 빌드 설정 파일 정리에 실패했습니다: " + ex.GetType().Name);
                return false;
            }
        }

        private static bool ReadPendingCleanupState()
        {
            try
            {
                return SessionState.GetBool(PendingCleanupSessionKey, false);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SetPendingCleanup(bool pending)
        {
            _pendingCleanup = pending;
            try
            {
                SessionState.SetBool(PendingCleanupSessionKey, pending);
            }
            catch (Exception)
            {
                // SessionState 접근 불가 시점에는 메모리 플래그만 유지한다.
            }
        }
    }
}
