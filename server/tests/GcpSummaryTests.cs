using System.Net;
using System.Text.Json;
using Xunit;

namespace LogKit.Tests;

// Test the exact SDK implementation without network access or a Unity dependency.
public sealed class GcpSummaryTests
{
    private const string Endpoint = "https://logkit-test-xyz.a.run.app/v1/session-summary";

    // The sender starts on the thread pool. Yield the xUnit worker while it runs,
    // including on single-CPU runners executing the server integration suite.
    private static async Task AssertFinishedAsync(GcpSummaryClient client, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (client.Snapshot().status == "Sending")
            await Task.Delay(10, deadline.Token);
        Assert.Equal(expected, client.Snapshot().status);
    }

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
            => send(message, token);
    }

    [Theory]
    [InlineData("https://logkit-abc.asia-northeast3.run.app/v1/session-summary", true)]
    [InlineData(Endpoint, true)]
    [InlineData("https://logkit.run.app.evil.test/v1/session-summary", false)]
    [InlineData("https://a@b.run.app/v1/session-summary", false)]
    [InlineData("http://a.run.app/v1/session-summary", false)]
    [InlineData("https://127.0.0.1/v1/session-summary", false)]
    [InlineData("https://a.run.app:8443/v1/session-summary", false)]
    [InlineData("https://a.run.app/v1/session-summary?key=1", false)]
    [InlineData("https://a.run.app/v1/session-summary#key", false)]
    [InlineData("https://a.run.app/v1/../v1/session-summary", false)]
    [InlineData("https://a.run.app/api/logs", false)]
    public void OnlyCanonicalCloudRunEndpoint(string url, bool expected)
        => Assert.Equal(expected, GcpSummaryClient.IsValidEndpoint(url));

    [Fact]
    public void ParserDefaultsToZeroAndUsesCanonicalServerLimits()
    {
        foreach (var bad in new[] { "01", "-1", "+1", "1.0", "1e2", "1000000000", "100\0" })
        {
            Assert.False(GcpSummaryClient.TryParseBuildNumber(bad, out _));
            Assert.False(GcpSummaryClient.TryParseSampleRate(bad, out _));
        }
        Assert.False(GcpSummaryClient.TryParseBuildNumber("0", out _));
        Assert.True(GcpSummaryClient.TryParseBuildNumber("999999999", out _));
        Assert.False(GcpSummaryClient.TryParseSampleRate("10001", out _));
        Assert.True(GcpSummaryClient.TryParseSampleRate("10000", out _));
        Assert.True(GcpSummaryClient.TryParseSampleRate("", out var off));
        Assert.Equal(0, off);
    }

    [Fact]
    public void NoConsentNoSampleAndNoRedrawOnReconsent()
    {
        int draws = 0;
        var client = new GcpSummaryClient(Endpoint, 1, 100, () => { draws++; return 100; });
        Assert.Null(client.Consent);
        Assert.False(client.Add(1, 0, 0, 0));
        Assert.False(client.Submit());
        Assert.False(client.SetConsent(false));
        Assert.Equal(0, draws);
        Assert.False(client.SetConsent(true));
        Assert.Equal("SampledOut", client.Snapshot().status);
        client.SetConsent(null);
        Assert.False(client.SetConsent(true));
        Assert.Equal(1, draws);
        Assert.False(client.Add(1, 0, 0, 0));
        Assert.False(client.Submit());
        var off = new GcpSummaryClient(Endpoint, 1, 0, () => throw new Exception("no draw"));
        Assert.False(off.SetConsent(true));
        Assert.False(off.Submit());
        Assert.Equal("SamplingOff", off.Snapshot().status);
    }

    [Fact]
    public async Task ReconsentAndConcurrentQuitSendOneCleanSummary()
    {
        var captured = new TaskCompletionSource<(string method, Uri? uri, string media, bool auth, string body)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var client = new GcpSummaryClient(Endpoint, 990001, 100, () => 99, () => new Stub(async (m, token) =>
        {
            Interlocked.Increment(ref calls);
            captured.SetResult((m.Method.Method, m.RequestUri, m.Content!.Headers.ContentType!.MediaType!,
                m.Headers.Authorization != null || m.Headers.Contains("Cookie") || m.Headers.Contains("X-Api-Key"),
                await m.Content.ReadAsStringAsync(token)));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        Assert.True(client.SetConsent(true));
        Assert.True(client.Add(999, 9, 9, 9));
        client.SetConsent(false);
        Assert.False(client.Submit());
        Assert.True(client.SetConsent(true));
        Assert.False(client.Submit());
        Assert.False(client.Add(-1, 1, 1, 1));
        Assert.False(client.Add(1, 0, 2, 3));
        Assert.True(client.Add(15, 1, 2, 1));
        Assert.False(client.Add(int.MaxValue, 1, 1, 1));
        Assert.True(client.Add(5, 0, 1, 1));
        var starts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(client.Submit)));
        Assert.Single(starts, ok => ok);
        var r = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("POST", r.method);
        Assert.Equal(Endpoint, r.uri?.AbsoluteUri);
        Assert.Equal("application/json", r.media);
        Assert.False(r.auth);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(r.body) <= 1024);
        using var doc = JsonDocument.Parse(r.body);
        var row = doc.RootElement;
        Assert.Equal(7, row.EnumerateObject().Count());
        Assert.Equal(1, row.GetProperty("schema_version").GetInt32());
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$",
            row.GetProperty("report_id").GetString());
        Assert.Equal(990001, row.GetProperty("build_no").GetInt32());
        Assert.Equal(20, row.GetProperty("active_seconds").GetInt32());
        Assert.Equal(1, row.GetProperty("runs_ended").GetInt32());
        Assert.Equal(3, row.GetProperty("attempts").GetInt32());
        Assert.Equal(2, row.GetProperty("hits").GetInt32());
        await AssertFinishedAsync(client, "Accepted");
        Assert.Equal(1, calls);
        client.SetConsent(false);
        Assert.False(client.SetConsent(true));
        Assert.False(client.Submit());
    }

    [Theory]
    [InlineData(200)]
    [InlineData(302)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Only202IsSuccessAndFailuresAreTerminal(int code)
    {
        int calls = 0;
        var client = new GcpSummaryClient(Endpoint, 1, 10000, null, () => new Stub((_, _) =>
        {
            Interlocked.Increment(ref calls);
            if (code == 0) throw new HttpRequestException("not logged");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code));
        }));
        client.SetConsent(true);
        Assert.True(client.Add(1, 0, 0, 0));
        Assert.True(client.Submit());
        await AssertFinishedAsync(client, "Failed");
        Assert.Equal(code, client.Snapshot().code);
        Assert.False(client.Submit());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DetailedConsentIsSeparateAndWithdrawalClearsEveryBucket()
    {
        var received = new TaskCompletionSource<(Uri, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new GcpSummaryClient(Endpoint, 1, 10000, null, () => new Stub(async (req, token) =>
        {
            received.TrySetResult((req.RequestUri!, await req.Content!.ReadAsStringAsync(token)));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        Assert.Null(client.BeginDetails(false, true));
        Assert.True(client.SetConsent(true));
        Assert.True(client.Add(900, 4, 10, 9));
        var old = client.BeginDetails(true, true);
        Assert.False(client.Submit());
        Assert.True(client.Add(10, 0, 1, 1));
        Assert.True(old.RoutePoint(10, 1, 1, 1234, 999));
        Assert.True(old.Purchase(10000, 11000, 1, 1, "old_rank", 1, 150, 20, false));
        Assert.Null(client.BeginDetails(false, true));
        Assert.False(old.Wallet(11, 0, 20, 20));
        Assert.False(client.Submit());
        var d = client.BeginDetails(true, true);
        Assert.NotSame(d, old);
        Assert.True(d.Growth(0, 1, 1, 1, 200, true));
        Assert.True(d.Wallet(0, 0, 200.5, 200.5));
        Assert.True(d.Purchase(7000, 17000, 1, 1, "skill_a", 1, 100, 100.5, false));
        Assert.True(d.Purchase(7000, 22000, 1, 1, "skill_b", 2, 20, 80.5, true));
        for (int t = 10; t <= 60; t += 10) Assert.True(d.RoutePoint(t, 1, 1, t, -t));
        Assert.True(d.Wallet(60, 1, 2.75, 83.25));
        Assert.True(d.Wallet(60, 6, 1, 82.25));
        Assert.True(d.RunEnded(60000, 1, 1, 60, -60, 2, 300, 5000, GcpRunEndReason.Cleared));
        d.MarkMenuExit();
        Assert.True(client.Add(61, 1, 15, 4));
        Assert.True(client.Submit());
        Assert.False(client.Submit());
        Assert.False(d.RoutePoint(70, 1, 1, 1, 3));
        var (url, json) = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("/v2/session-summary", url.AbsolutePath);
        Assert.DoesNotContain("old_rank", json);
        using var doc = JsonDocument.Parse(json);
        var row = doc.RootElement;
        Assert.Equal(2, row.GetProperty("schema_version").GetInt32());
        Assert.Equal(61, row.GetProperty("active_seconds").GetInt32());
        Assert.Equal(6, row.GetProperty("route").GetArrayLength());
        Assert.Equal("development", row.GetProperty("build_type").GetString());
        Assert.Equal("menu", row.GetProperty("exit_reason").GetString());
        Assert.Equal(0, row.GetProperty("truncated").GetInt32());
        Assert.Equal(2, row.GetProperty("skills").GetArrayLength());
        Assert.Equal(22000, row.GetProperty("skills")[1][1].GetInt32());
        Assert.Equal(7000, row.GetProperty("skills")[1][2].GetInt32());
        Assert.Equal(12000, row.GetProperty("gold_minutes")[0][6].GetInt32());
        Assert.Equal(275, row.GetProperty("gold_minutes")[1][2].GetInt32());
        Assert.Equal(100, row.GetProperty("gold_minutes")[1][7].GetInt32());
        Assert.Equal(8225, row.GetProperty("gold_minutes")[1][8].GetInt32());
        await AssertFinishedAsync(client, "Accepted");
    }

    [Fact]
    public async Task MenuOnlyPurchaseKeepsTimeAndDoesNotDebitRejectedRows()
    {
        var body = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new GcpSummaryClient(Endpoint, 1, 10000, null, () => new Stub(async (req, token) =>
        {
            body.TrySetResult(await req.Content!.ReadAsStringAsync(token));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        var d = client.BeginDetails(true, false);
        Assert.False(d.Purchase(0, 750, 0, 0, "invalid input", 1, 600, 10, false));
        Assert.False(client.Submit());
        long from = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(d.Purchase(0, 2500, 0, 0, "skill_a", 1, 100, 9.75, false));
        long to = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(client.Submit());
        using var doc = JsonDocument.Parse(await body.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var row = doc.RootElement;
        Assert.Equal(0, row.GetProperty("active_seconds").GetInt32());
        Assert.Equal(2, row.GetProperty("truncated").GetInt32());
        Assert.InRange(row.GetProperty("skills")[0][0].GetInt64(), from, to);
        Assert.Equal(2500, row.GetProperty("skills")[0][1].GetInt32());
        Assert.Equal(10000, row.GetProperty("gold_minutes")[0][6].GetInt32());
        Assert.Equal(975, row.GetProperty("gold_minutes")[0][8].GetInt32());
    }

    [Fact]
    public void ZeroSampleAndConsentDowngradeNeverRetainDetails()
    {
        var off = new GcpSummaryClient(Endpoint, 1, 0);
        Assert.Null(off.BeginDetails(true, true));
        var client = new GcpSummaryClient(Endpoint, 1, 10000);
        var d = client.BeginDetails(true, false);
        Assert.True(client.Add(120, 1, 1, 0));
        Assert.False(d.RoutePoint(9, 1, 1, 0, 0));
        Assert.False(d.Purchase(12, 23, 1, 1, "untrusted\"field", 1, 1, 1, false));
        Assert.True(client.SetConsent(true));
        Assert.False(client.Submit());
        Assert.False(d.Growth(1000, 1, 1, 1, 100, false));
        Assert.Equal(Endpoint, client.Snapshot().url);
    }

    [Fact]
    public async Task AllBoundedBucketsFitAQuarterMiBAndReportTruncation()
    {
        var body = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new GcpSummaryClient(Endpoint, 999999999, 10000, null, () => new Stub(async (req, token) =>
        {
            body.TrySetResult(await req.Content!.ReadAsStringAsync(token));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        var d = client.BeginDetails(true, false);
        for (int minute = 0; minute < 360; minute++)
            for (int i = 0; i < 7; i++)
                Assert.True(d.Wallet(minute * 60, i, 10_000_000_000_000, 10_000_000_000_000));
        for (int i = 1; i <= 2161; i++) d.RoutePoint(i * 10, 65535, 255, -1000000, -1000000);
        for (int i = 0; i < 513; i++)
            d.Purchase(int.MaxValue, int.MaxValue, 65535, 255, new string('a', 48), 9999, 10_000_000_000_000, 10_000_000_000_000, false);
        for (int i = 0; i < 257; i++) d.Growth(int.MaxValue, 65535, 255, 9999, 10000000, false);
        for (int i = 0; i < 129; i++)
            d.RunEnded(int.MaxValue, 65535, 255, -1000000, -1000000, 9999, 10000000, 10000, GcpRunEndReason.Completed);
        Assert.True(client.Add(int.MaxValue, 129, 100, 3));
        Assert.True(client.Submit());
        string json = await body.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(json), 1, 262144);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(31, doc.RootElement.GetProperty("truncated").GetInt32());
        Assert.Equal(360, doc.RootElement.GetProperty("gold_minutes").GetArrayLength());
        Assert.Equal(512, doc.RootElement.GetProperty("skills").GetArrayLength());
        Assert.Equal("release", doc.RootElement.GetProperty("build_type").GetString());
    }

    [Fact]
    public async Task WithdrawalCancelsInFlightAndIgnoresLateResponse()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new GcpSummaryClient(Endpoint, 1, 10000, null, () => new Stub(async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.SetResult();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        client.SetConsent(true);
        client.Add(1, 0, 0, 0);
        Assert.True(client.Submit());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.SetConsent(false);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ConsentDenied", client.Snapshot().status);
        Assert.Equal(0, client.Snapshot().code);
        Assert.False(client.SetConsent(true));
        Assert.False(client.Submit());
    }
}
