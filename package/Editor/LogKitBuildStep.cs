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

        private const string ResourcesFolderName = "Resources";
        private const string FileName = LogKit.LogKitBuildConfig.RESOURCE_NAME + ".json";
        private const string AssetPath = "Assets/" + ResourcesFolderName + "/" + FileName;
        private const string PendingCleanupSessionKey = "LogKit.BuildStep.PendingCleanup";

        private static bool _pendingCleanup;

        static LogKitBuildStep()
        {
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

            string url = (Environment.GetEnvironmentVariable(ServerUrlVariable) ?? string.Empty).Trim();
            string key = (Environment.GetEnvironmentVariable(UploadKeyVariable) ?? string.Empty).Trim();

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
            if (local && Environment.GetEnvironmentVariable(AllowLocalhostVariable) != "1")
            {
                throw new BuildFailedException(
                    "[LogKit] " + ServerUrlVariable + "이 로컬 주소입니다. 다른 PC에서 실행될 빌드에 로컬 주소가 들어갑니다. 로컬 테스트라면 " + AllowLocalhostVariable + "=1을 설정하세요.");
            }

            string directory = Path.Combine(Application.dataPath, ResourcesFolderName);
            string filePath = Path.Combine(directory, FileName);
            string json = JsonUtility.ToJson(new LogKit.LogKitBuildConfig
            {
                serverUrl = url,
                uploadKey = key
            });

            SetPendingCleanup(true);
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

            Debug.Log("[LogKit] 빌드 설정을 넣었습니다: 서버 " + uri.Host + ":" + uri.Port + ", 업로드 키 " + key.Length + "자");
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
