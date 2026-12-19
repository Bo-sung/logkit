using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Profiling;
using UnityEngine;

namespace LogKit
{
    /// <summary>
    /// 최소/권장 시스템 사양 판단과 오류 분석을 위한 실행 환경 스냅샷 및 구간별 성능 집계기.
    /// 기기명·기기 고유 ID·사용자명·IP 등 개인 식별 정보는 수집하지 않으며,
    /// 실측할 수 없는 지표(미지원 플랫폼의 GPU 메모리·릴리스 빌드의 프레임별 GC 할당량 등)는
    /// 임의 값으로 채우지 않고 unavailable 목록에 기록한다.
    /// </summary>
    internal static class LogKitDiagnostics
    {
        internal sealed class EnvironmentSnapshot
        {
            public string os = string.Empty;
            public string cpuModel = string.Empty;
            public int logicalProcessors;
            public string gpuModel = string.Empty;
            public int systemRamMb;
            public int vramMb;
            public string graphicsApi = string.Empty;
            public string graphicsApiVersion = string.Empty;
            public int resolutionWidth;
            public int resolutionHeight;
            public double refreshRateHz;
            public string fullScreenMode = string.Empty;
            public int qualityLevel = -1;
            public string qualityName = string.Empty;
            public int vSyncCount = -1;
            public int targetFrameRate;
            public string appVersion = string.Empty;
            public string buildGuid = string.Empty;
            public string unityVersion = string.Empty;
            public string platform = string.Empty;
            public bool isDevelopmentBuild;

            internal string ToCompactJson()
            {
                StringBuilder sb = new StringBuilder(512);
                AppendJsonObject(sb, indented: false, indent: 0);
                return sb.ToString();
            }

            internal void AppendJsonObject(StringBuilder sb, bool indented, int indent)
            {
                int childIndent = indent + 2;
                bool first = true;
                sb.Append('{');
                AppendIfNonEmpty(sb, ref first, "os", os, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "cpuModel", cpuModel, indented, childIndent);
                if (logicalProcessors > 0) AppendInt(sb, ref first, "logicalProcessors", logicalProcessors, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "gpuModel", gpuModel, indented, childIndent);
                if (systemRamMb > 0) AppendInt(sb, ref first, "systemRamMb", systemRamMb, indented, childIndent);
                if (vramMb > 0) AppendInt(sb, ref first, "vramMb", vramMb, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "graphicsApi", graphicsApi, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "graphicsApiVersion", graphicsApiVersion, indented, childIndent);
                if (resolutionWidth > 0) AppendInt(sb, ref first, "resolutionWidth", resolutionWidth, indented, childIndent);
                if (resolutionHeight > 0) AppendInt(sb, ref first, "resolutionHeight", resolutionHeight, indented, childIndent);
                if (refreshRateHz > 0.0) AppendDouble(sb, ref first, "refreshRateHz", refreshRateHz, 2, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "fullScreenMode", fullScreenMode, indented, childIndent);
                if (qualityLevel >= 0) AppendInt(sb, ref first, "qualityLevel", qualityLevel, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "qualityName", qualityName, indented, childIndent);
                if (vSyncCount >= 0) AppendInt(sb, ref first, "vSyncCount", vSyncCount, indented, childIndent);
                AppendInt(sb, ref first, "targetFrameRate", targetFrameRate, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "appVersion", appVersion, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "buildGuid", buildGuid, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "unityVersion", unityVersion, indented, childIndent);
                AppendIfNonEmpty(sb, ref first, "platform", platform, indented, childIndent);
                AppendBool(sb, ref first, "isDevelopmentBuild", isDevelopmentBuild, indented, childIndent);
                if (indented && !first)
                {
                    sb.Append('\n');
                    AppendSpaces(sb, indent);
                }
                sb.Append('}');
            }
        }

        /// <summary>메인 스레드에서 1회 실행 환경 정보를 수집한다. 개인 식별 정보(deviceName·deviceUniqueIdentifier 등)는 제외한다.</summary>
        internal static EnvironmentSnapshot CollectEnvironmentSnapshot()
        {
            EnvironmentSnapshot env = new EnvironmentSnapshot();
            try { env.os = (SystemInfo.operatingSystem ?? string.Empty).Trim(); } catch { }
            try { env.cpuModel = (SystemInfo.processorType ?? string.Empty).Trim(); } catch { }
            try { env.logicalProcessors = SystemInfo.processorCount; } catch { }
            try { env.gpuModel = (SystemInfo.graphicsDeviceName ?? string.Empty).Trim(); } catch { }
            try { env.systemRamMb = SystemInfo.systemMemorySize; } catch { }
            try { env.vramMb = SystemInfo.graphicsMemorySize; } catch { }
            try { env.graphicsApi = SystemInfo.graphicsDeviceType.ToString(); } catch { }
            try { env.graphicsApiVersion = (SystemInfo.graphicsDeviceVersion ?? string.Empty).Trim(); } catch { }
            try { env.resolutionWidth = Screen.width; } catch { }
            try { env.resolutionHeight = Screen.height; } catch { }
            try
            {
                double hz = Screen.currentResolution.refreshRateRatio.value;
                if (!double.IsNaN(hz) && !double.IsInfinity(hz) && hz > 0.0)
                    env.refreshRateHz = Math.Round(hz, 2);
            }
            catch { }
            try { env.fullScreenMode = Screen.fullScreenMode.ToString(); } catch { }
            try
            {
                int q = QualitySettings.GetQualityLevel();
                env.qualityLevel = q;
                string[] names = QualitySettings.names;
                if (names != null && q >= 0 && q < names.Length)
                    env.qualityName = names[q] ?? string.Empty;
            }
            catch { }
            try { env.vSyncCount = QualitySettings.vSyncCount; } catch { }
            try { env.targetFrameRate = Application.targetFrameRate; } catch { }
            try { env.appVersion = Application.version ?? string.Empty; } catch { }
            try { env.buildGuid = Application.buildGUID ?? string.Empty; } catch { }
            try { env.unityVersion = Application.unityVersion ?? string.Empty; } catch { }
            try { env.platform = Application.platform.ToString(); } catch { }
            try { env.isDevelopmentBuild = UnityEngine.Debug.isDebugBuild; } catch { }
            return env;
        }

        /// <summary>
        /// 고정 크기 버퍼와 히스토그램을 사용해 매 프레임 0 바이트 할당으로 프레임 시간과 메모리·GC 지표를 집계한다.
        /// 구간(기본 10초)마다 요약 JSON 1건을 생성하며, 세션 종료 시 전체 세션 요약을 제공한다.
        /// </summary>
        internal sealed class PerformanceSampler : IDisposable
        {
            private const int MaxWindowSamples = 4096;
            // 0..499: 0~50ms (0.1ms 단위), 500..699: 50~250ms (1ms 단위), 700..774: 250~1000ms (10ms 단위), 775: >1000ms
            private const int FineBuckets = 500;
            private const int MidBuckets = 200;
            private const int CoarseBuckets = 75;
            private const int TotalBuckets = FineBuckets + MidBuckets + CoarseBuckets + 1;

            private readonly float _intervalSeconds;
            private readonly float[] _windowSamplesMs = new float[MaxWindowSamples];
            private readonly float[] _sortScratchMs = new float[MaxWindowSamples];
            private readonly int[] _sessionHistogram = new int[TotalBuckets];
            private readonly StringBuilder _jsonBuilder = new StringBuilder(512);
            private readonly List<string> _unavailableScratch = new List<string>(4);

            private ProfilerRecorder _sysMemRecorder;
            private ProfilerRecorder _totalMemRecorder;
            private ProfilerRecorder _gfxMemRecorder;
            private ProfilerRecorder _gcAllocRecorder;
            private Process _currentProcess;
            private int _disposed;

            // 구간 누적
            private float _windowElapsedSec;
            private int _windowFrameCount;
            private int _windowSampleCount;
            private double _windowFrameMsSum;
            private float _windowMaxFrameMs;
            private long _windowGcAllocBytes;
            private int _windowGcAllocSamples;
            private int _lastGcGen0;
            private int _lastGcGen1;
            private int _lastGcGen2;

            // 세션 전체 누적
            private long _sessionFrameCount;
            private double _sessionFrameMsSum;
            private float _sessionMaxFrameMs;
            private double _minWindowLow1pFps = double.MaxValue;
            private int _windowCount;
            private long _sessionGcAllocBytes;
            private long _sessionGcAllocSamples;
            private int _startGcGen0;
            private int _startGcGen1;
            private int _startGcGen2;

            // 메모리 실측값 (0 이하이면 미측정)
            private long _lastProcessMemBytes;
            private long _peakProcessMemBytes;
            private long _lastGpuMemBytes;
            private long _peakGpuMemBytes;
            private long _lastManagedHeapBytes;
            private long _peakManagedHeapBytes;

            private bool _skipNextFrame;

            internal PerformanceSampler(float intervalSeconds)
            {
                _intervalSeconds = Math.Max(1f, intervalSeconds);
                _startGcGen0 = _lastGcGen0 = SafeGcCollectionCount(0);
                _startGcGen1 = _lastGcGen1 = SafeGcCollectionCount(1);
                _startGcGen2 = _lastGcGen2 = SafeGcCollectionCount(2);

                _sysMemRecorder = TryStartRecorder("System Used Memory");
                _totalMemRecorder = TryStartRecorder("Total Used Memory");
                _gfxMemRecorder = TryStartRecorder("Gfx Used Memory");
                _gcAllocRecorder = TryStartRecorder("GC Allocated In Frame");

                try { _currentProcess = Process.GetCurrentProcess(); }
                catch { _currentProcess = null; }
            }

            internal void OnApplicationResumed()
            {
                _skipNextFrame = true;
            }

            /// <summary>매 프레임 호출. 동적 할당 없이 프레임 시간과(지원 환경 시) 프레임 GC 할당량을 누적한다.</summary>
            internal void RecordFrame(float unscaledDeltaTimeSeconds)
            {
                if (_disposed != 0)
                    return;
                if (_skipNextFrame)
                {
                    _skipNextFrame = false;
                    return;
                }
                if (unscaledDeltaTimeSeconds <= 0f || float.IsNaN(unscaledDeltaTimeSeconds) || float.IsInfinity(unscaledDeltaTimeSeconds))
                    return;

                float dtMs = unscaledDeltaTimeSeconds * 1000f;
                _windowElapsedSec += unscaledDeltaTimeSeconds;
                _windowFrameCount++;
                _windowFrameMsSum += dtMs;
                if (dtMs > _windowMaxFrameMs) _windowMaxFrameMs = dtMs;

                if (_windowSampleCount < MaxWindowSamples)
                {
                    _windowSamplesMs[_windowSampleCount++] = dtMs;
                }
                else
                {
                    _windowSamplesMs[_windowFrameCount % MaxWindowSamples] = dtMs;
                }

                _sessionFrameCount++;
                _sessionFrameMsSum += dtMs;
                if (dtMs > _sessionMaxFrameMs) _sessionMaxFrameMs = dtMs;
                _sessionHistogram[BucketFor(dtMs)]++;

                if (_gcAllocRecorder.Valid && _gcAllocRecorder.Count > 0)
                {
                    long allocBytes = _gcAllocRecorder.LastValue;
                    if (allocBytes >= 0)
                    {
                        _windowGcAllocBytes += allocBytes;
                        _windowGcAllocSamples++;
                        _sessionGcAllocBytes += allocBytes;
                        _sessionGcAllocSamples++;
                    }
                }
            }

            /// <summary>설정된 집계 주기가 지나면 구간 통계를 JSON 문자열로 만들고 구간 버퍼를 초기화한다.</summary>
            internal bool TryConsumeWindow(out string windowJson)
            {
                windowJson = null;
                if (_disposed != 0 || _windowElapsedSec < _intervalSeconds || _windowSampleCount <= 0)
                    return false;

                Array.Copy(_windowSamplesMs, 0, _sortScratchMs, 0, _windowSampleCount);
                Array.Sort(_sortScratchMs, 0, _windowSampleCount);

                double avgFps = _windowFrameMsSum > 0.0 ? (_windowFrameCount * 1000.0) / _windowFrameMsSum : 0.0;
                double low1pFps = ComputeLow1PercentFps(_sortScratchMs, _windowSampleCount);
                double p95Ms = Percentile(_sortScratchMs, _windowSampleCount, 0.95);
                double p99Ms = Percentile(_sortScratchMs, _windowSampleCount, 0.99);
                double maxMs = _windowMaxFrameMs;

                if (low1pFps > 0.0 && low1pFps < _minWindowLow1pFps)
                    _minWindowLow1pFps = low1pFps;
                _windowCount++;

                SampleMemoryCounters();

                int gc0Now = SafeGcCollectionCount(0);
                int gc1Now = SafeGcCollectionCount(1);
                int gc2Now = SafeGcCollectionCount(2);
                int gc0Delta = Math.Max(0, gc0Now - _lastGcGen0);
                int gc1Delta = Math.Max(0, gc1Now - _lastGcGen1);
                int gc2Delta = Math.Max(0, gc2Now - _lastGcGen2);
                _lastGcGen0 = gc0Now;
                _lastGcGen1 = gc1Now;
                _lastGcGen2 = gc2Now;

                _unavailableScratch.Clear();
                _jsonBuilder.Clear();
                bool first = true;
                _jsonBuilder.Append('{');
                AppendDouble(_jsonBuilder, ref first, "windowSec", _windowElapsedSec, 2, false, 0);
                AppendInt(_jsonBuilder, ref first, "frames", _windowFrameCount, false, 0);
                AppendDouble(_jsonBuilder, ref first, "avgFps", avgFps, 1, false, 0);
                AppendDouble(_jsonBuilder, ref first, "low1pFps", low1pFps, 1, false, 0);
                AppendDouble(_jsonBuilder, ref first, "p95FrameMs", p95Ms, 2, false, 0);
                AppendDouble(_jsonBuilder, ref first, "p99FrameMs", p99Ms, 2, false, 0);
                AppendDouble(_jsonBuilder, ref first, "maxFrameMs", maxMs, 2, false, 0);

                if (_lastProcessMemBytes > 0)
                {
                    AppendDouble(_jsonBuilder, ref first, "processMemMb", BytesToMb(_lastProcessMemBytes), 1, false, 0);
                    AppendDouble(_jsonBuilder, ref first, "processMemPeakMb", BytesToMb(_peakProcessMemBytes), 1, false, 0);
                }
                else
                {
                    _unavailableScratch.Add("processMemMb");
                }

                if (_lastGpuMemBytes > 0)
                {
                    AppendDouble(_jsonBuilder, ref first, "gpuMemMb", BytesToMb(_lastGpuMemBytes), 1, false, 0);
                    AppendDouble(_jsonBuilder, ref first, "gpuMemPeakMb", BytesToMb(_peakGpuMemBytes), 1, false, 0);
                }
                else
                {
                    _unavailableScratch.Add("gpuMemMb");
                }

                if (_lastManagedHeapBytes > 0)
                    AppendDouble(_jsonBuilder, ref first, "managedHeapMb", BytesToMb(_lastManagedHeapBytes), 1, false, 0);

                if (_windowGcAllocSamples > 0)
                {
                    AppendDouble(_jsonBuilder, ref first, "gcAllocKb", _windowGcAllocBytes / 1024.0, 1, false, 0);
                    AppendDouble(_jsonBuilder, ref first, "gcAllocAvgFrameKb", (_windowGcAllocBytes / 1024.0) / _windowGcAllocSamples, 2, false, 0);
                }
                else
                {
                    _unavailableScratch.Add("gcAllocKb");
                }

                AppendInt(_jsonBuilder, ref first, "gcGen0", gc0Delta, false, 0);
                AppendInt(_jsonBuilder, ref first, "gcGen1", gc1Delta, false, 0);
                AppendInt(_jsonBuilder, ref first, "gcGen2", gc2Delta, false, 0);

                if (_unavailableScratch.Count > 0)
                    AppendStringArray(_jsonBuilder, ref first, "unavailable", _unavailableScratch, false, 0);

                _jsonBuilder.Append('}');
                windowJson = _jsonBuilder.ToString();

                // 다음 구간 초기화
                _windowElapsedSec = 0f;
                _windowFrameCount = 0;
                _windowSampleCount = 0;
                _windowFrameMsSum = 0.0;
                _windowMaxFrameMs = 0f;
                _windowGcAllocBytes = 0;
                _windowGcAllocSamples = 0;
                return true;
            }

            /// <summary>세션 전체 누적 성능 통계를 JSON 문자열로 만든다(종료 요약 로그·summary.json 공용).</summary>
            internal string BuildSessionPerformanceCompactJson()
            {
                SampleMemoryCounters();
                StringBuilder sb = new StringBuilder(512);
                AppendSessionPerformanceObject(sb, indented: false, indent: 0);
                return sb.ToString();
            }

            internal void AppendSessionPerformanceObject(StringBuilder sb, bool indented, int indent)
            {
                SampleMemoryCounters();
                int childIndent = indent + 2;
                bool first = true;
                List<string> unavailable = new List<string>(4);

                sb.Append('{');
                AppendLong(sb, ref first, "totalFrames", _sessionFrameCount, indented, childIndent);
                AppendInt(sb, ref first, "windowCount", _windowCount, indented, childIndent);

                if (_sessionFrameCount > 0 && _sessionFrameMsSum > 0.0)
                {
                    double avgFps = (_sessionFrameCount * 1000.0) / _sessionFrameMsSum;
                    double sessionLow1pFps = ComputeHistogramLow1PercentFps(_sessionHistogram, _sessionFrameCount);
                    double p95Ms = ComputeHistogramPercentile(_sessionHistogram, _sessionFrameCount, 0.95);
                    double p99Ms = ComputeHistogramPercentile(_sessionHistogram, _sessionFrameCount, 0.99);

                    AppendDouble(sb, ref first, "avgFps", avgFps, 1, indented, childIndent);
                    if (sessionLow1pFps > 0.0)
                        AppendDouble(sb, ref first, "low1pFps", sessionLow1pFps, 1, indented, childIndent);
                    if (_minWindowLow1pFps < double.MaxValue)
                        AppendDouble(sb, ref first, "minWindowLow1pFps", _minWindowLow1pFps, 1, indented, childIndent);
                    AppendDouble(sb, ref first, "p95FrameMs", p95Ms, 2, indented, childIndent);
                    AppendDouble(sb, ref first, "p99FrameMs", p99Ms, 2, indented, childIndent);
                    AppendDouble(sb, ref first, "maxFrameMs", _sessionMaxFrameMs, 2, indented, childIndent);
                }

                if (_peakProcessMemBytes > 0)
                {
                    AppendDouble(sb, ref first, "processMemMb", BytesToMb(_lastProcessMemBytes), 1, indented, childIndent);
                    AppendDouble(sb, ref first, "processMemPeakMb", BytesToMb(_peakProcessMemBytes), 1, indented, childIndent);
                }
                else
                {
                    unavailable.Add("processMemMb");
                }

                if (_peakGpuMemBytes > 0)
                {
                    AppendDouble(sb, ref first, "gpuMemMb", BytesToMb(_lastGpuMemBytes), 1, indented, childIndent);
                    AppendDouble(sb, ref first, "gpuMemPeakMb", BytesToMb(_peakGpuMemBytes), 1, indented, childIndent);
                }
                else
                {
                    unavailable.Add("gpuMemMb");
                }

                if (_peakManagedHeapBytes > 0)
                {
                    AppendDouble(sb, ref first, "managedHeapMb", BytesToMb(_lastManagedHeapBytes), 1, indented, childIndent);
                    AppendDouble(sb, ref first, "managedHeapPeakMb", BytesToMb(_peakManagedHeapBytes), 1, indented, childIndent);
                }

                if (_sessionGcAllocSamples > 0)
                {
                    AppendDouble(sb, ref first, "gcAllocTotalKb", _sessionGcAllocBytes / 1024.0, 1, indented, childIndent);
                    AppendDouble(sb, ref first, "gcAllocAvgFrameKb", (_sessionGcAllocBytes / 1024.0) / _sessionGcAllocSamples, 2, indented, childIndent);
                }
                else
                {
                    unavailable.Add("gcAllocTotalKb");
                }

                AppendInt(sb, ref first, "gcGen0Total", Math.Max(0, SafeGcCollectionCount(0) - _startGcGen0), indented, childIndent);
                AppendInt(sb, ref first, "gcGen1Total", Math.Max(0, SafeGcCollectionCount(1) - _startGcGen1), indented, childIndent);
                AppendInt(sb, ref first, "gcGen2Total", Math.Max(0, SafeGcCollectionCount(2) - _startGcGen2), indented, childIndent);

                if (unavailable.Count > 0)
                    AppendStringArray(sb, ref first, "unavailable", unavailable, indented, childIndent);

                if (indented && !first)
                {
                    sb.Append('\n');
                    AppendSpaces(sb, indent);
                }
                sb.Append('}');
            }

            private void SampleMemoryCounters()
            {
                if (_disposed != 0)
                    return;

                long procBytes = 0;
                long procPeakFromOs = 0;
                if (TryReadNativeProcessMemory(out long osWorkingSet, out long osPeakWorkingSet) && osWorkingSet > 0)
                {
                    procBytes = osWorkingSet;
                    procPeakFromOs = osPeakWorkingSet;
                }
                else if (_sysMemRecorder.Valid && _sysMemRecorder.LastValue > 0)
                {
                    procBytes = _sysMemRecorder.LastValue;
                }
                else if (_totalMemRecorder.Valid && _totalMemRecorder.LastValue > 0)
                {
                    procBytes = _totalMemRecorder.LastValue;
                }
                else
                {
                    procBytes = TryReadWorkingSetBytes();
                }

                if (procBytes > 0)
                {
                    _lastProcessMemBytes = procBytes;
                    if (procBytes > _peakProcessMemBytes) _peakProcessMemBytes = procBytes;
                }
                if (procPeakFromOs > _peakProcessMemBytes)
                    _peakProcessMemBytes = procPeakFromOs;

                if (_gfxMemRecorder.Valid && _gfxMemRecorder.LastValue > 0)
                {
                    long gpuBytes = _gfxMemRecorder.LastValue;
                    _lastGpuMemBytes = gpuBytes;
                    if (gpuBytes > _peakGpuMemBytes) _peakGpuMemBytes = gpuBytes;
                }

                try
                {
                    long managed = GC.GetTotalMemory(false);
                    if (managed > 0)
                    {
                        _lastManagedHeapBytes = managed;
                        if (managed > _peakManagedHeapBytes) _peakManagedHeapBytes = managed;
                    }
                }
                catch { }
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            [StructLayout(LayoutKind.Sequential)]
            private struct ProcessMemoryCounters
            {
                public uint cb;
                public uint PageFaultCount;
                public UIntPtr PeakWorkingSetSize;
                public UIntPtr WorkingSetSize;
                public UIntPtr QuotaPeakPagedPoolUsage;
                public UIntPtr QuotaPagedPoolUsage;
                public UIntPtr QuotaPeakNonPagedPoolUsage;
                public UIntPtr QuotaNonPagedPoolUsage;
                public UIntPtr PagefileUsage;
                public UIntPtr PeakPagefileUsage;
            }

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetCurrentProcess();

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool K32GetProcessMemoryInfo(IntPtr hProcess, out ProcessMemoryCounters counters, uint size);

            private static bool TryReadNativeProcessMemory(out long workingSetBytes, out long peakWorkingSetBytes)
            {
                workingSetBytes = 0;
                peakWorkingSetBytes = 0;
                try
                {
                    ProcessMemoryCounters counters = default;
                    uint size = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters));
                    counters.cb = size;
                    if (!K32GetProcessMemoryInfo(GetCurrentProcess(), out counters, size))
                        return false;
                    workingSetBytes = (long)counters.WorkingSetSize.ToUInt64();
                    peakWorkingSetBytes = (long)counters.PeakWorkingSetSize.ToUInt64();
                    return workingSetBytes > 0;
                }
                catch
                {
                    return false;
                }
            }
#else
            private static bool TryReadNativeProcessMemory(out long workingSetBytes, out long peakWorkingSetBytes)
            {
                workingSetBytes = 0;
                peakWorkingSetBytes = 0;
                return false;
            }
#endif

            private long TryReadWorkingSetBytes()
            {
                try
                {
                    if (_currentProcess == null)
                        _currentProcess = Process.GetCurrentProcess();
                    _currentProcess.Refresh();
                    return _currentProcess.WorkingSet64;
                }
                catch
                {
                    return 0;
                }
            }

            private static ProfilerRecorder TryStartRecorder(string counterName)
            {
                try
                {
                    return ProfilerRecorder.StartNew(ProfilerCategory.Memory, counterName, 1);
                }
                catch
                {
                    return default;
                }
            }

            private static int SafeGcCollectionCount(int generation)
            {
                try { return GC.CollectionCount(generation); }
                catch { return 0; }
            }

            internal static double ComputeLow1PercentFps(float[] sortedAsc, int count)
            {
                if (sortedAsc == null || count <= 0)
                    return 0.0;
                int worstCount = Math.Max(1, (int)Math.Ceiling(count * 0.01));
                int start = Math.Max(0, count - worstCount);
                double sumMs = 0.0;
                for (int i = start; i < count; i++)
                    sumMs += sortedAsc[i];
                double avgWorstMs = sumMs / (count - start);
                return avgWorstMs > 0.0 ? 1000.0 / avgWorstMs : 0.0;
            }

            internal static double Percentile(float[] sortedAsc, int count, double p)
            {
                if (sortedAsc == null || count <= 0)
                    return 0.0;
                int index = (int)Math.Ceiling(p * count) - 1;
                if (index < 0) index = 0;
                if (index >= count) index = count - 1;
                return sortedAsc[index];
            }

            internal static int BucketFor(float dtMs)
            {
                if (dtMs <= 0f) return 0;
                if (dtMs < 50f)
                {
                    int b = (int)(dtMs * 10f);
                    return b < FineBuckets ? b : FineBuckets - 1;
                }
                if (dtMs < 250f)
                {
                    int b = FineBuckets + (int)(dtMs - 50f);
                    return b < FineBuckets + MidBuckets ? b : FineBuckets + MidBuckets - 1;
                }
                if (dtMs < 1000f)
                {
                    int b = FineBuckets + MidBuckets + (int)((dtMs - 250f) / 10f);
                    return b < TotalBuckets - 1 ? b : TotalBuckets - 2;
                }
                return TotalBuckets - 1;
            }

            internal static double BucketMidpointMs(int bucket)
            {
                if (bucket < FineBuckets) return (bucket + 0.5) * 0.1;
                if (bucket < FineBuckets + MidBuckets) return 50.0 + (bucket - FineBuckets) + 0.5;
                if (bucket < TotalBuckets - 1) return 250.0 + (bucket - FineBuckets - MidBuckets) * 10.0 + 5.0;
                return 1000.0;
            }

            internal static double ComputeHistogramPercentile(int[] hist, long total, double p)
            {
                if (hist == null || total <= 0)
                    return 0.0;
                long target = (long)Math.Ceiling(total * p);
                if (target < 1) target = 1;
                long seen = 0;
                for (int i = 0; i < hist.Length; i++)
                {
                    seen += hist[i];
                    if (seen >= target)
                        return BucketMidpointMs(i);
                }
                return BucketMidpointMs(hist.Length - 1);
            }

            internal static double ComputeHistogramLow1PercentFps(int[] hist, long total)
            {
                if (hist == null || total <= 0)
                    return 0.0;
                long needed = Math.Max(1L, (long)Math.Ceiling(total * 0.01));
                long remaining = needed;
                double weightedMs = 0.0;
                for (int i = hist.Length - 1; i >= 0 && remaining > 0; i--)
                {
                    int c = hist[i];
                    if (c <= 0) continue;
                    long take = c < remaining ? c : remaining;
                    weightedMs += take * BucketMidpointMs(i);
                    remaining -= take;
                }
                long taken = needed - remaining;
                if (taken <= 0 || weightedMs <= 0.0)
                    return 0.0;
                return 1000.0 / (weightedMs / taken);
            }

            private static double BytesToMb(long bytes) => bytes / (1024.0 * 1024.0);

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try { if (_sysMemRecorder.Valid) _sysMemRecorder.Dispose(); } catch { }
                try { if (_totalMemRecorder.Valid) _totalMemRecorder.Dispose(); } catch { }
                try { if (_gfxMemRecorder.Valid) _gfxMemRecorder.Dispose(); } catch { }
                try { if (_gcAllocRecorder.Valid) _gcAllocRecorder.Dispose(); } catch { }
                try { _currentProcess?.Dispose(); } catch { }
                _currentProcess = null;
            }
        }

        /// <summary>로컬 전용 세션 요약 리포트({sessionId}.summary.json)를 사람이 읽기 쉬운 JSON으로 생성한다.</summary>
        internal static string BuildLocalSummaryReportJson(
            LogSessionHeader header,
            string endedAtUtc,
            double durationSec,
            bool endedCleanly,
            EnvironmentSnapshot environment,
            PerformanceSampler performance,
            MetricSample[] metrics)
        {
            StringBuilder sb = new StringBuilder(1024);
            bool first = true;
            sb.Append('{');
            AppendInt(sb, ref first, "schemaVersion", 1, true, 2);
            AppendIfNonEmpty(sb, ref first, "sessionId", header?.sessionId ?? string.Empty, true, 2);
            AppendIfNonEmpty(sb, ref first, "startedAtUtc", header?.startedAtUtc ?? string.Empty, true, 2);
            AppendIfNonEmpty(sb, ref first, "endedAtUtc", endedAtUtc ?? string.Empty, true, 2);
            double safeDuration = (double.IsNaN(durationSec) || double.IsInfinity(durationSec) || durationSec < 0.0) ? 0.0 : durationSec;
            AppendDouble(sb, ref first, "durationSec", safeDuration, 1, true, 2);
            AppendBool(sb, ref first, "endedCleanly", endedCleanly, true, 2);
            AppendBool(sb, ref first, "localOnly", header != null && header.localOnly, true, 2);

            if (environment != null)
            {
                AppendKey(sb, ref first, "environment", true, 2);
                environment.AppendJsonObject(sb, indented: true, indent: 2);
            }

            if (performance != null)
            {
                AppendKey(sb, ref first, "performance", true, 2);
                performance.AppendSessionPerformanceObject(sb, indented: true, indent: 2);
            }

            AppendKey(sb, ref first, "metrics", true, 2);
            sb.Append('{');
            if (metrics != null && metrics.Length > 0)
            {
                bool firstMetric = true;
                for (int i = 0; i < metrics.Length; i++)
                {
                    MetricSample sample = metrics[i];
                    if (sample == null || string.IsNullOrWhiteSpace(sample.key))
                        continue;
                    AppendKey(sb, ref firstMetric, sample.key, true, 4);
                    sb.Append("{\"count\":");
                    sb.Append(sample.count.ToString(CultureInfo.InvariantCulture));
                    if (!double.IsNaN(sample.sum) && !double.IsInfinity(sample.sum) && sample.sum != 0.0)
                    {
                        sb.Append(",\"sum\":");
                        sb.Append(Math.Round(sample.sum, 4).ToString("G15", CultureInfo.InvariantCulture));
                        if (sample.count > 0)
                        {
                            sb.Append(",\"avg\":");
                            sb.Append(Math.Round(sample.sum / sample.count, 4).ToString("G15", CultureInfo.InvariantCulture));
                        }
                    }
                    sb.Append('}');
                }
                if (!firstMetric)
                    sb.Append("\n  ");
            }
            sb.Append("}\n}\n");
            return sb.ToString();
        }

        private static void AppendKey(StringBuilder sb, ref bool first, string key, bool indented, int indent)
        {
            if (!first) sb.Append(',');
            first = false;
            if (indented)
            {
                sb.Append('\n');
                AppendSpaces(sb, indent);
            }
            AppendJsonString(sb, key);
            sb.Append(indented ? ": " : ":");
        }

        private static void AppendIfNonEmpty(StringBuilder sb, ref bool first, string key, string value, bool indented, int indent)
        {
            if (string.IsNullOrEmpty(value))
                return;
            AppendKey(sb, ref first, key, indented, indent);
            AppendJsonString(sb, value);
        }

        private static void AppendInt(StringBuilder sb, ref bool first, string key, int value, bool indented, int indent)
        {
            AppendKey(sb, ref first, key, indented, indent);
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendLong(StringBuilder sb, ref bool first, string key, long value, bool indented, int indent)
        {
            AppendKey(sb, ref first, key, indented, indent);
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendBool(StringBuilder sb, ref bool first, string key, bool value, bool indented, int indent)
        {
            AppendKey(sb, ref first, key, indented, indent);
            sb.Append(value ? "true" : "false");
        }

        private static void AppendDouble(StringBuilder sb, ref bool first, string key, double value, int digits, bool indented, int indent)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return;
            AppendKey(sb, ref first, key, indented, indent);
            sb.Append(Math.Round(value, digits).ToString("G15", CultureInfo.InvariantCulture));
        }

        private static void AppendStringArray(StringBuilder sb, ref bool first, string key, IReadOnlyList<string> items, bool indented, int indent)
        {
            AppendKey(sb, ref first, key, indented, indent);
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendJsonString(sb, items[i]);
            }
            sb.Append(']');
        }

        private static void AppendSpaces(StringBuilder sb, int count)
        {
            for (int i = 0; i < count; i++)
                sb.Append(' ');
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
    }
}
