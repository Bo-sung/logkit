using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using LogServer;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// UploadInbox와 InboxProcessor의 장애 처리·재기동 복구 회귀 테스트.
/// 실제 임시 디스크(TempStore)의 data/inbox에 SaveAsync로 파일을 넣고, internal ProcessRound()를
/// 직접 호출해 처리 한 바퀴를 결정적으로 재현한다. rebuild·upsert 델리게이트를 주입해
/// 커밋 실패와 기동 비블로킹을 제어하고, 실패한 세션의 수신함 원본이 남아 재기동 때 정확히
/// 한 번만 반영되는지 본다. 테스트 문자열은 운영에서 쓰지 않는 무해한 값만 쓴다.
/// </summary>
public sealed class InboxTests
{
    /// <summary>정상 처리·재기동 확인용 세션.</summary>
    private const string GoodSession = "inbox-good";

    /// <summary>압축 해제 상한 테스트의 정상 세션.</summary>
    private const string LimitSession = "inbox-limit";

    /// <summary>압축 해제 상한을 1바이트 넘는 세션.</summary>
    private const string OverSession = "inbox-over";

    /// <summary>커밋이 실패해 수신함에 원본이 남는 세션.</summary>
    private const string RetrySession = "inbox-retry";

    /// <summary>기존 소유자와 다른 프로젝트 라벨로 충돌하는 세션.</summary>
    private const string OwnedSession = "inbox-owned";

    /// <summary>일시적 입출력 실패를 재현하는 세션.</summary>
    private const string LockedSession = "inbox-locked";

    /// <summary>StartAsync 비블로킹 확인용 백로그 세션.</summary>
    private const string BacklogSession = "inbox-backlog";

    /// <summary>StartAsync가 즉시 반환했다고 보기 위한 상한. 정상 동작에서는 밀리초 안에 돌아온다.</summary>
    private static readonly TimeSpan StartReturnLimit = TimeSpan.FromSeconds(3);

    /// <summary>백그라운드 처리기가 백로그를 처리할 때까지 기다리는 상한.</summary>
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(20);

    /// <summary>rebuild·upsert가 불린 시점에 그 세션의 수신함 원본이 살아 있었는지 남기는 기록.</summary>
    private readonly record struct Probe(string Stage, string Session, bool OriginalExists);

    /// <summary>세션 파일 내용 비교용 스냅샷. 없는 파일은 빈 문자열로 묶는다.</summary>
    private readonly record struct Files(string Meta, string Merged, string Metrics, string Part, string RawHash)
    {
        public static Files Of(TempStore temp, string sessionId) => new(
            InboxTests.TextIfPresent(temp.Store.MetaPath(sessionId)),
            InboxTests.TextIfPresent(temp.Store.SessionCsvPath(sessionId)),
            InboxTests.TextIfPresent(temp.Store.MetricsCsvPath(sessionId)),
            InboxTests.TextIfPresent(temp.Store.PartCsvPath(sessionId, 0)),
            temp.Store.ReadRawMerged(sessionId) is byte[] raw ? TempStore.Hash(raw) : string.Empty);
    }

    // ---------------------------------------------------------------- 도우미

    /// <summary>없는 파일을 빈 문자열로 읽는다. 스냅샷 비교에 쓴다.</summary>
    private static string TextIfPresent(string path) => File.Exists(path) ? StorageFile.ReadText(path) : string.Empty;

    /// <summary>로그 항목 하나에 해당하는 JSON 객체. message는 이스케이프가 필요 없는 문자만 쓴다.</summary>
    private static string EntryOne(string message) =>
        "{\"timestampUtc\":\"2024-06-01T10:00:01.000Z\",\"level\":\"Info\",\"category\":\"Test\","
        + "\"scene\":\"Main\",\"message\":\"" + message + "\",\"dataJson\":\"\",\"stackTrace\":\"\"}";

    /// <summary>로그 항목 배열 JSON. 원소를 직접 넘겨 null 원소 같은 손상본문을 조립한다.</summary>
    private static string Entries(params string[] messages) => "[" + string.Join(",", messages.Select(EntryOne)) + "]";

    /// <summary>업로드 배치 본문을 평문 바이트로 만든다. 필드 이름은 Web(JSON camelCase) 규약이다.</summary>
    private static byte[] Body(string sessionId, int partIndex, string entries, string metrics) =>
        Encoding.UTF8.GetBytes(
            "{\"sessionId\":\"" + sessionId + "\",\"startedAtUtc\":\"2024-06-01T10:00:00.000Z\","
            + "\"endedAtUtc\":\"2024-06-01T10:00:05.000Z\",\"appVersion\":\"1.0.0\",\"unityVersion\":\"2022.3.0f1\","
            + "\"platform\":\"TestPlayer\",\"isEditor\":false,\"endedCleanly\":true,\"truncated\":false,\"partIndex\":"
            + partIndex.ToString(CultureInfo.InvariantCulture) + ",\"metrics\":" + metrics + ",\"entries\":" + entries + "}");

    /// <summary>로그 항목 하나를 담은 평문 본문.</summary>
    private static byte[] BodyOf(string sessionId, int partIndex = 0) => Body(sessionId, partIndex, Entries("ok"), "[]");

    /// <summary>message 필드에 x를 채워 본문 길이를 target 바이트로 정확히 맞춘다. x는 이스케이프 대상이 아니라 길이가 1:1로 늘어난다.</summary>
    private static byte[] BodyWithLength(string sessionId, int target)
    {
        int natural = Body(sessionId, 0, Entries(string.Empty), "[]").Length;
        Assert.True(natural <= target, "본문 기본 길이가 목표 길이보다 큽니다. 세션 이름을 짧게 바꿉니다.");
        return Body(sessionId, 0, Entries(new string('x', target - natural)), "[]");
    }

    /// <summary>바이트를 gzip으로 압축한다.</summary>
    private static byte[] GzipOf(byte[] raw)
    {
        using MemoryStream buffer = new();
        using (GZipStream gzip = new(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return buffer.ToArray();
    }

    /// <summary>gzip 본문을 풀어 원문 바이트를 돌려준다. 격리본의 압축 해제 길이를 셀 때 쓴다.</summary>
    private static byte[] Gunzip(byte[] compressed)
    {
        using MemoryStream input = new(compressed);
        using GZipStream gzip = new(input, CompressionMode.Decompress);
        using MemoryStream output = new();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>gzip 헤더만 남기고 잘라 낸 손상 본문. 압축 해제 실패 또는 파싱 실패로 이어진다.</summary>
    private static byte[] TruncateGzip(byte[] compressed) => compressed[..Math.Min(compressed.Length, 12)];

    /// <summary>본문을 수신함에 저장하고 그 파일 경로를 돌려준다. 수신함 이름은 도착순이라 마지막이 최신이다.</summary>
    private static async Task<string> Save(UploadInbox inbox, byte[] body, bool isGzip, string project)
    {
        await inbox.SaveAsync(body, isGzip, project, CancellationToken.None);
        return inbox.ListPending(int.MaxValue).Last();
    }

    /// <summary>failed 디렉터리에 격리된 파일 목록.</summary>
    private static List<string> Quarantined(UploadInbox inbox) =>
        Directory.Exists(inbox.FailedDirectory) ? Directory.GetFiles(inbox.FailedDirectory).ToList() : new List<string>();

    /// <summary>실패 주입용 처리기. rebuild·upsert를 생략하면 운영과 같은 구현을 쓴다.</summary>
    private static InboxProcessor Processor(
        TempStore temp,
        UploadInbox inbox,
        Action<string>? rebuild = null,
        Func<string, UploadSummary?>? upsert = null)
    {
        Action<string>? rebuildOf = rebuild;
        Func<string, UploadSummary?>? upsertOf = upsert;
        if (rebuildOf is null)
        {
            rebuildOf = temp.Store.RebuildSession;
        }

        if (upsertOf is null)
        {
            upsertOf = id => temp.Summary.UpsertSession(id, temp.Store);
        }

        return new InboxProcessor(inbox, temp.Store, temp.Summary, temp.Options, NullLogger<InboxProcessor>.Instance, rebuildOf, upsertOf);
    }

    /// <summary>서버를 다시 띄운 것처럼 운영 배선 그대로 만든 처리기. 재기동 복구 테스트가 쓴다.</summary>
    private static InboxProcessor RestartProcessor(TempStore temp, UploadInbox inbox) =>
        new(inbox, temp.Store, temp.Summary, temp.Options, NullLogger<InboxProcessor>.Instance);

    /// <summary>격리본과 원문이 같은 바이트인지 본다.</summary>
    private static bool SameBytes(string path, byte[] expected) => TempStore.Hash(File.ReadAllBytes(path)) == TempStore.Hash(expected);

    /// <summary>지표와 원문까지 갖춘 기존 소유 세션을 만든다. 소유 충돌 테스트의 비교 기준이다.</summary>
    private static void SeedOwnedSession(TempStore temp, string sessionId)
    {
        UploadBatch batch = temp.NewBatch(sessionId, TempStore.ProjectAlpha, 0, new[]
        {
            TempStore.Entry("owned-one"),
            TempStore.Entry("owned-two", "Warning"),
        });
        batch.Metrics = new[] { new MetricSample { Key = "shots", Count = 3L, Sum = 1.5 } };
        temp.Publish(batch, "{\"seed\":\"owned\"}");
        temp.Summary.UpsertSession(sessionId, temp.Store);
    }

    /// <summary>조건이 갖춰질 때까지 짧게 대기한다. 백그라운드 처리기를 기다리는 테스트가 쓴다.</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                return false;
            }

            await Task.Delay(5);
        }

        return true;
    }

    // ---------------------------------------------------------------- 1. 압축 해제 크기 상한

    /// <summary>
    /// 압축 해제 상한이 정확히 경계에서 작동한다. 상한과 같은 길이는 정상 처리되고,
    /// 1바이트만 넘는 본문은 failed로 격리된 뒤 뒤따르는 정상 세션까지 처리된다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_AtDecompressedSizeLimit_ProcessesAndQuarantinesOnlyTheOverSize()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        byte[] atLimit = BodyOf(LimitSession);
        temp.Options.MaxDecompressedBytes = atLimit.Length;
        byte[] overLimit = BodyWithLength(OverSession, atLimit.Length + 1);

        await Save(inbox, GzipOf(atLimit), isGzip: true, TempStore.ProjectAlpha);
        await Save(inbox, GzipOf(overLimit), isGzip: true, TempStore.ProjectAlpha);
        await Save(inbox, GzipOf(BodyOf(GoodSession)), isGzip: true, TempStore.ProjectAlpha);

        using InboxProcessor processor = RestartProcessor(temp, inbox);
        Assert.Equal(3, processor.ProcessRound());

        // 한계와 같은 길이는 그대로 살아남는다.
        Assert.True(temp.Store.SessionExists(LimitSession));
        Assert.Single(temp.Store.ReadSessionEntries(LimitSession)!);
        Assert.NotNull(temp.Summary.FindSession(LimitSession));

        // 한계 + 1 바이트는 격리되고 세션 파일은 하나도 생기지 않는다.
        Assert.False(temp.Store.SessionExists(OverSession));
        Assert.Null(temp.Store.ReadMeta(OverSession));
        string quarantined = Assert.Single(Quarantined(inbox));
        Assert.Equal(temp.Options.MaxDecompressedBytes + 1, Gunzip(File.ReadAllBytes(quarantined)).Length);

        // 뒤따르던 정상 세션은 이번 바퀴에 처리된다.
        Assert.True(temp.Store.SessionExists(GoodSession));
        Assert.Single(temp.Store.ReadSessionEntries(GoodSession)!);
        Assert.Equal(0, inbox.CountPending());
    }

    // ---------------------------------------------------------------- 2. Poison Pill 격리

    /// <summary>
    /// 처리할 수 없는 본문 열 종류(손상 gzip·cut gzip·손상 JSON·entries/metrics의 null 원소·
    /// 잘못된 sessionId 두 가지·범위 밖 partIndex·소유 충돌)가 모두 failed로 격리되고,
    /// 기존 소유 세션은 그대로이며, 같은 바퀴의 정상 세션은 정상 병합·요약된다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_PoisonPills_AreQuarantinedAndLeaveOtherSessionsUntouched()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        SeedOwnedSession(temp, OwnedSession);
        Files before = Files.Of(temp, OwnedSession);

        (byte[] Payload, bool IsGzip, string Project)[] poison =
        {
            (Encoding.UTF8.GetBytes("not-gzip-at-all"), true, TempStore.ProjectAlpha),
            (TruncateGzip(GzipOf(BodyOf("inbox-poison-cut"))), true, TempStore.ProjectAlpha),
            (Encoding.UTF8.GetBytes("{\"sessionId\":\"inbox-poison-json\",\"partIndex\":0,"), false, TempStore.ProjectAlpha),
            (Body("inbox-poison-entries", 0, "[null," + EntryOne("ok") + "]", "[]"), false, TempStore.ProjectAlpha),
            (Body("inbox-poison-metrics", 0, Entries("ok"), "[null]"), false, TempStore.ProjectAlpha),
            (Body(string.Empty, 0, Entries("ok"), "[]"), false, TempStore.ProjectAlpha),
            (Body("../escape", 0, Entries("ok"), "[]"), false, TempStore.ProjectAlpha),
            (Body("inbox-poison-part", -1, Entries("ok"), "[]"), false, TempStore.ProjectAlpha),
            (Body("inbox-poison-part", CsvSessionStore.MaxPartIndex + 1, Entries("ok"), "[]"), false, TempStore.ProjectAlpha),
            (BodyOf(OwnedSession), false, TempStore.ProjectBeta),
        };

        for (int i = 0; i < poison.Length; i++)
        {
            await Save(inbox, poison[i].Payload, poison[i].IsGzip, poison[i].Project);
        }

        string goodPath = await Save(inbox, GzipOf(Body(GoodSession, 0, Entries("good-a", "good-b"), "[]")), true, TempStore.ProjectAlpha);

        using InboxProcessor processor = RestartProcessor(temp, inbox);
        Assert.Equal(poison.Length + 1, processor.ProcessRound());

        // 격리본은 원문 바이트 그대로 failed에 남는다.
        List<string> failed = Quarantined(inbox);
        Assert.Equal(poison.Length, failed.Count);
        for (int i = 0; i < poison.Length; i++)
        {
            byte[] payload = poison[i].Payload;
            Assert.Contains(failed, path => SameBytes(path, payload));
        }

        // 거부된 세션의 파일은 어디에도 생기지 않았다.
        Assert.False(temp.Store.HasSessionFiles("inbox-poison-entries"));
        Assert.False(temp.Store.HasSessionFiles("inbox-poison-metrics"));
        Assert.False(temp.Store.HasSessionFiles("inbox-poison-part"));
        Assert.Empty(Directory.EnumerateFiles(temp.RootPath, "*escape*", SearchOption.AllDirectories));

        // 소유 충돌은 기존 소유자의 파일을 건드리지 않는다.
        Assert.Equal(before, Files.Of(temp, OwnedSession));
        Assert.Equal(TempStore.ProjectAlpha, temp.Store.ReadMeta(OwnedSession)!.Project);

        // 같은 바퀴의 정상 세션은 병합·요약되고 수신함에서 사라진다.
        Assert.False(File.Exists(goodPath));
        Assert.Equal(new[] { "good-a", "good-b" }, temp.Store.ReadSessionEntries(GoodSession)!.Select(entry => entry.Message));
        (string Month, SessionRow Row)? summary = temp.Summary.FindSession(GoodSession);
        Assert.NotNull(summary);
        Assert.Equal("2024-06", summary!.Value.Month);
        Assert.Equal(2, summary!.Value.Row.Total);
        Assert.Equal(TempStore.ProjectAlpha, summary!.Value.Row.Project);
        Assert.Equal(0, inbox.CountPending());
    }

    // ---------------------------------------------------------------- 3. 대기 파일 목록

    /// <summary>
    /// 대기 목록은 .json과 .json.gz만 ordinal 순서로 돌려준다. 쓰는 중 임시 파일(.tmp),
    /// 짧은 미지원 이름, 하위 디렉터리, .json.gz.bak은 제외하고 limit과 CountPending이 일치한다.
    /// </summary>
    [Fact]
    public void ListPending_FiltersUnsupportedNames_AndMatchesCountPending()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        Directory.CreateDirectory(inbox.InboxDirectory);

        string first = Path.Combine(inbox.InboxDirectory, "0000000000000000001_0000000001~" + TempStore.ProjectAlpha + ".json");
        string second = Path.Combine(inbox.InboxDirectory, "0000000000000000002_0000000002.json.gz");
        string third = Path.Combine(inbox.InboxDirectory, "0000000000000000003_0000000003.json.gz");
        File.WriteAllText(first, "{}");
        File.WriteAllText(second, "{}");
        File.WriteAllText(third, "{}");

        // 처리 대상이 아닌 이름과 하위 디렉터리를 섞는다.
        File.WriteAllText(Path.Combine(inbox.InboxDirectory, $".{Environment.ProcessId}.ffffffffffffffff.tmp"), "{}");
        File.WriteAllText(Path.Combine(inbox.InboxDirectory, "a.x"), "{}");
        File.WriteAllText(Path.Combine(inbox.InboxDirectory, "0000000000000000004_0000000004.json.gz.bak"), "{}");
        Directory.CreateDirectory(Path.Combine(inbox.InboxDirectory, "nested"));
        File.WriteAllText(Path.Combine(inbox.InboxDirectory, "nested", "inner.json"), "{}");
        Directory.CreateDirectory(inbox.FailedDirectory);
        File.WriteAllText(Path.Combine(inbox.FailedDirectory, "0000000000000000000_0000000000.json"), "{}");

        // 같은 이름이면 .json이 .json.gz보다 ordinal로 앞선다.
        List<string> expected = new() { first, second, third };
        Assert.Equal(expected, inbox.ListPending(int.MaxValue));
        Assert.Equal(new[] { first, second }, inbox.ListPending(2));
        Assert.Equal(expected.Count, inbox.CountPending());
        Assert.Equal(string.Empty, UploadInbox.ProjectOf(second));
        Assert.Equal(TempStore.ProjectAlpha, UploadInbox.ProjectOf(first));
    }

    /// <summary>SaveAsync가 넣은 파일은 처리 전까지 그대로 기다리고, 프로젝트 라벨은 이름에 남는다.</summary>
    [Fact]
    public async Task SaveAsync_KeepsArrivalOrderAndProjectLabel()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        string plain = await Save(inbox, BodyOf(GoodSession), isGzip: false, TempStore.ProjectAlpha);
        string gzipped = await Save(inbox, GzipOf(BodyOf(RetrySession)), isGzip: true, TempStore.ProjectBeta);

        Assert.Equal(new[] { plain, gzipped }, inbox.ListPending(int.MaxValue));
        Assert.Equal(2, inbox.CountPending());
        Assert.True(UploadInbox.IsGzipFile(gzipped));
        Assert.False(UploadInbox.IsGzipFile(plain));
        Assert.Equal(TempStore.ProjectBeta, UploadInbox.ProjectOf(gzipped));
        Assert.DoesNotContain(Directory.GetFiles(inbox.InboxDirectory), path => path.EndsWith(".tmp", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 4. 커밋 순서와 재기동 복구

    /// <summary>
    /// rebuild와 upsert는 수신함 원본을 삭제하기 전에 실행된다. 두 콜백이 불린 시점에
    /// 해당 세션의 inbox 원본이 모두 살아 있고, 커밋이 끝나면 파일이 사라진다.
    /// </summary>
    [Fact]
    public async Task CommitSession_RebuildsAndSummarizesBeforeDeletingInboxFiles()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        string retryPath = await Save(inbox, GzipOf(Body(RetrySession, 0, Entries("retry-a", "retry-b"), "[]")), true, TempStore.ProjectAlpha);
        string goodPath = await Save(inbox, GzipOf(Body(GoodSession, 0, Entries("good-a", "good-b"), "[]")), true, TempStore.ProjectAlpha);
        Dictionary<string, string> originalOf = new(StringComparer.Ordinal) { [RetrySession] = retryPath, [GoodSession] = goodPath };

        List<Probe> probes = new();
        using InboxProcessor processor = Processor(
            temp,
            inbox,
            rebuild: id =>
            {
                probes.Add(new Probe("rebuild", id, File.Exists(originalOf[id])));
                temp.Store.RebuildSession(id);
            },
            upsert: id =>
            {
                probes.Add(new Probe("upsert", id, File.Exists(originalOf[id])));
                return temp.Summary.UpsertSession(id, temp.Store);
            });

        Assert.Equal(2, processor.ProcessRound());

        Assert.Equal(4, probes.Count);
        Assert.Contains(probes, probe => probe.Stage == "rebuild");
        Assert.Contains(probes, probe => probe.Stage == "upsert");
        Assert.All(probes, probe => Assert.True(probe.OriginalExists, probe.Stage + " 콜백 시점에 수신함 원본이 이미 삭제돼 있었다."));
        Assert.False(File.Exists(retryPath));
        Assert.False(File.Exists(goodPath));
        Assert.Equal(2, temp.Store.ReadSessionEntries(RetrySession)!.Count);
        Assert.Equal(2, temp.Store.ReadSessionEntries(GoodSession)!.Count);
    }

    /// <summary>
    /// rebuild가 실패해도 같은 바퀴의 다른 세션은 처리되고, 실패한 세션의 원본은 수신함에 남는다.
    /// 새 처리기로 다시 돌리면 보존된 원본이 정확히 한 번 반영되고 파일은 사라진다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_RebuildThrows_KeepsOriginalUntilRestart()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        (string retryPath, string goodPath) = await SaveFailedAndGoodRoundsAsync(inbox);

        using InboxProcessor failing = Processor(temp, inbox, rebuild: id =>
        {
            if (id.Equals(RetrySession, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("test-rebuild-failure");
            }

            temp.Store.RebuildSession(id);
        });

        Assert.Equal(1, failing.ProcessRound());
        Assert.True(File.Exists(retryPath));
        Assert.False(File.Exists(goodPath));
        Assert.False(temp.Store.SessionExists(RetrySession));
        Assert.True(temp.Store.SessionExists(GoodSession));
        Assert.Equal(1, inbox.CountPending());

        using InboxProcessor restarted = RestartProcessor(temp, inbox);
        Assert.Equal(1, restarted.ProcessRound());
        AssertRecoveryAppliedOnce(temp, inbox, retryPath);
    }

    /// <summary>
    /// upsert가 실패해도(요약 계산 예외) 원본은 보존되고, 재기동 후 정확히 한 번 반영된다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_UpsertThrows_KeepsOriginalUntilRestart()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        (string retryPath, string goodPath) = await SaveFailedAndGoodRoundsAsync(inbox);

        using InboxProcessor failing = Processor(temp, inbox, upsert: id =>
        {
            if (id.Equals(RetrySession, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("test-upsert-failure");
            }

            return temp.Summary.UpsertSession(id, temp.Store);
        });

        Assert.Equal(1, failing.ProcessRound());
        Assert.True(File.Exists(retryPath));
        Assert.False(File.Exists(goodPath));
        Assert.Null(temp.Summary.FindSession(RetrySession));

        using InboxProcessor restarted = RestartProcessor(temp, inbox);
        Assert.Equal(1, restarted.ProcessRound());
        AssertRecoveryAppliedOnce(temp, inbox, retryPath);
    }

    /// <summary>
    /// upsert가 null(세션 요약 없음)을 돌려주면 원본을 삭제하지 않는다. 재기동 후 한 번만 반영된다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_UpsertReturnsNull_KeepsOriginalUntilRestart()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        (string retryPath, string goodPath) = await SaveFailedAndGoodRoundsAsync(inbox);

        using InboxProcessor failing = Processor(temp, inbox, upsert: id =>
            id.Equals(RetrySession, StringComparison.Ordinal) ? (UploadSummary?)null : temp.Summary.UpsertSession(id, temp.Store));

        Assert.Equal(1, failing.ProcessRound());
        Assert.True(File.Exists(retryPath));
        Assert.False(File.Exists(goodPath));
        Assert.Null(temp.Summary.FindSession(RetrySession));

        using InboxProcessor restarted = RestartProcessor(temp, inbox);
        Assert.Equal(1, restarted.ProcessRound());
        AssertRecoveryAppliedOnce(temp, inbox, retryPath);
    }

    // ---------------------------------------------------------------- 5. 격리 실패

    /// <summary>
    /// failed 경로에 일반 파일이 먼저 있어 격리를 못 해도 원본을 지우지 않는다.
    /// 처리 대상이 남아 CountPending에 계속 잡힌다.
    /// </summary>
    [Fact]
    public async Task ProcessRound_QuarantineFails_KeepsOriginalInboxFile()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        string poison = await Save(inbox, Encoding.UTF8.GetBytes("{\"sessionId\":\"inbox-poison-json\","), isGzip: false, TempStore.ProjectAlpha);

        // 격리 디렉터리 자리에 일반 파일을 두어 MoveToFailed를 실패시킨다.
        File.WriteAllText(inbox.FailedDirectory, "not-a-directory");

        using InboxProcessor processor = RestartProcessor(temp, inbox);
        Assert.Equal(0, processor.ProcessRound());
        Assert.True(File.Exists(poison));
        Assert.Equal(1, inbox.CountPending());
        Assert.False(temp.Store.HasSessionFiles("inbox-poison-json"));
    }

    // ---------------------------------------------------------------- 6. 일시적 입출력 실패

    /// <summary>
    /// 수신함 파일이 잠시 잠기면 이번 바퀴는 아무것도 처리하지 않고 원본을 남긴다.
    /// 잠금이 풀린 뒤 다음 바퀴에서 정상 처리된다. (파일 공유 위반은 Windows 동작)
    /// </summary>
    [Fact]
    public async Task ProcessRound_TransientInboxLock_RecoversAfterUnlock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        string pending = await Save(inbox, GzipOf(Body(LockedSession, 0, Entries("late-a", "late-b"), "[]")), true, TempStore.ProjectAlpha);

        using InboxProcessor processor = RestartProcessor(temp, inbox);
        using (FileStream hold = new(pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, processor.ProcessRound());
            Assert.True(File.Exists(pending));
            Assert.Equal(1, inbox.CountPending());
            Assert.False(temp.Store.SessionExists(LockedSession));
        }

        Assert.Equal(1, processor.ProcessRound());
        Assert.False(File.Exists(pending));
        Assert.Equal(0, inbox.CountPending());
        Assert.Equal(2, temp.Store.ReadSessionEntries(LockedSession)!.Count);
    }

    /// <summary>
    /// 파트 저장이 계속 실패해 입출력 실패가 3회를 넘기면 수신함 원본을 failed로 격리한다.
    /// 그동안 세션 파일은 전혀 바뀌지 않는다. (파일 공유 위반은 Windows 동작)
    /// </summary>
    [Fact]
    public async Task ProcessRound_IoFailuresOverRetryLimit_QuarantineTheSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        UploadBatch seed = temp.NewBatch(LockedSession, TempStore.ProjectAlpha, 0, new[] { TempStore.Entry("seed-one") });
        seed.Metrics = new[] { new MetricSample { Key = "shots", Count = 2L, Sum = 0.5 } };
        temp.Publish(seed, "{\"seed\":\"lock\"}");
        Files before = Files.Of(temp, LockedSession);

        byte[] late = GzipOf(Body(LockedSession, 1, Entries("late-a"), "[]"));
        string pending = await Save(inbox, late, isGzip: true, TempStore.ProjectAlpha);

        // 메타 파일을 독점해 파트 저장마다 입출력 실패를 만든다.
        using InboxProcessor processor = RestartProcessor(temp, inbox);
        using (FileStream hold = new(temp.Store.MetaPath(LockedSession), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, processor.ProcessRound());
            Assert.Equal(0, processor.ProcessRound());
            Assert.Equal(0, processor.ProcessRound());
            Assert.True(File.Exists(pending));
            Assert.Equal(1, inbox.CountPending());
            // 메타 읽기가 막혀 파트 파일은 아직 없다. (메타 파일은 잠겨 있어 읽기도 막힌다)
            Assert.False(File.Exists(temp.Store.PartCsvPath(LockedSession, 1)));

            // 4번째 시도(MAX_IO_RETRIES 초과)에서 격리를 시도한다.
            Assert.Equal(1, processor.ProcessRound());
        }

        Assert.False(File.Exists(pending));
        Assert.Equal(0, inbox.CountPending());
        string quarantined = Assert.Single(Quarantined(inbox));
        Assert.Equal(TempStore.Hash(late), TempStore.Hash(File.ReadAllBytes(quarantined)));
        Assert.Equal(before, Files.Of(temp, LockedSession));
        Assert.False(File.Exists(temp.Store.PartCsvPath(LockedSession, 1)));
    }

    // ---------------------------------------------------------------- 7. 기동 비블로킹

    /// <summary>
    /// StartAsync는 처리를 기다리지 않는다. 백로그가 있어도 rebuild 콜백이 막히는 동안
    /// 처리를 기다리지 않고 즉시 반환하고, 차단을 풀면 백그라운드가 처리를 끝내며
    /// StopAsync가 정상 종료한다.
    /// </summary>
    [Fact]
    public async Task StartAsync_DoesNotWaitForProcessingAndStopsCleanly()
    {
        using TempStore temp = new();
        UploadInbox inbox = new(temp.Options);
        string pending = await Save(inbox, GzipOf(Body(BacklogSession, 0, Entries("boot-a", "boot-b"), "[]")), true, TempStore.ProjectAlpha);

        using ManualResetEventSlim release = new(false);
        bool rebuilt = false;
        Action<string> rebuild = id =>
        {
            // 테스트가 풀 때까지 막힌다. ExecuteAsync의 Task.Yield가 없으면 StartAsync가 이 호출을 기다린다.
            release.Wait(TimeSpan.FromSeconds(30));
            temp.Store.RebuildSession(id);
            rebuilt = true;
        };

        using InboxProcessor processor = Processor(temp, inbox, rebuild);
        try
        {
            Stopwatch watch = Stopwatch.StartNew();
            Task started = processor.StartAsync(CancellationToken.None);
            watch.Stop();

            // 처리가 끝나기를 기다리지 않고 동기적으로 돌아오고, 이 시점에 원본은 수신함에 남아 있다.
            Assert.True(started.IsCompleted);
            Assert.True(watch.Elapsed < StartReturnLimit);
            Assert.False(rebuilt);
            Assert.True(File.Exists(pending));

            release.Set();
            Assert.True(await WaitUntilAsync(() => inbox.CountPending() == 0, ProcessLimit), "백그라운드가 백로그를 처리하지 않았다.");
            Assert.True(rebuilt);
            Assert.False(File.Exists(pending));
            Assert.Equal(2, temp.Store.ReadSessionEntries(BacklogSession)!.Count);
            Assert.NotNull(temp.Summary.FindSession(BacklogSession));

            await processor.StopAsync(CancellationToken.None);
        }
        finally
        {
            release.Set();
        }
    }

    // ---------------------------------------------------------------- 공통 절차

    /// <summary>커밋이 실패할 세션과 정상 세션을 한 바퀴 분량으로 넣고 실패 세션의 원본 경로를 돌려준다.</summary>
    private static async Task<(string RetryPath, string GoodPath)> SaveFailedAndGoodRoundsAsync(UploadInbox inbox)
    {
        string retryPath = await Save(inbox, GzipOf(Body(RetrySession, 0, Entries("retry-a", "retry-b"), "[]")), true, TempStore.ProjectAlpha);
        string goodPath = await Save(inbox, GzipOf(Body(GoodSession, 0, Entries("good-a", "good-b"), "[]")), true, TempStore.ProjectAlpha);
        return (retryPath, goodPath);
    }

    /// <summary>재기동 후 보존된 원본이 정확히 한 번 반영됐는지 확인한다.</summary>
    private static void AssertRecoveryAppliedOnce(TempStore temp, UploadInbox inbox, string retryPath)
    {
        Assert.False(File.Exists(retryPath));
        Assert.Equal(0, inbox.CountPending());
        Assert.Equal(
            new[] { "retry-a", "retry-b" },
            temp.Store.ReadSessionEntries(RetrySession)!.Select(entry => entry.Message));
        Assert.Single(Directory.GetFiles(temp.Store.SessionsDirectory, RetrySession + ".p*.csv"));

        (string Month, SessionRow Row)? row = temp.Summary.FindSession(RetrySession);
        Assert.NotNull(row);
        Assert.Equal("2024-06", row!.Value.Month);
        Assert.Equal(2, row!.Value.Row.Total);
    }
}
