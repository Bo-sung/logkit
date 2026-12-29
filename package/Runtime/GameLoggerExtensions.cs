using System;
using System.Diagnostics;
using System.Threading;

namespace LogKit
{
    public enum TelemetryBackend
    {
        LogKit = 0,
        PostHog = 1,
        Disabled = 2,
        Local = 3,
        Gcp = 4
    }

    public struct LogKitStatusSnapshot
    {
        public bool isInitialized;
        public string sessionId;
        public string serverUrl;
        public string configSource;
        public bool hasApiKey;
        public bool uploadEnabled;
        public int queuedEntries;
        public int sentParts;
        public int lastHttpStatusCode;
        public string lastUploadStatus;
        public string lastError;
        public string lastUploadUtc;
        public string logDirectory;
        public string activeBackend;
    }

    public struct MeasureScopeToken : IDisposable
    {
        // 구조체 복사본도 같은 타이머를 한 번만 기록한다.
        private sealed class Timing
        {
            internal readonly long Start = Stopwatch.GetTimestamp();
            internal int Disposed;
        }

        private readonly Timing _timing;
        private readonly string _key;
        private readonly bool _milliseconds;

        internal MeasureScopeToken(string key, bool milliseconds)
        {
            _key = key;
            _milliseconds = milliseconds;
            _timing = new Timing();
        }

        public void Dispose()
        {
            if (_timing == null || Interlocked.Exchange(ref _timing.Disposed, 1) != 0)
                return;
            double seconds = (Stopwatch.GetTimestamp() - _timing.Start) / (double)Stopwatch.Frequency;
            GameLogger.Measure(_key, _milliseconds ? seconds * 1000.0 : seconds);
        }
    }

    public readonly struct CategoryLogger
    {
        public string Category { get; }
        public CategoryLogger(string category) => Category = category;
        public void Info(string message) => GameLogger.Info(Category, message);
        public void Info(string message, object data) => GameLogger.Info(Category, message, data);
        public void Warn(string message) => GameLogger.Warn(Category, message);
        public void Warn(string message, object data) => GameLogger.Warn(Category, message, data);
        public void Error(string message) => GameLogger.Error(Category, message);
        public void Error(string message, object data) => GameLogger.Error(Category, message, data);
        public void Data(string level, string message, object data) => GameLogger.Data(level, Category, message, data);
    }
}
