using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace LogKit.EditorTools
{
    /// <summary>
    /// LogKit의 에디터 설정(UserSettings/LogKitLocal.json)과 실시간 전송 진단을 한 곳에서 다루는 창.
    /// 설정 파일은 Git에 커밋되지 않으므로 서버 주소·업로드 키를 씬이나 프리팹에 남기지 않아도 되고,
    /// 씬의 GameLogger Inspector나 GameLogger.Configure()가 비어 있으면 에디터 Play 시작 때 이 설정이 자동 적용된다.
    /// 업로드 키 원문은 비밀번호 칸과 메모리에만 두고 어떤 로그나 상태 문구에도 출력하지 않는다.
    /// </summary>
    public sealed class LogKitControlWindow : EditorWindow
    {
        private const double RepaintIntervalSeconds = 0.4;
        private const double HealthTimeoutSeconds = 3;
        private const int FlushTimeoutMilliseconds = 3000;

        private static readonly string[] ReleaseBackendValues = { "", "local", "posthog", "disabled", "logkit" };
        private static readonly string[] ReleaseBackendLabels =
        {
            "자동 (환경변수 / PostHog)",
            "Local (로컬 전용 · 외부 전송 없음)",
            "PostHog (릴리스 텔레메트리)",
            "Disabled (완전 비활성화)",
            "LogKit (사내 서버)"
        };

        [SerializeField] private string _serverUrl = string.Empty;
        [SerializeField] private bool _uploadInEditor = true;
        [SerializeField] private string _releaseBackend = string.Empty;
        [SerializeField] private int _localRetentionDays = 7;
        [SerializeField] private int _localMaxSizeMegabytes = 100;
        [SerializeField] private string _posthogHost = PostHogClient.DefaultHost;

        // 키와 붙여넣은 인계 원문은 직렬화하지 않아 윈도우 레이아웃·에디터 저장소에 남기지 않는다.
        private string _apiKey = string.Empty;
        private string _posthogApiKey = string.Empty;
        private string _handoffText = string.Empty;

        private bool _handoffFoldout;
        private Vector2 _scroll;
        private string _message = string.Empty;
        private MessageType _messageType = MessageType.Info;
        private GUIStyle _badgeStyle;

        private UnityWebRequest _healthRequest;
        private UnityWebRequestAsyncOperation _healthOperation;
        private string _healthTarget = string.Empty;
        private string _healthResult = string.Empty;
        private MessageType _healthType = MessageType.None;
        private double _healthDeadline;
        private long _healthStart;
        private double _lastRepaintTime;

        [MenuItem("Tools/LogKit/설정 및 상태")]
        private static void Open() => GetWindow<LogKitControlWindow>("LogKit 설정 및 상태");

        private void OnEnable()
        {
            LoadFromConfig(quiet: true);
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            CancelHealthRequest();
        }

        /// <summary>Play Mode 중 주기적으로, 연결 테스트 중에는 매 틱 창을 갱신해 큐·전송 수치를 실시간으로 보여준다.</summary>
        private void OnEditorUpdate()
        {
            if (_healthOperation != null)
            {
                PollHealthRequest();
                Repaint();
                return;
            }

            if (!Application.isPlaying)
            {
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (now - _lastRepaintTime < RepaintIntervalSeconds)
            {
                return;
            }

            _lastRepaintTime = now;
            Repaint();
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            SectionHeader("로컬 에디터 설정");
            DrawLocalSettings();

            EditorGUILayout.Space();
            EditorGUILayout.Space();

            SectionHeader("실시간 세션·전송 진단");
            DrawDiagnostics();

            EditorGUILayout.Space();
            if (!string.IsNullOrEmpty(_message))
            {
                EditorGUILayout.HelpBox(_message, _messageType);
            }

            EditorGUILayout.EndScrollView();
        }

        // ---------------------------------------------------------------- 섹션 1: 로컬 설정

        /// <summary>UserSettings/LogKitLocal.json을 읽어 입력 칸을 채운다. 파일이 없거나 손상되면 기본값(빈 값)을 쓴다.</summary>
        private void LoadFromConfig(bool quiet)
        {
            LogKitLocalConfig config = LogKitLocalConfig.Load();
            if (config != null)
            {
                _serverUrl = config.serverUrl ?? string.Empty;
                _apiKey = config.apiKey ?? string.Empty;
                _uploadInEditor = config.uploadInEditor;
                _releaseBackend = (config.releaseBackend ?? string.Empty).Trim().ToLowerInvariant();
                _localRetentionDays = config.localRetentionDays > 0 ? config.localRetentionDays : 7;
                _localMaxSizeMegabytes = config.localMaxSizeMegabytes > 0 ? config.localMaxSizeMegabytes : 100;
                _posthogHost = string.IsNullOrWhiteSpace(config.posthogHost) ? PostHogClient.DefaultHost : config.posthogHost;
                _posthogApiKey = config.posthogApiKey ?? string.Empty;
            }
            else
            {
                _serverUrl = string.Empty;
                _apiKey = string.Empty;
                _uploadInEditor = true;
                _releaseBackend = string.Empty;
                _localRetentionDays = 7;
                _localMaxSizeMegabytes = 100;
                _posthogHost = PostHogClient.DefaultHost;
                _posthogApiKey = string.Empty;
            }

            if (quiet)
            {
                return;
            }

            Say(config != null
                    ? "설정 파일을 다시 읽었습니다: " + LogKitLocalConfig.GetFilePath()
                    : "저장된 로컬 설정이 없습니다. 값을 넣고 '저장'을 누르면 " + LogKitLocalConfig.GetFilePath() + "에 만듭니다.",
                MessageType.None);
        }

        private void DrawLocalSettings()
        {
            EditorGUILayout.HelpBox(
                "설정은 UserSettings/LogKitLocal.json에 저장되어 Git에 커밋되지 않습니다. " +
                "씬의 GameLogger Inspector나 GameLogger.Configure()가 비어 있을 때 에디터 Play에서 자동 적용됩니다.",
                MessageType.Info);

            _serverUrl = EditorGUILayout.TextField(new GUIContent("서버 URL", "로그를 받는 서버의 수집 주소(/api/logs)."), _serverUrl);
            DrawApiKeyField();
            _uploadInEditor = EditorGUILayout.Toggle(new GUIContent("에디터 Play 시 서버 업로드 허용", "켜야 에디터 Play 중 쌓인 로그를 서버로 보냅니다."), _uploadInEditor);

            if (!string.IsNullOrWhiteSpace(_serverUrl) && !IsAbsoluteHttpUrl(_serverUrl))
            {
                EditorGUILayout.HelpBox("서버 URL은 http:// 또는 https://로 시작하는 절대 주소여야 합니다. 비어 있으면 코드 기본값을 그대로 씁니다.", MessageType.Warning);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("릴리스 빌드 설정", EditorStyles.boldLabel);
            int backendIndex = Math.Max(0, Array.IndexOf(ReleaseBackendValues, _releaseBackend ?? string.Empty));
            int nextIndex = EditorGUILayout.Popup(
                new GUIContent("릴리스 백엔드", "CI 환경변수(LOGKIT_RELEASE_BACKEND)가 없을 때 로컬 릴리스 빌드에 적용할 백엔드입니다."),
                backendIndex,
                ReleaseBackendLabels);
            _releaseBackend = ReleaseBackendValues[nextIndex];

            if (_releaseBackend == "local")
            {
                _localRetentionDays = Math.Max(1, EditorGUILayout.IntField(
                    new GUIContent("로컬 로그 보관 기간 (일)", "지정한 일수가 지난 이전 로컬 세션을 자동 정리합니다(기본 7일)."),
                    _localRetentionDays));
                _localMaxSizeMegabytes = Math.Max(1, EditorGUILayout.IntField(
                    new GUIContent("로컬 로그 최대 용량 (MB)", "누적 용량 초과 시 오래된 세션부터 자동 정리합니다(기본 100MB)."),
                    _localMaxSizeMegabytes));
                EditorGUILayout.HelpBox(
                    "Local 전용 모드: 외부 통신 0건, 서버 주소·인증 키를 빌드에 포함하지 않으며 " +
                    "Application.persistentDataPath/Logs/Local 에 JSONL·지표·요약 리포트를 저장합니다. " +
                    "CI에서는 LOGKIT_RELEASE_BACKEND=local 환경변수 하나로 동일하게 빌드할 수 있습니다.",
                    MessageType.Info);
            }
            else if (_releaseBackend == "disabled")
            {
                EditorGUILayout.HelpBox("Disabled 모드: 릴리스 빌드에서 로컬 저장과 외부 전송을 모두 비활성화합니다.", MessageType.None);
            }
            else
            {
                _posthogHost = EditorGUILayout.TextField(new GUIContent("PostHog 호스트", "기본 https://us.i.posthog.com (EU 클라우드는 https://eu.i.posthog.com)."), _posthogHost);
                DrawPostHogKeyField();
                if (!string.IsNullOrWhiteSpace(_posthogApiKey) && !_posthogApiKey.Trim().StartsWith("phc_", StringComparison.Ordinal))
                {
                    EditorGUILayout.HelpBox("PostHog Project API 키는 'phc_'로 시작해야 합니다(Personal API Key phx_ 사용 금지).", MessageType.Warning);
                }
                EditorGUILayout.HelpBox("릴리스 빌드 시 CI 환경변수(LOGKIT_POSTHOG_API_KEY / LOGKIT_RELEASE_BACKEND)가 없으면 여기에 저장된 설정이 자동 주입됩니다.", MessageType.None);
            }

            EditorGUILayout.Space();
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(new GUIContent("저장", "지금 입력한 값을 UserSettings/LogKitLocal.json에 씁니다."), GUILayout.MinWidth(70)))
            {
                SaveConfig();
            }

            if (GUILayout.Button(new GUIContent("초기화", "로컬 설정 파일을 지우고 입력 값을 기본값으로 되돌립니다."), GUILayout.MinWidth(70)))
            {
                ResetConfig();
            }

            if (GUILayout.Button(new GUIContent("다시 읽기", "저장된 설정 파일을 다시 읽어 입력 칸을 갱신합니다."), GUILayout.MinWidth(70)))
            {
                LoadFromConfig(quiet: false);
            }

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(new GUIContent("인계 파일(.txt) 불러오기", "운영자가 준 인계 파일에서 서버 URL과 업로드 키를 읽어서 바로 저장합니다."), GUILayout.MinWidth(150)))
            {
                ImportHandoffFile();
            }

            if (GUILayout.Button(new GUIContent("서버 연결 테스트 (/health)", "서버의 /health에 3초 안에 200 응답이 오는지 확인합니다."), GUILayout.MinWidth(150)))
            {
                StartHealthTest();
            }

            EditorGUILayout.EndHorizontal();

            if (_healthOperation != null)
            {
                EditorGUILayout.HelpBox("연결 테스트 중… " + _healthTarget, MessageType.Info);
            }
            else if (!string.IsNullOrEmpty(_healthResult))
            {
                EditorGUILayout.HelpBox(_healthResult, _healthType);
            }

            EditorGUILayout.Space();
            _handoffFoldout = EditorGUILayout.Foldout(_handoffFoldout, "인계 텍스트 붙여넣기", true, EditorStyles.foldoutHeader);
            if (_handoffFoldout)
            {
                EditorGUILayout.HelpBox("서버 URL과 UPLOAD_KEY가 적힌 텍스트를 붙여넣고 '파싱 적용'을 누르면 입력 칸에 채워집니다. 원문은 즉시 지우며, '저장'을 눌러야 파일에 반영됩니다.", MessageType.None);
                _handoffText = EditorGUILayout.TextArea(_handoffText, GUILayout.MinHeight(64));
                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_handoffText)))
                {
                    if (GUILayout.Button("파싱 적용", GUILayout.MinWidth(90)))
                    {
                        Say(ApplyHandoffText(_handoffText, save: false), MessageType.None);
                    }
                }
            }
        }

        /// <summary>업로드 키 입력 칸. 값은 비밀번호 칸에 두고, 평문 대신 설정 여부 배지만 옆에 붙인다.</summary>
        private void DrawApiKeyField()
        {
            EditorGUILayout.BeginHorizontal();
            _apiKey = EditorGUILayout.PasswordField(new GUIContent("업로드 API 키", "서버의 업로드 키. 화면에는 설정 여부만 표시하고 원문은 보여주지 않습니다."), _apiKey);
            bool set = !string.IsNullOrEmpty(_apiKey);
            DrawBadge(set ? "설정됨" : "비어 있음", set);
            EditorGUILayout.EndHorizontal();
        }

        private void DrawPostHogKeyField()
        {
            EditorGUILayout.BeginHorizontal();
            _posthogApiKey = EditorGUILayout.PasswordField(new GUIContent("PostHog API 키", "릴리스 빌드용 PostHog Project API 키(phc_...). 원문은 화면이나 로그에 출력하지 않습니다."), _posthogApiKey);
            bool set = !string.IsNullOrWhiteSpace(_posthogApiKey);
            DrawBadge(set ? "설정됨" : "비어 있음", set);
            EditorGUILayout.EndHorizontal();
        }

        /// <summary>설정이 저장됐는지 비어 있는지 알려주는 작은 색 배지. 키 값 자체는 보여주지 않는다.</summary>
        private void DrawBadge(string label, bool ok)
        {
            if (_badgeStyle == null)
            {
                _badgeStyle = new GUIStyle(EditorStyles.miniBoldLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    padding = new RectOffset(6, 6, 2, 2),
                };
                _badgeStyle.normal.textColor = Color.white;
            }

            GUIContent content = new GUIContent(label);
            Vector2 size = _badgeStyle.CalcSize(content);
            Rect rect = GUILayoutUtility.GetRect(size.x + 12, size.y + 4);
            if (Event.current.type != EventType.Repaint)
            {
                return;
            }

            EditorGUI.DrawRect(rect, ok ? new Color(0.24f, 0.55f, 0.32f) : new Color(0.55f, 0.34f, 0.20f));
            GUI.Label(rect, content, _badgeStyle);
        }

        private void SaveConfig()
        {
            bool urlLooksAbsolute = string.IsNullOrWhiteSpace(_serverUrl) || IsAbsoluteHttpUrl(_serverUrl);
            try
            {
                LogKitLocalConfig.Save(new LogKitLocalConfig
                {
                    serverUrl = (_serverUrl ?? string.Empty).Trim(),
                    apiKey = _apiKey ?? string.Empty,
                    uploadInEditor = _uploadInEditor,
                    releaseBackend = (_releaseBackend ?? string.Empty).Trim().ToLowerInvariant(),
                    localRetentionDays = Math.Max(1, _localRetentionDays),
                    localMaxSizeMegabytes = Math.Max(1, _localMaxSizeMegabytes),
                    posthogHost = string.IsNullOrWhiteSpace(_posthogHost) ? PostHogClient.DefaultHost : _posthogHost.Trim(),
                    posthogApiKey = (_posthogApiKey ?? string.Empty).Trim(),
                });
            }
            catch (Exception e)
            {
                Say("설정을 저장하지 못했습니다: " + e.Message, MessageType.Error);
                return;
            }

            Say(urlLooksAbsolute
                ? "설정을 저장했습니다: " + LogKitLocalConfig.GetFilePath()
                : "저장했습니다만 서버 URL이 http:// 또는 https:// 절대 주소가 아니라 연결 테스트에 쓰지 않습니다.",
                urlLooksAbsolute ? MessageType.Info : MessageType.Warning);
        }

        private void ResetConfig()
        {
            try
            {
                LogKitLocalConfig.Delete();
            }
            catch (Exception e)
            {
                Say("설정 파일을 삭제하지 못했습니다: " + e.Message, MessageType.Error);
            }

            _serverUrl = string.Empty;
            _apiKey = string.Empty;
            _releaseBackend = string.Empty;
            _localRetentionDays = 7;
            _localMaxSizeMegabytes = 100;
            _posthogHost = PostHogClient.DefaultHost;
            _posthogApiKey = string.Empty;
            _handoffText = string.Empty;
            _uploadInEditor = true;
            Say("로컬 설정 파일을 삭제하고 입력 값을 기본값으로 되돌렸습니다.", MessageType.Info);
        }

        /// <summary>운영자가 준 인계 .txt를 불러와 URL·키를 채우고 바로 저장한다. 원문과 키는 화면에 출력하지 않는다.</summary>
        private void ImportHandoffFile()
        {
            string path = EditorUtility.OpenFilePanel("LogKit 인계 파일 선택", "", "txt");
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                Say("인계 파일을 읽지 못했습니다: " + e.Message, MessageType.Error);
                return;
            }

            string summary = ApplyHandoffText(text, save: true);
            Say(Path.GetFileName(path) + " — " + summary, MessageType.None);
        }

        /// <summary>
        /// 인계 텍스트에서 서버 URL과 업로드 키를 해석해 입력 칸에 채운다. 붙여넣은 원문은 항상 지워 비밀이 남지 않게 하고,
        /// 파일에서 불러온 경우에만 로컬 설정에 바로 저장한다. 반환하는 요약 문구에 키 값은 넣지 않는다.
        /// </summary>
        private string ApplyHandoffText(string text, bool save)
        {
            try
            {
                if (!LogKitLocalConfig.TryParseHandoffText(text, out string serverUrl, out string uploadKey))
                {
                    return "서버 URL과 UPLOAD_KEY를 찾지 못했습니다. 입력 값은 바꾸지 않았습니다.";
                }

                _serverUrl = string.IsNullOrEmpty(serverUrl) ? _serverUrl : serverUrl;
                if (!string.IsNullOrEmpty(uploadKey))
                {
                    _apiKey = uploadKey;
                }

                if (save)
                {
                    LogKitLocalConfig.Save(new LogKitLocalConfig
                    {
                        serverUrl = _serverUrl ?? string.Empty,
                        apiKey = _apiKey ?? string.Empty,
                        uploadInEditor = _uploadInEditor,
                        releaseBackend = (_releaseBackend ?? string.Empty).Trim().ToLowerInvariant(),
                        localRetentionDays = Math.Max(1, _localRetentionDays),
                        localMaxSizeMegabytes = Math.Max(1, _localMaxSizeMegabytes),
                        posthogHost = string.IsNullOrWhiteSpace(_posthogHost) ? PostHogClient.DefaultHost : _posthogHost.Trim(),
                        posthogApiKey = (_posthogApiKey ?? string.Empty).Trim(),
                    });
                }

                return "서버 URL과 업로드 키를 채웠습니다." +
                    (save ? " 바로 저장했습니다." : " '저장'을 누르면 파일에 반영됩니다.") +
                    (_uploadInEditor ? string.Empty : " '에디터 Play 시 서버 업로드 허용'이 꺼져 있어 Play 로그는 서버로 보내지지 않습니다.");
            }
            catch (Exception e)
            {
                return "인계 텍스트를 적용하지 못했습니다: " + e.Message;
            }
            finally
            {
                _handoffText = string.Empty;
            }
        }

        // ---------------------------------------------------------------- 섹션 2: 진단

        private void DrawDiagnostics()
        {
            LogKitStatusSnapshot snapshot = GameLogger.GetStatusSnapshot();

            Labeled("상태", Application.isPlaying
                ? (snapshot.isInitialized ? "실행 중" : "실행 중 (LogKit 초기화 전)")
                : "대기 (Play Mode 아님)");
            Labeled("활성 백엔드", string.IsNullOrEmpty(snapshot.activeBackend) ? "-" : snapshot.activeBackend);
            Labeled("세션 ID", string.IsNullOrEmpty(snapshot.sessionId) ? "-" : snapshot.sessionId);
            Labeled("서버 URL", DescribeUrl(snapshot.serverUrl));
            Labeled("설정 출처", string.IsNullOrEmpty(snapshot.configSource) ? "-" : snapshot.configSource);
            Labeled("API 키", snapshot.hasApiKey ? "설정됨" : "비어 있음");
            Labeled("업로드", snapshot.uploadEnabled ? "활성" : "비활성");
            Labeled("큐 대기", snapshot.queuedEntries.ToString(CultureInfo.InvariantCulture) + "건");
            Labeled("전송 완료 파트", snapshot.sentParts.ToString(CultureInfo.InvariantCulture) + "개");
            Labeled("마지막 HTTP 상태", DescribeHttp(snapshot));
            Labeled("마지막 전송 시각", FormatUtc(snapshot.lastUploadUtc));
            Labeled("로그 폴더", string.IsNullOrEmpty(snapshot.logDirectory) ? "(Play 전에는 기본 폴더)" : snapshot.logDirectory);
            Labeled("마지막 오류", string.IsNullOrEmpty(snapshot.lastError) ? "없음" : snapshot.lastError);

            EditorGUILayout.Space();
            EditorGUILayout.BeginHorizontal();
            DrawPlayModeButton(new GUIContent("즉시 전송", "대기 중인 로그를 곧바로 서버로 보냅니다(Play Mode에서만 동작)."), Flush);
            DrawPlayModeButton(new GUIContent("테스트 로그 1건 보내기", "로그 1건을 적고 곧바로 보냅니다(Play Mode에서만 동작)."), SendTestLog);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(new GUIContent("로컬 로그 폴더 열기", "세션 jsonl·metrics가 쌓이는 폴더를 탐색기에서 엽니다."), GUILayout.MinWidth(150)))
            {
                OpenLogFolder(snapshot.logDirectory);
            }

            if (GUILayout.Button(new GUIContent("로컬 로그 ZIP 내보내기", "최근 로컬 로그(.jsonl·.metrics.json·.summary.json)를 제보용 ZIP으로 묶어 저장합니다."), GUILayout.MinWidth(150)))
            {
                ExportLocalLogsZip();
            }

            EditorGUILayout.EndHorizontal();

            using (new EditorGUI.DisabledScope(!TryAbsoluteUrl(CurrentServerUrl(), out _)))
            {
                if (GUILayout.Button(new GUIContent("GM 툴 브라우저 열기", "서버의 /dashboard 대시보드를 브라우저에서 엽니다."), GUILayout.MinWidth(150)))
                {
                    OpenDashboard();
                }
            }
        }

        /// <summary>Play Mode에서만 동작하는 버튼(즉시 전송·테스트 로그).</summary>
        private static void DrawPlayModeButton(GUIContent content, Action action)
        {
            EditorGUI.BeginDisabledGroup(!Application.isPlaying);
            if (GUILayout.Button(content, GUILayout.MinWidth(150)))
            {
                action();
            }

            EditorGUI.EndDisabledGroup();
        }

        private static void Flush() => GameLogger.FlushNow(FlushTimeoutMilliseconds);

        private static void SendTestLog()
        {
            GameLogger.Info("LogKit", "Editor test log");
            GameLogger.FlushNow(FlushTimeoutMilliseconds);
        }

        /// <summary>세션 로그가 쌓이는 폴더를 확인하고 탐색기에서 연다. Play 전이면 기본 경로(persistentDataPath/Logs)를 만든다.</summary>
        private void OpenLogFolder(string logDirectory)
        {
            string folder = string.IsNullOrWhiteSpace(logDirectory)
                ? Path.Combine(Application.persistentDataPath, "Logs")
                : logDirectory;

            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception e)
            {
                Say("로그 폴더를 열지 못했습니다: " + e.Message, MessageType.Error);
                return;
            }

            EditorUtility.RevealInFinder(folder);
            Say("로그 폴더를 열었습니다: " + folder, MessageType.None);
        }

        private void ExportLocalLogsZip()
        {
            string zipPath = GameLogger.ExportLocalLogs();
            if (string.IsNullOrEmpty(zipPath))
            {
                Say("내보낼 로컬 로그가 없습니다.", MessageType.Warning);
                return;
            }

            EditorUtility.RevealInFinder(zipPath);
            Say("로컬 로그 ZIP을 생성했습니다: " + zipPath, MessageType.Info);
        }

        /// <summary>현재 서버 주소에서 GM 툴(/dashboard) 주소를 짝 지어 브라우저로 연다. 절대 주소일 때만 동작한다.</summary>
        private void OpenDashboard()
        {
            if (!TryPathUrl(CurrentServerUrl(), "/dashboard", out string dashboardUrl))
            {
                Say("서버 URL이 http:// 또는 https:// 절대 주소가 아니라 대시보드를 열 수 없습니다.", MessageType.Warning);
                return;
            }

            Application.OpenURL(dashboardUrl);
            Say("대시보드를 브라우저에서 열었습니다.", MessageType.None);
        }

        // ---------------------------------------------------------------- 공통 헬퍼

        /// <summary>진단에 쓰는 서버 주소: 실행 중이며 실제로 적용된 주소, 없으면 입력 칸(비어 있으면 저장된 설정)의 값.</summary>
        private string CurrentServerUrl()
        {
            string applied = GameLogger.GetStatusSnapshot().serverUrl;
            if (!string.IsNullOrWhiteSpace(applied))
            {
                return applied;
            }

            return _serverUrl ?? string.Empty;
        }

        private static string DescribeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return "(설정되지 않음)";
            }

            return IsAbsoluteHttpUrl(url) ? url : url + " (절대 주소 아님)";
        }

        private static string DescribeHttp(LogKitStatusSnapshot snapshot)
        {
            string status = string.IsNullOrEmpty(snapshot.lastUploadStatus) ? "None" : snapshot.lastUploadStatus;
            return snapshot.lastHttpStatusCode == 0 ? status + " (아직 요청 없음)" : snapshot.lastHttpStatusCode + " · " + status;
        }

        /// <summary>ISO 8601(UTC) 시각을 로컬 시각로 바꿔 읽기 쉽게 보여준다.</summary>
        private static string FormatUtc(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }

            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime utc))
            {
                return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (로컬)";
            }

            return value;
        }

        private static void SectionHeader(string title) => EditorGUILayout.LabelField(title, EditorStyles.boldLabel);

        private static void Labeled(string label, string value) =>
            EditorGUILayout.LabelField(new GUIContent(label, value), new GUIContent(value));

        private void Say(string message, MessageType type)
        {
            _message = message;
            _messageType = type;
        }

        private static bool IsAbsoluteHttpUrl(string value) => TryAbsoluteUrl(value, out _);

        private static bool TryAbsoluteUrl(string value, out Uri uri) =>
            Uri.TryCreate((value ?? string.Empty).Trim(), UriKind.Absolute, out uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        /// <summary>서버 주소에서 스킨·호스트·포트만 살리고 경로를 지정한 값으로 바꿔 절대 주소를 만든다.</summary>
        private static bool TryPathUrl(string serverUrl, string path, out string result)
        {
            result = string.Empty;
            if (!TryAbsoluteUrl(serverUrl, out Uri uri))
            {
                return false;
            }

            var builder = new UriBuilder(uri) { Path = path, Query = string.Empty, Fragment = string.Empty };
            result = builder.Uri.ToString();
            return true;
        }

        // ---------------------------------------------------------------- 연결 테스트

        /// <summary>수집 주소(/api/logs)에서 /health로 짝 지어(또는 scheme+host+port+/health) 3초 안에 200이 오는지 확인한다.</summary>
        private void StartHealthTest()
        {
            CancelHealthRequest();

            if (!TryHealthUrl(CurrentServerUrl(), out string healthUrl))
            {
                _healthResult = "서버 URL이 http:// 또는 https:// 절대 주소가 아니라 /health를 테스트할 수 없습니다.";
                _healthType = MessageType.Warning;
                return;
            }

            _healthTarget = healthUrl;
            _healthResult = string.Empty;
            _healthStart = Stopwatch.GetTimestamp();
            _healthDeadline = EditorApplication.timeSinceStartup + HealthTimeoutSeconds;
            _healthRequest = UnityWebRequest.Get(healthUrl);
            _healthOperation = _healthRequest.SendWebRequest();
        }

        /// <summary>진행 중인 연결 테스트를 취소하고 요청을 해제한다.</summary>
        private void CancelHealthRequest()
        {
            if (_healthRequest == null)
            {
                _healthOperation = null;
                return;
            }

            try
            {
                if (!_healthRequest.isDone)
                {
                    _healthRequest.Abort();
                }
            }
            catch (Exception)
            {
                // 취소는 부수적인 정리일 뿐이고 실패해도 진행을 막지 않는다.
            }
            finally
            {
                _healthRequest.Dispose();
                _healthRequest = null;
                _healthOperation = null;
            }
        }

        /// <summary>요청이 끝나거나 3초가 지나면 결과 문구를 정리한다. 응답 본문은 상태 확인용 짧은 텍스트를 한 줄로 잘라 덧붙인다.</summary>
        private void PollHealthRequest()
        {
            if (_healthOperation == null || _healthRequest == null)
            {
                return;
            }

            bool timedOut = !_healthOperation.isDone && EditorApplication.timeSinceStartup > _healthDeadline;
            if (!timedOut && !_healthOperation.isDone)
            {
                return;
            }

            double elapsedMs = ElapsedMilliseconds(_healthStart);
            try
            {
                if (timedOut)
                {
                    _healthRequest.Abort();
                    _healthResult = string.Format(CultureInfo.InvariantCulture,
                        "연결 시간 초과 ({0:0}초): {1}", HealthTimeoutSeconds, _healthTarget);
                    _healthType = MessageType.Error;
                    return;
                }

                if (_healthRequest.result == UnityWebRequest.Result.Success && _healthRequest.responseCode == 200)
                {
                    _healthResult = string.Format(CultureInfo.InvariantCulture,
                        "연결 성공 — HTTP 200, {0:0}ms, {1} 응답: {2}", elapsedMs, _healthTarget, HealthBody(_healthRequest));
                    _healthType = MessageType.Info;
                    return;
                }

                _healthResult = string.Format(CultureInfo.InvariantCulture,
                    "연결 실패 — HTTP {0}, {1:0}ms, {2} ({3})",
                    _healthRequest.responseCode, elapsedMs, _healthTarget, _healthRequest.error);
                _healthType = MessageType.Error;
            }
            catch (Exception e)
            {
                _healthResult = "연결 테스트를 끝내지 못했습니다: " + e.Message;
                _healthType = MessageType.Error;
            }
            finally
            {
                _healthRequest.Dispose();
                _healthRequest = null;
                _healthOperation = null;
            }
        }

        private static string HealthBody(UnityWebRequest request)
        {
            if (request.downloadHandler is not DownloadHandlerBuffer buffer)
            {
                return string.Empty;
            }

            string body = (buffer.text ?? string.Empty).Trim().Replace('\r', ' ').Replace('\n', ' ');
            return body.Length > 40 ? body.Substring(0, 40) + "…" : body;
        }

        private static bool TryHealthUrl(string serverUrl, out string healthUrl) => TryPathUrl(serverUrl, "/health", out healthUrl);

        private static double ElapsedMilliseconds(long startTimestamp) =>
            (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
    }
}
