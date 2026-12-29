#nullable disable
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LogKit
{
    // One instance per game process. No PlayerPrefs, raw log queue, retry queue or Google client.
    internal sealed class GcpSummaryClient
    {
        private readonly object _gate = new object();
        private readonly string _endpoint;
        private readonly int _build;
        private readonly int _bps;
        private readonly Func<int> _draw;
        private readonly Func<HttpMessageHandler> _newHandler;
        private int _seconds, _runs, _attempts, _hits;
        private bool? _consent;
        private bool? _sampled;
        private bool _submitted;
        private GcpSessionDetails _details;
        private bool _detailed;
        private CancellationTokenSource _inFlight;
        private string _status = "ConsentRequired";
        private int _code;

        internal static bool IsValidEndpoint(string url) =>
            !string.IsNullOrEmpty(url) && url.Length <= 282 &&
            Regex.IsMatch(url, @"\Ahttps://(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+run\.app/v1/session-summary\z",
                RegexOptions.CultureInvariant);

        private static bool TryNumber(string value, out int n)
        {
            n = 0;
            return !string.IsNullOrEmpty(value) && value.Length <= 9 &&
                (value.Length == 1 || value[0] != '0') &&
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out n) &&
                n.ToString(CultureInfo.InvariantCulture) == value;
        }

        internal static bool TryParseBuildNumber(string value, out int build) =>
            TryNumber(value, out build) && build > 0;

        internal static bool TryParseSampleRate(string value, out int bps) =>
            TryNumber(string.IsNullOrEmpty(value) ? "0" : value, out bps) && bps <= 10000;

        internal GcpSummaryClient(string url, int build, int sampleBps,
            Func<int> draw = null, Func<HttpMessageHandler> newHandler = null)
        {
            if (!IsValidEndpoint(url) || build <= 0 || build > 999999999 || sampleBps < 0 || sampleBps > 10000)
                throw new ArgumentException("Invalid GCP summary config.");
            _endpoint = url;
            _build = build;
            _bps = sampleBps;
            _draw = draw ?? (() => new Random(Guid.NewGuid().GetHashCode()).Next(10000));
            _newHandler = newHandler ?? (() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            if (_bps == 0) _status = "SamplingOff";
        }

        internal bool? Consent { get { lock (_gate) return _consent; } }
        private bool CanRecord => _consent == true && _sampled == true && !_submitted;

        internal GcpSessionDetails BeginDetails(bool granted, bool development)
        {
            if (!granted) { SetConsent(false); return null; }
            lock (_gate)
            {
                if (!SetConsent(true, true)) return null;
                return _details ??= new GcpSessionDetails(_gate, development);
            }
        }

        internal bool SetConsent(bool? granted, bool detailed = false)
        {
            CancellationTokenSource stop;
            lock (_gate)
            {
                if (granted != true || _detailed != detailed)
                {
                    _details?.Discard();
                    _details = null;
                    _seconds = _runs = _attempts = _hits = 0;
                    _detailed = granted == true && detailed;
                }
                _consent = granted;
                if (granted == true)
                {
                    if (_submitted) return false;
                    if (!_sampled.HasValue) _sampled = _bps != 0 && _draw() < _bps;
                    _status = _bps == 0 ? "SamplingOff" : CanRecord ? "Recording" : "SampledOut";
                    return CanRecord;
                }
                stop = _inFlight;
                _inFlight = null;
                _status = granted.HasValue ? "ConsentDenied" : "ConsentRequired";
            }
            // A completed HTTP request cannot be recalled. Ignore any late completion.
            try { stop?.Cancel(); } catch (ObjectDisposedException) { }
            return false;
        }

        // Only deltas produced after consent. Never inspect arbitrary Count/Measure/Track payloads.
        internal bool Add(int activeSeconds, int runsEnded, int attempts, int hits)
        {
            lock (_gate)
            {
                if (!CanRecord || activeSeconds < 0 || runsEnded < 0 || attempts < 0 || hits < 0 ||
                    hits > attempts || activeSeconds > int.MaxValue - _seconds ||
                    runsEnded > int.MaxValue - _runs || attempts > int.MaxValue - _attempts) return false;
                _seconds += activeSeconds;
                _runs += runsEnded;
                _attempts += attempts;
                _hits += hits;
                return true;
            }
        }

        internal bool Submit()
        {
            lock (_gate)
            {
                if (!CanRecord || (_seconds == 0 && _details?.HasPurchases != true)) return false;
                _submitted = true;
                _status = "Sending";
                var request = new CancellationTokenSource();
                _inFlight = request;
                // A fresh v4 ID for this summary only. Numeric fields use JSON's invariant syntax.
                string json = string.Format(CultureInfo.InvariantCulture,
                    "{{\"schema_version\":{6},\"report_id\":\"{0:D}\",\"build_no\":{1},\"active_seconds\":{2}," +
                    "\"runs_ended\":{3},\"attempts\":{4},\"hits\":{5}}}",
                    Guid.NewGuid(), _build, _seconds, _runs, _attempts, _hits, _details == null ? 1 : 2);
                string endpoint = EffectiveEndpoint;
                if (_details != null)
                {
                    json = _details.Finish(json, _seconds);
                    _details = null;
                }
                _seconds = _runs = _attempts = _hits = 0;
                _ = Task.Run(() => SendAsync(request, json, endpoint));
                return true;
            }
        }

        private string EffectiveEndpoint => _detailed ? _endpoint.Replace("/v1/session-summary", "/v2/session-summary") : _endpoint;

        private async Task SendAsync(CancellationTokenSource request, string json, string endpoint)
        {
            int code = 0;
            try
            {
                using (var client = new HttpClient(_newHandler()) { Timeout = TimeSpan.FromSeconds(3) })
                using (var post = new HttpRequestMessage(HttpMethod.Post, endpoint))
                {
                    post.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    lock (_gate)
                        if (_inFlight != request || _consent != true) return;
                    using (var result = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead,
                               request.Token).ConfigureAwait(false))
                        code = (int)result.StatusCode;
                }
            }
            catch (Exception) { /* Failure is terminal. Do not persist payloads or exception messages. */ }
            finally
            {
                lock (_gate)
                {
                    if (_inFlight == request)
                    {
                        _code = code;
                        _status = code == (int)HttpStatusCode.Accepted ? "Accepted" : "Failed";
                        _inFlight = null;
                    }
                }
                request.Dispose();
            }
        }

        internal (string url, bool enabled, int code, string status) Snapshot()
        {
            lock (_gate)
                return (EffectiveEndpoint, CanRecord || _inFlight != null, _code, _status);
        }
    }
}
