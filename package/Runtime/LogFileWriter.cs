using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

using UnityEngine;

namespace LogKit
{

    /// <summary>
    /// 세션 로그를 JSONL 파일로 기록한다. 업로드용 읽기는 SessionFileReader가 맡는다.
    /// 로그 디렉터리와 세션 ID를 사용하며, 파일 생성·추가·지표 파일 기록·pending 및 corrupt 전환을 담당한다.
    /// </summary>
    public class LogFileWriter : IDisposable
    {
        private const string FILE_EXTENSION = ".jsonl";
        /// <summary>구버전이 전송 실패 파일에 붙이던 접미사. 남은 파일을 계속 재전송하려고 인식만 한다.</summary>
        public const string PENDING_SUFFIX = ".pending";
        private const string CORRUPT_SUFFIX = ".corrupt";
        private const string METRICS_SUFFIX = ".metrics.json";
        private const string PROGRESS_SUFFIX = ".progress.json";
        private const string SUMMARY_SUFFIX = ".summary.json";
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _filePath;
        private FileStream _sessionLock;
        private readonly object _writeLock = new object();

        public string CurrentFilePath => _filePath;

        /// <summary>현재 세션의 지표 파일 전체 경로.</summary>
        public string MetricsFilePath => GetMetricsPathFor(_filePath);

        /// <summary>현재 세션의 로컬 요약 리포트 파일 전체 경로.</summary>
        public string SummaryFilePath => GetSummaryPathFor(_filePath);

        /// <summary>
        /// 작성기를 준비한다.
        /// 로그 디렉터리와 세션 ID를 사용하며, 세션 파일의 전체 경로를 결정한다.
        /// </summary>
        public LogFileWriter(string logDirectory, string sessionId)
        {
            _filePath = GetSessionFilePath(logDirectory, sessionId);
            _sessionLock = TryAcquireSessionLock(_filePath);
        }

        internal static FileStream TryAcquireSessionLock(string filePath)
        {
            try
            {
                string lockPath = GetBasePath(filePath) + ".lock";
                string directory = Path.GetDirectoryName(lockPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static bool IsSessionLocked(string logFilePath)
        {
            string lockPath = GetBasePath(logFilePath) + ".lock";
            try
            {
                using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        internal static void ReleaseSessionLock(FileStream handle)
        {
            if (handle == null) return;
            string path = handle.Name;
            // Unix에서는 점유한 파일을 먼저 unlink해 다음 점유자의 잠금 파일을 지우는 경합을 막는다.
            // Windows에서는 FileShare.None 핸들을 닫은 뒤에 삭제해야 한다.
            try
            {
                if (Path.DirectorySeparatorChar == '/')
                    TryDeleteFile(path);
            }
            finally
            {
                handle.Dispose();
            }
            if (Path.DirectorySeparatorChar != '/')
                TryDeleteFile(path);
        }

        public void ReleaseLock()
        {
            lock (_writeLock)
            {
                ReleaseSessionLock(_sessionLock);
                _sessionLock = null;
            }
        }

        public void Dispose() => ReleaseLock();

        /// <summary>세션 ID에 대응하는 세션 로그 파일 경로를 돌려준다.</summary>
        public static string GetSessionFilePath(string logDirectory, string sessionId)
        {
            return Path.Combine(logDirectory, sessionId + FILE_EXTENSION);
        }

        /// <summary>
        /// 세션 파일을 생성하고 첫 줄에 헤더를 기록한다.
        /// header를 사용하며, 같은 경로의 기존 파일이 있으면 덮어쓴다.
        /// </summary>
        public void WriteSession(LogSessionHeader header)
        {
            string line = JsonUtility.ToJson(header);
            lock (_writeLock)
            {
                File.WriteAllText(_filePath, line + Environment.NewLine, Utf8NoBom);
            }
        }

        /// <summary>
        /// 로그 항목들을 파일 끝에 한 줄씩 추가한다.
        /// entries를 사용하며, 배치마다 열고 닫아 크래시 시에도 기록분이 보존되게 한다.
        /// </summary>
        public void AppendEntries(List<LogEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return;

            StringBuilder builder = new StringBuilder();
            foreach (LogEntry entry in entries)
                builder.AppendLine(JsonUtility.ToJson(entry));

            lock (_writeLock)
            {
                File.AppendAllText(_filePath, builder.ToString(), Utf8NoBom);
            }
        }

        /// <summary>
        /// 세션 지표 스냄샷을 지표 파일로 교체 기록한다.
        /// metrics를 사용하며, 비어 있으면 아무것도 하지 않는다.
        /// 전송 스레드가 같은 파일을 읽는 중이어도 충돌하지 않도록 임시 파일에 쓴 뒤 교체한다.
        /// </summary>
        public void WriteMetrics(MetricSample[] metrics)
        {
            if (metrics == null || metrics.Length == 0)
                return;

            MetricSnapshot snapshot = new MetricSnapshot { metrics = metrics };
            lock (_writeLock)
            {
                string metricsPath = MetricsFilePath;
                string tempPath = metricsPath + ".tmp";
                try
                {
                    File.WriteAllText(tempPath, JsonUtility.ToJson(snapshot), Utf8NoBom);
                    if (File.Exists(metricsPath))
                        File.Replace(tempPath, metricsPath, null);
                    else
                        File.Move(tempPath, metricsPath);
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
            }
        }

        /// <summary>로컬 전용 세션 요약 리포트({sessionId}.summary.json)를 원자적으로 기록한다.</summary>
        public void WriteSummaryJson(string summaryJson)
        {
            if (string.IsNullOrEmpty(summaryJson))
                return;

            lock (_writeLock)
            {
                string summaryPath = SummaryFilePath;
                string tempPath = summaryPath + ".tmp";
                try
                {
                    string directory = Path.GetDirectoryName(summaryPath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);
                    File.WriteAllText(tempPath, summaryJson, Utf8NoBom);
                    if (File.Exists(summaryPath))
                        File.Replace(tempPath, summaryPath, null);
                    else
                        File.Move(tempPath, summaryPath);
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
            }
        }

        /// <summary>
        /// 세션 헤더에 localOnly=true가 표시되어 있는지 확인한다.
        /// 로컬 전용 모드에서 생성된 세션은 추후 LogKit 모드로 전환해도 자동 업로드에서 제외된다.
        /// </summary>
        public static bool IsLocalOnlySession(string logFilePath)
        {
            return SessionFileReader.TryReadHeader(logFilePath, out LogSessionHeader header, out _)
                && header != null
                && header.localOnly;
        }

        /// <summary>
        /// 업로드 대상이 될 수 있는 파일 경로 목록을 반환한다.
        /// 로그 디렉터리와 현재 세션 ID를 사용하며, 현재 세션 파일·잠긴 세션·로컬 전용 세션(localOnly=true)을 제외한다.
        /// </summary>
        public static List<string> GetUploadableFilePaths(string logDirectory, string currentSessionId)
        {
            List<string> paths = new List<string>();
            if (!Directory.Exists(logDirectory))
                return paths;

            string currentFileName = currentSessionId + FILE_EXTENSION;
            foreach (string path in Directory.GetFiles(logDirectory, "*" + FILE_EXTENSION))
            {
                if (Path.GetFileName(path) == currentFileName || IsSessionLocked(path) || IsLocalOnlySession(path))
                    continue;
                paths.Add(path);
            }

            foreach (string path in Directory.GetFiles(logDirectory, "*" + FILE_EXTENSION + PENDING_SUFFIX))
                if (Path.GetFileName(path) != currentFileName + PENDING_SUFFIX && !IsSessionLocked(path) && !IsLocalOnlySession(path))
                    paths.Add(path);

            return paths;
        }

        /// <summary>로그 파일 경로에 대응하는 로컬 요약 리포트 파일 경로를 돌려준다.</summary>
        public static string GetSummaryPathFor(string logFilePath)
        {
            return GetBasePath(logFilePath) + SUMMARY_SUFFIX;
        }

        /// <summary>
        /// 로그 파일 경로에 대응하는 지표 파일 경로를 돌려준다.
        /// 로그 파일 경로(pending 이름도 허용)를 입력으로 사용하며 지표 파일 경로를 반환한다.
        /// </summary>
        public static string GetMetricsPathFor(string logFilePath)
        {
            return GetBasePath(logFilePath) + METRICS_SUFFIX;
        }

        /// <summary>
        /// 로그 파일 경로에 대응하는 전송 진행 파일 경로를 돌려준다.
        /// 로그 파일 경로(pending 이름도 허용)를 입력으로 사용한다.
        /// </summary>
        public static string GetProgressPathFor(string logFilePath)
        {
            return GetBasePath(logFilePath) + PROGRESS_SUFFIX;
        }

        /// <summary>로그 파일 경로에서 pending·확장자 접미사를 떼어 세션 기준 경로를 만든다.</summary>
        private static string GetBasePath(string logFilePath)
        {
            string basePath = logFilePath;
            if (basePath.EndsWith(PENDING_SUFFIX, StringComparison.Ordinal))
                basePath = basePath.Substring(0, basePath.Length - PENDING_SUFFIX.Length);
            if (basePath.EndsWith(FILE_EXTENSION, StringComparison.Ordinal))
                basePath = basePath.Substring(0, basePath.Length - FILE_EXTENSION.Length);
            return basePath;
        }

        /// <summary>
        /// 지표 파일을 읽어 샘플 배열로 돌려준다.
        /// 지표 파일 경로를 입력으로 사용하며, 파일이 없거나 파싱에 실패하면 false와 빈 배열을 반환한다.
        /// </summary>
        public static bool TryReadMetrics(string metricsFilePath, out MetricSample[] metrics)
        {
            metrics = new MetricSample[0];
            try
            {
                if (!File.Exists(metricsFilePath))
                    return false;

                // 기록 스레드의 교체 쓰기를 막지 않도록 공유 모드로 연다.
                string json;
                using (FileStream stream = new FileStream(metricsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    json = reader.ReadToEnd();

                MetricSnapshot snapshot = JsonUtility.FromJson<MetricSnapshot>(json);
                if (snapshot?.metrics == null)
                    return false;

                metrics = snapshot.metrics;
                return true;
            }
            catch
            {
                metrics = new MetricSample[0];
                return false;
            }
        }

        /// <summary>
        /// 읽기에 실패해 재시도해도 의미 없는 파일을 corrupt 이름으로 격리한다.
        /// 파일 경로를 사용하며, 재전송 목록에서 제외되게 한다.
        /// </summary>
        public static void MarkCorrupt(string filePath)
        {
            RenameFile(filePath, CORRUPT_SUFFIX);
        }

        /// <summary>
        /// 보존 기간이 지난 세션·pending·지표·진행 파일을 삭제한다. 그동안 한 번도 전송에 성공하지 못한 세션은 버려진다.
        /// 로그 디렉터리와 보존 일수를 사용하며, 기준이 지난 파일만 제거한다.
        /// </summary>
        public static void PruneExpiredFiles(string logDirectory, int retentionDays)
        {
            if (!Directory.Exists(logDirectory) || retentionDays <= 0)
                return;

            DateTime threshold = DateTime.UtcNow.AddDays(-retentionDays);
            string[] searchPatterns =
            {
                "*" + FILE_EXTENSION,
                "*" + FILE_EXTENSION + PENDING_SUFFIX,
                "*" + METRICS_SUFFIX,
                "*" + PROGRESS_SUFFIX,
                "*" + METRICS_SUFFIX + PENDING_SUFFIX,
                "*.corrupt",
                "*.tmp",
                "*.lock",
            };
            foreach (string searchPattern in searchPatterns)
            {
                foreach (string path in Directory.GetFiles(logDirectory, searchPattern))
                {
                    if (File.GetLastWriteTimeUtc(path) >= threshold || IsSessionLocked(GetSessionPathForArtifact(path)))
                        continue;
                    TryDeleteFile(path);
                }
            }
        }

        /// <summary>
        /// 로컬 전용 로그 폴더의 보관 기간(일)과 최대 누적 용량(바이트)을 적용해 오래된 세션부터 자동 정리한다.
        /// 현재 기록 중인 세션과 다른 프로세스가 잠근 세션은 보호하며, 비정상 종료로 남은 잠금/임시 파일(.lock/.tmp)만
        /// 안전하게 회수해 기존 크래시 로그 본문(.jsonl/.metrics.json)은 보존한다.
        /// 디스크·권한 오류가 발생해도 예외를 밖으로 던지지 않는다.
        /// </summary>
        public static int PruneLocalLogs(string logDirectory, string currentSessionId, int retentionDays, long maxTotalBytes)
        {
            return PruneLocalLogs(logDirectory, currentSessionId, retentionDays, maxTotalBytes, DateTime.UtcNow);
        }

        internal static int PruneLocalLogs(string logDirectory, string currentSessionId, int retentionDays, long maxTotalBytes, DateTime utcNow)
        {
            int deletedFiles = 0;
            try
            {
                if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
                    return 0;

                string currentBase = string.IsNullOrEmpty(currentSessionId)
                    ? string.Empty
                    : Path.Combine(logDirectory, currentSessionId);

                string[] allFiles = Directory.GetFiles(logDirectory);
                if (allFiles.Length == 0)
                    return 0;

                // 1) 비정상 종료 후 남은 미잠금 .lock / .tmp 잔여 파일만 먼저 정리(로그 본문은 보존).
                foreach (string path in allFiles)
                {
                    if (!path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
                        && !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string sessionBase = GetSessionPathForArtifact(path);
                    if (IsSamePath(sessionBase, currentBase) || IsSessionLocked(sessionBase))
                        continue;

                    if (TryDeleteFileConfirmed(path))
                        deletedFiles++;
                }

                // 2) 남은 파일을 세션 단위로 묶는다.
                Dictionary<string, SessionGroup> groups = new Dictionary<string, SessionGroup>(StringComparer.OrdinalIgnoreCase);
                long totalBytes = 0;
                foreach (string path in Directory.GetFiles(logDirectory))
                {
                    long fileSize = SafeFileLength(path);
                    totalBytes += fileSize;

                    string sessionBase = GetSessionPathForArtifact(path);
                    if (!groups.TryGetValue(sessionBase, out SessionGroup group))
                    {
                        group = new SessionGroup
                        {
                            SessionBase = sessionBase,
                            Protected = IsSamePath(sessionBase, currentBase) || IsSessionLocked(sessionBase),
                            LastWriteUtc = DateTime.MinValue
                        };
                        groups[sessionBase] = group;
                    }

                    group.Files.Add(path);
                    group.TotalBytes += fileSize;
                    DateTime mtime = SafeLastWriteTimeUtc(path);
                    if (mtime > group.LastWriteUtc)
                        group.LastWriteUtc = mtime;
                }

                // 3) 보관 기간 초과 세션부터 삭제.
                if (retentionDays > 0)
                {
                    DateTime threshold = utcNow.AddDays(-retentionDays);
                    foreach (SessionGroup group in groups.Values)
                    {
                        if (group.Protected || group.Deleted || group.LastWriteUtc >= threshold)
                            continue;
                        deletedFiles += DeleteSessionGroup(group, ref totalBytes);
                    }
                }

                // 4) 총 누적 용량 초과 시 오래된 미보호 세션부터 삭제.
                if (maxTotalBytes > 0 && totalBytes > maxTotalBytes)
                {
                    List<SessionGroup> candidates = new List<SessionGroup>();
                    foreach (SessionGroup group in groups.Values)
                    {
                        if (!group.Protected && !group.Deleted)
                            candidates.Add(group);
                    }
                    candidates.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));

                    for (int i = 0; i < candidates.Count && totalBytes > maxTotalBytes; i++)
                    {
                        deletedFiles += DeleteSessionGroup(candidates[i], ref totalBytes);
                    }
                }
            }
            catch
            {
                // 디스크 접근·권한 오류로 게임 진행을 방해하지 않는다.
            }
            return deletedFiles;
        }

        /// <summary>
        /// 최근 세션의 로컬 로그(.jsonl·.metrics.json·.summary.json)를 단일 ZIP 파일로 묶어 사용자 제보용으로 내보낸다.
        /// 공유 읽기 모드로 열어 현재 기록 중인 세션도 안전하게 포함하며, 외부 전송은 수행하지 않는다.
        /// </summary>
        public static string ExportSessionLogsZip(string logDirectory, string destinationZipPath, int maxRecentSessions = 5)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory) || string.IsNullOrWhiteSpace(destinationZipPath))
                    return string.Empty;

                Dictionary<string, SessionGroup> groups = new Dictionary<string, SessionGroup>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.GetFiles(logDirectory))
                {
                    if (!IsExportableLogArtifact(path))
                        continue;

                    string sessionBase = GetSessionPathForArtifact(path);
                    if (!groups.TryGetValue(sessionBase, out SessionGroup group))
                    {
                        group = new SessionGroup { SessionBase = sessionBase, LastWriteUtc = DateTime.MinValue };
                        groups[sessionBase] = group;
                    }
                    group.Files.Add(path);
                    DateTime mtime = SafeLastWriteTimeUtc(path);
                    if (mtime > group.LastWriteUtc)
                        group.LastWriteUtc = mtime;
                }

                if (groups.Count == 0)
                    return string.Empty;

                List<SessionGroup> ordered = new List<SessionGroup>(groups.Values);
                ordered.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));
                int takeCount = maxRecentSessions > 0 ? Math.Min(maxRecentSessions, ordered.Count) : ordered.Count;

                string destDir = Path.GetDirectoryName(destinationZipPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                string tempZip = destinationZipPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    int addedEntries = 0;
                    using (FileStream zipStream = new FileStream(tempZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                    using (ZipArchive archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
                    {
                        for (int i = 0; i < takeCount; i++)
                        {
                            SessionGroup group = ordered[i];
                            group.Files.Sort(StringComparer.OrdinalIgnoreCase);
                            foreach (string filePath in group.Files)
                            {
                                try
                                {
                                    using (FileStream source = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                                    {
                                        ZipArchiveEntry entry = archive.CreateEntry(Path.GetFileName(filePath), System.IO.Compression.CompressionLevel.Optimal);
                                        using (Stream entryStream = entry.Open())
                                        {
                                            source.CopyTo(entryStream);
                                        }
                                        addedEntries++;
                                    }
                                }
                                catch
                                {
                                    // 개별 파일 읽기 실패 시 나머지 세션 파일은 계속 포함한다.
                                }
                            }
                        }
                    }

                    if (addedEntries == 0)
                    {
                        TryDeleteFile(tempZip);
                        return string.Empty;
                    }

                    if (File.Exists(destinationZipPath))
                        File.Replace(tempZip, destinationZipPath, null);
                    else
                        File.Move(tempZip, destinationZipPath);

                    return destinationZipPath;
                }
                catch
                {
                    TryDeleteFile(tempZip);
                    return string.Empty;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private sealed class SessionGroup
        {
            public string SessionBase;
            public bool Protected;
            public bool Deleted;
            public DateTime LastWriteUtc;
            public long TotalBytes;
            public readonly List<string> Files = new List<string>();
        }

        private static int DeleteSessionGroup(SessionGroup group, ref long totalBytes)
        {
            int count = 0;
            group.Deleted = true;
            foreach (string file in group.Files)
            {
                long size = SafeFileLength(file);
                if (TryDeleteFileConfirmed(file))
                {
                    count++;
                    totalBytes = Math.Max(0, totalBytes - size);
                }
            }
            return count;
        }

        private static bool IsExportableLogArtifact(string path)
        {
            return path.EndsWith(FILE_EXTENSION, StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(METRICS_SUFFIX, StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(SUMMARY_SUFFIX, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static long SafeFileLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        private static DateTime SafeLastWriteTimeUtc(string path)
        {
            try { return File.GetLastWriteTimeUtc(path); }
            catch { return DateTime.UtcNow; }
        }

        private static bool TryDeleteFileConfirmed(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                    return false;
                File.Delete(filePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string GetSessionPathForArtifact(string path)
        {
            string[] suffixes = { ".tmp", CORRUPT_SUFFIX, PENDING_SUFFIX, METRICS_SUFFIX, PROGRESS_SUFFIX, SUMMARY_SUFFIX, ".lock", FILE_EXTENSION };
            bool stripped = true;
            while (stripped)
            {
                stripped = false;
                for (int i = 0; i < suffixes.Length; i++)
                {
                    if (path.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase))
                    {
                        path = path.Substring(0, path.Length - suffixes[i].Length);
                        stripped = true;
                        break;
                    }
                }
            }
            return path;
        }

        /// <summary>
        /// 파일을 삭제한다. 파일 경로를 사용하며, 실패해도 예외를 밖으로 내보내지 않는다.
        /// </summary>
        public static void TryDeleteFile(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
                // 삭제 실패 시 다음 기동에 다시 시도된다.
            }
        }

        /// <summary>
        /// 파일에 상태 접미사를 붙여 이름을 바꾼다.
        /// 파일 경로와 접미사를 사용하며, 같은 이름이 이미 있으면 먼저 지운다.
        /// </summary>
        private static void RenameFile(string filePath, string suffix)
        {
            try
            {
                string renamedPath = filePath + suffix;
                if (File.Exists(renamedPath))
                    File.Delete(renamedPath);
                if (File.Exists(filePath))
                    File.Move(filePath, renamedPath);
            }
            catch
            {
                // 이름 바꾸기 실패 시 원본이 남아 다음 기동에 다시 시도된다.
            }
        }
    }
}
