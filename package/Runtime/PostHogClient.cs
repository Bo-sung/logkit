using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LogKit
{
    /// <summary>
    /// 릴리스 빌드 전용 PostHog 배치 전송기.
    /// 내부 LogKit 서버 대신 PostHog Capture API(/batch/)로 요약 이벤트와 중복 제거된 $exception만 전송한다.
    /// 기본으로 $process_person_profile=false(익명 이벤트)와 세션당 이벤트·예외 상한, PII 경로 마스킹을 강제해
    /// 스파이크 상황에서도 무료 한도와 개인정보 안전성을 지킨다.
    /// </summary>
    internal sealed class PostHogClient
    {
        public const string DefaultHost = "https://us.i.posthog.com";
        public const int DefaultMaxEventsPerSession = 60;
        public const int DefaultMaxExceptionsPerSession = 20;
        private const int MaxBatchSize = 20;
        private const int MaxQueueSize = 100;
        private const int FlushIntervalMilliseconds = 60000;
        private const int InitialBackoffMilliseconds = 10000;
        private const int MaxBackoffMilliseconds = 60000;
        private const int MaxMessageChars = 1000;
        private const int MaxStackFrames = 32;

        // Windows(C:\Users\<name>\, C:/Users/<name>/) 및 macOS/Linux(/Users/<name>/, /home/<name>/) 사용자명 경로를 마스킹한다.
        private static readonly Regex WindowsUserPathRegex = new Regex(
            @"(?i)([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\r\n""']+)",
            RegexOptions.Compiled);
        private static readonly Regex UnixUserPathRegex = new Regex(
            @"(/(?:Users|home)/)([^/\r\n""']+)",
            RegexOptions.Compiled);

        // Unity 스택 프레임 예: "Foo.Bar.Baz (System.Int32 x) (at Assets/Scripts/Foo.cs:42)"
        private static readonly Regex UnityFrameAtRegex = new Regex(
            @"^\s*(?:at\s+)?(?<func>.+?)\s*\(at\s+(?<file>.+?):(?<line>\d+)\)\s*$",
            RegexOptions.Compiled);
        // .NET 스택 프레임 예: "  at Foo.Bar.Baz() in C:\path\Foo.cs:line 42"
        private static readonly Regex DotNetFrameInRegex = new Regex(
            @"^\s*at\s+(?<func>.+?)\s+in\s+(?<file>.+?):(?:line\s+)?(?<line>\d+)\s*$",
            RegexOptions.Compiled);

        private readonly string _batchUrl;
        private readonly string _apiKey;
        private readonly string _distinctId;
        private readonly string _sessionId;
        private readonly string _appVersion;
        private readonly string _unityVersion;
        private readonly string _platform;
        private readonly int _timeoutMilliseconds;
        private readonly int _maxEventsPerSession;
        private readonly int _maxExceptionsPerSession;
        private readonly Action<UploadOutcome> _onUpload;

        private readonly object _gate = new object();
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly HashSet<string> _seenExceptions = new HashSet<string>(StringComparer.Ordinal);
        private int _customEventCount;
        private int _exceptionCount;
        private int _droppedEvents;
        private volatile bool _stopped;
        private volatile bool _stoppedForSession;
        private Thread _worker;

        internal int QueuedCount
        {
            get { lock (_gate) return _queue.Count; }
        }

        internal int DroppedEvents
        {
            get { lock (_gate) return _droppedEvents; }
        }

        internal string EndpointUrl => _batchUrl;

        internal PostHogClient(
            string host,
            string apiKey,
            string distinctId,
            string sessionId,
            string appVersion,
            string unityVersion,
            string platform,
            int timeoutSeconds,
            int maxEventsPerSession,
            int maxExceptionsPerSession,
            Action<UploadOutcome> onUpload)
        {
            _batchUrl = NormalizeHost(host) + "/batch/";
            _apiKey = (apiKey ?? string.Empty).Trim();
            _distinctId = string.IsNullOrWhiteSpace(distinctId) ? Guid.NewGuid().ToString("N") : distinctId.Trim();
            _sessionId = sessionId ?? string.Empty;
            _appVersion = appVersion ?? string.Empty;
            _unityVersion = unityVersion ?? string.Empty;
            _platform = platform ?? string.Empty;
            _timeoutMilliseconds = Math.Min(int.MaxValue / 1000, Math.Max(1, timeoutSeconds)) * 1000;
            _maxEventsPerSession = maxEventsPerSession > 0 ? maxEventsPerSession : DefaultMaxEventsPerSession;
            _maxExceptionsPerSession = maxExceptionsPerSession > 0 ? maxExceptionsPerSession : DefaultMaxExceptionsPerSession;
            _onUpload = onUpload;
        }

        internal static string NormalizeHost(string host)
        {
            string trimmed = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim();
            trimmed = trimmed.TrimEnd('/');
            if (trimmed.EndsWith("/batch", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/batch".Length).TrimEnd('/');
            else if (trimmed.EndsWith("/capture", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/capture".Length).TrimEnd('/');
            return trimmed.Length == 0 ? DefaultHost : trimmed;
        }

        internal void Start()
        {
            lock (_gate)
            {
                if (_worker != null || _stopped) return;
                _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "LogKit.PostHog" };
                _worker.Start();
            }
        }

        internal void EnqueueSessionStart(string scene)
        {
            if (_stoppedForSession) return;
            StringBuilder props = new StringBuilder(256);
            props.Append('{');
            AppendStringProp(props, "unity_version", _unityVersion, false);
            props.Append('}');
            EnqueueRawEvent("session_start", scene, props.ToString(), bypassEventCap: true);
        }

        internal void EnqueueSessionEnd(string scene, double durationSec, bool endedCleanly, MetricSample[] metrics)
        {
            if (_stoppedForSession) return;
            string propsJson = BuildSessionEndPropertiesJson(durationSec, endedCleanly, DroppedEvents, metrics);
            EnqueueRawEvent("session_end", scene, propsJson, bypassEventCap: true);
        }

        internal bool EnqueueCustomEvent(string eventName, string scene, string propertiesJson)
        {
            if (_stoppedForSession || string.IsNullOrWhiteSpace(eventName))
                return false;

            string safeName = eventName.Trim();
            if (safeName.Length > 128) safeName = safeName.Substring(0, 128);
            return EnqueueRawEvent(safeName, scene, propertiesJson, bypassEventCap: false);
        }

        internal bool EnqueueException(string exceptionType, string message, string stackTrace, string level, string scene, bool handled)
        {
            if (_stoppedForSession)
                return false;

            string safeType = string.IsNullOrWhiteSpace(exceptionType) ? "UnityError" : exceptionType.Trim();
            string cleanMessage = Truncate(ScrubPiiPaths(message ?? string.Empty), MaxMessageChars);
            string cleanStack = ScrubPiiPaths(stackTrace ?? string.Empty);
            List<StackFrameInfo> frames = ParseStackFrames(cleanStack);
            string topFrame = frames.Count > 0 ? frames[0].Function + "@" + frames[0].Filename + ":" + frames[0].LineNo : string.Empty;
            string fingerprint = safeType + "|" + cleanMessage + "|" + topFrame;

            lock (_gate)
            {
                if (_stoppedForSession) return false;
                if (!_seenExceptions.Add(fingerprint))
                    return false;
                if (_exceptionCount >= _maxExceptionsPerSession)
                {
                    _droppedEvents++;
                    return false;
                }
                _exceptionCount++;
            }

            string eventJson = BuildExceptionEventJson(
                _distinctId,
                DateTime.UtcNow.ToString("o"),
                _sessionId,
                _appVersion,
                _platform,
                scene ?? string.Empty,
                safeType,
                cleanMessage,
                frames,
                string.IsNullOrWhiteSpace(level) ? "error" : level,
                fingerprint,
                handled);

            return EnqueueSerialized(eventJson);
        }

        internal void FlushNow(int timeoutMilliseconds)
        {
            if (_stoppedForSession || string.IsNullOrEmpty(_apiKey))
                return;

            Thread flushThread = new Thread(() => FlushAllBatches()) { IsBackground = true, Name = "LogKit.PostHog.Flush" };
            flushThread.Start();
            if (timeoutMilliseconds > 0)
                flushThread.Join(timeoutMilliseconds);
        }

        internal void StopAndFlush(int timeoutMilliseconds)
        {
            Thread workerToJoin;
            lock (_gate)
            {
                _stopped = true;
                workerToJoin = _worker;
                _worker = null;
                Monitor.PulseAll(_gate);
            }

            if (workerToJoin != null)
                workerToJoin.Join(Math.Min(500, Math.Max(0, timeoutMilliseconds)));

            if (_stoppedForSession || string.IsNullOrEmpty(_apiKey))
                return;

            Thread finalThread = new Thread(() => FlushAllBatches()) { IsBackground = false, Name = "LogKit.PostHog.QuitFlush" };
            finalThread.Start();
            if (timeoutMilliseconds > 0)
                finalThread.Join(timeoutMilliseconds);
        }

        private bool EnqueueRawEvent(string eventName, string scene, string propertiesJson, bool bypassEventCap)
        {
            lock (_gate)
            {
                if (_stoppedForSession) return false;
                if (!bypassEventCap)
                {
                    if (_customEventCount >= _maxEventsPerSession)
                    {
                        _droppedEvents++;
                        return false;
                    }
                    _customEventCount++;
                }
            }

            string eventJson = BuildEventJson(
                eventName,
                _distinctId,
                DateTime.UtcNow.ToString("o"),
                _sessionId,
                _appVersion,
                _platform,
                scene ?? string.Empty,
                propertiesJson);

            return EnqueueSerialized(eventJson);
        }

        private bool EnqueueSerialized(string eventJson)
        {
            lock (_gate)
            {
                if (_stoppedForSession) return false;
                if (_queue.Count >= MaxQueueSize)
                {
                    _queue.Dequeue();
                    _droppedEvents++;
                }
                _queue.Enqueue(eventJson);
                if (_queue.Count >= MaxBatchSize)
                    Monitor.PulseAll(_gate);
            }
            return true;
        }

        private void WorkerLoop()
        {
            int backoff = 0;
            while (true)
            {
                lock (_gate)
                {
                    if (_stopped || _stoppedForSession) return;
                    if (_queue.Count < MaxBatchSize)
                        Monitor.Wait(_gate, backoff > 0 ? backoff : FlushIntervalMilliseconds);
                    if (_stopped || _stoppedForSession) return;
                    if (_queue.Count == 0) continue;
                }

                UploadOutcome outcome = FlushOneBatch();
                if (outcome.result == UploadResult.Success)
                {
                    backoff = 0;
                }
                else if (outcome.statusCode == 401 || outcome.statusCode == 402 || outcome.statusCode == 403)
                {
                    _stoppedForSession = true;
                    return;
                }
                else if (outcome.result == UploadResult.Failed)
                {
                    backoff = backoff == 0 ? InitialBackoffMilliseconds : Math.Min(MaxBackoffMilliseconds, backoff * 2);
                }
            }
        }

        private void FlushAllBatches()
        {
            for (int guard = 0; guard < 10; guard++)
            {
                if (_stoppedForSession) return;
                if (QueuedCount == 0) return;
                UploadOutcome outcome = FlushOneBatch();
                if (outcome.result != UploadResult.Success)
                    return;
            }
        }

        private UploadOutcome FlushOneBatch()
        {
            List<string> batch;
            lock (_gate)
            {
                if (_queue.Count == 0)
                    return new UploadOutcome(UploadResult.Success, 200, string.Empty);

                int count = Math.Min(MaxBatchSize, _queue.Count);
                batch = new List<string>(count);
                for (int i = 0; i < count; i++)
                    batch.Add(_queue.Dequeue());
            }

            if (string.IsNullOrEmpty(_apiKey))
                return new UploadOutcome(UploadResult.Failed, 0, "Missing PostHog API key");

            string payload = BuildBatchPayload(_apiKey, batch);
            UploadOutcome outcome = SendPayload(payload);
            if (outcome.statusCode == 401 || outcome.statusCode == 402 || outcome.statusCode == 403)
            {
                _stoppedForSession = true;
            }
            else if (outcome.result == UploadResult.Failed)
            {
                // 실패한 배치는 용량 여유 범위에서 다시 앞에 넣지 않고 뒤에 보존해 메모리 폭증을 막는다.
                lock (_gate)
                {
                    foreach (string item in batch)
                    {
                        if (_queue.Count < MaxQueueSize)
                            _queue.Enqueue(item);
                        else
                            _droppedEvents++;
                    }
                }
            }

            try { _onUpload?.Invoke(outcome); } catch { }
            return outcome;
        }

        private UploadOutcome SendPayload(string payload)
        {
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(payload);
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(_batchUrl);
                request.Method = "POST";
                request.ContentType = "application/json; charset=utf-8";
                request.ContentLength = body.Length;
                request.Timeout = _timeoutMilliseconds;
                request.ReadWriteTimeout = _timeoutMilliseconds;

                using (Stream requestStream = request.GetRequestStream())
                {
                    requestStream.Write(body, 0, body.Length);
                }

                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    int status = (int)response.StatusCode;
                    return new UploadOutcome(status >= 200 && status <= 299 ? UploadResult.Success : UploadResult.Failed, status, string.Empty);
                }
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse err)
            {
                using (err)
                {
                    int status = (int)err.StatusCode;
                    UploadResult result = (status == 400 || status == 413) ? UploadResult.Rejected : UploadResult.Failed;
                    return new UploadOutcome(result, status, "HTTP " + status);
                }
            }
            catch (WebException ex)
            {
                return new UploadOutcome(UploadResult.Failed, 0, ex.Status.ToString());
            }
            catch (Exception ex)
            {
                return new UploadOutcome(UploadResult.Failed, 0, ex.GetType().Name);
            }
        }

        internal static string BuildBatchPayload(string apiKey, IReadOnlyList<string> eventJsonItems)
        {
            StringBuilder sb = new StringBuilder(512 + eventJsonItems.Count * 256);
            sb.Append("{\"api_key\":");
            AppendJsonString(sb, apiKey ?? string.Empty);
            sb.Append(",\"batch\":[");
            for (int i = 0; i < eventJsonItems.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(eventJsonItems[i]);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        internal static string BuildEventJson(
            string eventName,
            string distinctId,
            string timestampUtc,
            string sessionId,
            string appVersion,
            string platform,
            string scene,
            string customPropertiesJson)
        {
            StringBuilder sb = new StringBuilder(384);
            sb.Append("{\"event\":");
            AppendJsonString(sb, eventName);
            sb.Append(",\"distinct_id\":");
            AppendJsonString(sb, distinctId);
            sb.Append(",\"timestamp\":");
            AppendJsonString(sb, timestampUtc);
            sb.Append(",\"properties\":{\"$process_person_profile\":false");
            AppendStringProp(sb, "session_id", sessionId, true);
            AppendStringProp(sb, "app_version", appVersion, true);
            AppendStringProp(sb, "platform", platform, true);
            if (!string.IsNullOrEmpty(scene))
                AppendStringProp(sb, "scene", scene, true);
            AppendCustomProperties(sb, customPropertiesJson);
            sb.Append("}}");
            return sb.ToString();
        }

        internal static string BuildExceptionEventJson(
            string distinctId,
            string timestampUtc,
            string sessionId,
            string appVersion,
            string platform,
            string scene,
            string exceptionType,
            string cleanMessage,
            IReadOnlyList<StackFrameInfo> frames,
            string level,
            string fingerprint,
            bool handled)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append("{\"event\":\"$exception\",\"distinct_id\":");
            AppendJsonString(sb, distinctId);
            sb.Append(",\"timestamp\":");
            AppendJsonString(sb, timestampUtc);
            sb.Append(",\"properties\":{\"$process_person_profile\":false");
            AppendStringProp(sb, "session_id", sessionId, true);
            AppendStringProp(sb, "app_version", appVersion, true);
            AppendStringProp(sb, "platform", platform, true);
            if (!string.IsNullOrEmpty(scene))
                AppendStringProp(sb, "scene", scene, true);
            AppendStringProp(sb, "$exception_level", level, true);
            AppendStringProp(sb, "$exception_fingerprint", fingerprint, true);
            sb.Append(",\"$exception_list\":[{\"type\":");
            AppendJsonString(sb, exceptionType);
            sb.Append(",\"value\":");
            AppendJsonString(sb, cleanMessage);
            sb.Append(",\"mechanism\":{\"handled\":");
            sb.Append(handled ? "true" : "false");
            sb.Append(",\"synthetic\":false}");
            if (frames != null && frames.Count > 0)
            {
                sb.Append(",\"stacktrace\":{\"type\":\"raw\",\"frames\":[");
                for (int i = 0; i < frames.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    StackFrameInfo f = frames[i];
                    sb.Append("{\"platform\":\"custom\",\"lang\":\"csharp\",\"function\":");
                    AppendJsonString(sb, f.Function);
                    if (!string.IsNullOrEmpty(f.Filename))
                        AppendStringProp(sb, "filename", f.Filename, true);
                    if (f.LineNo > 0)
                    {
                        sb.Append(",\"lineno\":");
                        sb.Append(f.LineNo.ToString(CultureInfo.InvariantCulture));
                    }
                    sb.Append(",\"in_app\":");
                    sb.Append(f.InApp ? "true" : "false");
                    sb.Append('}');
                }
                sb.Append("]}");
            }
            sb.Append("}]}}");
            return sb.ToString();
        }

        internal static string BuildSessionEndPropertiesJson(double durationSec, bool endedCleanly, int droppedEvents, MetricSample[] metrics)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append('{');
            double safeDuration = (double.IsNaN(durationSec) || double.IsInfinity(durationSec) || durationSec < 0) ? 0.0 : Math.Round(durationSec, 1);
            sb.Append("\"duration_sec\":");
            sb.Append(safeDuration.ToString("0.0", CultureInfo.InvariantCulture));
            sb.Append(",\"ended_cleanly\":");
            sb.Append(endedCleanly ? "true" : "false");
            sb.Append(",\"dropped_events\":");
            sb.Append(droppedEvents.ToString(CultureInfo.InvariantCulture));

            if (metrics != null && metrics.Length > 0)
            {
                sb.Append(",\"metrics\":{");
                int written = 0;
                for (int i = 0; i < metrics.Length; i++)
                {
                    MetricSample m = metrics[i];
                    if (m == null || string.IsNullOrWhiteSpace(m.key)) continue;
                    if (written > 0) sb.Append(',');
                    written++;
                    AppendJsonString(sb, m.key);
                    sb.Append(":{\"count\":");
                    sb.Append(m.count.ToString(CultureInfo.InvariantCulture));
                    if (!double.IsNaN(m.sum) && !double.IsInfinity(m.sum) && m.sum != 0.0)
                    {
                        sb.Append(",\"sum\":");
                        sb.Append(Math.Round(m.sum, 4).ToString("G15", CultureInfo.InvariantCulture));
                        if (m.count > 0)
                        {
                            sb.Append(",\"avg\":");
                            sb.Append(Math.Round(m.sum / m.count, 4).ToString("G15", CultureInfo.InvariantCulture));
                        }
                    }
                    sb.Append('}');
                }
                sb.Append('}');
            }
            sb.Append('}');
            return sb.ToString();
        }

        internal static string ScrubPiiPaths(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            string scrubbed = WindowsUserPathRegex.Replace(text, "$1<redacted>");
            scrubbed = UnixUserPathRegex.Replace(scrubbed, "$1<redacted>");
            return scrubbed;
        }

        internal readonly struct StackFrameInfo
        {
            public readonly string Function;
            public readonly string Filename;
            public readonly int LineNo;
            public readonly bool InApp;

            public StackFrameInfo(string function, string filename, int lineNo, bool inApp)
            {
                Function = function;
                Filename = filename;
                LineNo = lineNo;
                InApp = inApp;
            }
        }

        internal static List<StackFrameInfo> ParseStackFrames(string stackTrace)
        {
            List<StackFrameInfo> frames = new List<StackFrameInfo>();
            if (string.IsNullOrWhiteSpace(stackTrace))
                return frames;

            string[] lines = stackTrace.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length && frames.Count < MaxStackFrames; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;

                Match m = UnityFrameAtRegex.Match(line);
                if (!m.Success) m = DotNetFrameInRegex.Match(line);
                if (m.Success)
                {
                    string func = m.Groups["func"].Value.Trim();
                    string file = m.Groups["file"].Value.Trim();
                    int.TryParse(m.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lineNo);
                    bool inApp = !func.StartsWith("UnityEngine.", StringComparison.Ordinal)
                        && !func.StartsWith("System.", StringComparison.Ordinal);
                    frames.Add(new StackFrameInfo(func, file, lineNo, inApp));
                }
                else
                {
                    bool inApp = !line.StartsWith("UnityEngine.", StringComparison.Ordinal)
                        && !line.StartsWith("System.", StringComparison.Ordinal);
                    frames.Add(new StackFrameInfo(Truncate(line, 200), string.Empty, 0, inApp));
                }
            }
            return frames;
        }

        private static void AppendCustomProperties(StringBuilder sb, string customJson)
        {
            if (string.IsNullOrWhiteSpace(customJson))
                return;

            string trimmed = customJson.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '{' && trimmed[trimmed.Length - 1] == '}' && IsBalancedJsonObject(trimmed))
            {
                string inner = trimmed.Substring(1, trimmed.Length - 2).Trim();
                if (inner.Length > 0)
                {
                    sb.Append(',');
                    sb.Append(inner);
                }
                return;
            }

            AppendStringProp(sb, "payload", Truncate(ScrubPiiPaths(trimmed), MaxMessageChars), true);
        }

        private static bool IsBalancedJsonObject(string json)
        {
            int depth = 0;
            bool inString = false;
            bool escaped = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') { inString = false; }
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth < 0) return false;
                    if (depth == 0 && i != json.Length - 1) return false;
                }
            }
            return !inString && depth == 0;
        }

        private static void AppendStringProp(StringBuilder sb, string key, string value, bool leadingComma)
        {
            if (leadingComma) sb.Append(',');
            AppendJsonString(sb, key);
            sb.Append(':');
            AppendJsonString(sb, value ?? string.Empty);
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                            {
                                sb.Append("\\u");
                                sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                sb.Append(c);
                            }
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        private static string Truncate(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
                return value ?? string.Empty;
            return value.Substring(0, maxChars);
        }
    }
}
