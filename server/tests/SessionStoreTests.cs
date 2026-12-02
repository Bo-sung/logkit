using System.IO.Compression;
using System.Text;
using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// CsvSessionStore의 세션 소유권·세션 ID 격리·원자적 쓰기, SessionSummary의 월 요약을 확인하는 회귀 테스트.
/// 다른 프로젝트 배치가 기존 세션을 덮어쓰지 않는 것과, sessionId가 겹치는 이름(abc와 abc.prod)이
/// 파일 목록 조회에서 서로 섞이지 않는 것을 중점적으로 본다.
/// </summary>
public sealed class SessionStoreTests
{
    private const string AlphaSession = "sess-alpha";
    private const string PublicSession = "sess-public";

    /// <summary>지표를 실은 배치를 만들어 저장·병합하고 원문도 남긴다. 해시 비교에 쓰는 표준 시드다.</summary>
    private static void SeedOwnedSession(TempStore temp, string sessionId, string project)
    {
        UploadBatch batch = temp.NewBatch(sessionId, project, 0, new[]
        {
            TempStore.Entry("seed-one"),
            TempStore.Entry("seed-two", "Warning"),
        });
        batch.Metrics = new[] { new MetricSample { Key = "shots", Count = 3L, Sum = 1.5 } };
        temp.Publish(batch, "{\"seed\":\"alpha\"}");
    }

    private sealed record Snapshot(string Meta, string MergedCsv, string Metrics, string Part0, string RawHash)
    {
        public static Snapshot Of(TempStore temp, string sessionId) => new(
            StorageFile.ReadText(temp.Store.MetaPath(sessionId)),
            StorageFile.ReadText(temp.Store.SessionCsvPath(sessionId)),
            StorageFile.ReadText(temp.Store.MetricsCsvPath(sessionId)),
            StorageFile.ReadText(temp.Store.PartCsvPath(sessionId, 0)),
            TempStore.Hash(temp.Store.ReadRawMerged(sessionId)!));
    }

    private static string Gunzip(byte[] compressed)
    {
        using MemoryStream input = new(compressed);
        using GZipStream gzip = new(input, CompressionMode.Decompress);
        using StreamReader reader = new(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>같은 sessionId를 두고 두 프로젝트가 동시에 첫 저장을 시도하면 정확히 한 쪽만 성공한다.</summary>
    [Fact]
    public async Task SavePartFiles_ConcurrentFirstSave_OnlyOneProjectWins()
    {
        using TempStore temp = new();
        using ManualResetEventSlim start = new(false);

        bool Save(string project)
        {
            UploadBatch batch = temp.NewBatch(AlphaSession, project);
            start.Wait();
            try
            {
                temp.Store.SavePartFiles(batch, rawBody: null, rawBodyIsGzip: false);
                return true;
            }
            catch (SessionOwnershipException)
            {
                return false;
            }
        }

        Task<bool>[] saves = { Task.Run(() => Save(TempStore.ProjectAlpha)), Task.Run(() => Save(TempStore.ProjectBeta)) };
        start.Set();
        bool[] results = await Task.WhenAll(saves);

        Assert.Equal(1, results.Count(won => won));
        Assert.Equal(1, results.Count(won => !won));

        SessionMeta? meta = temp.Store.ReadMeta(AlphaSession);
        Assert.NotNull(meta);
        Assert.Contains(meta!.Project, new[] { TempStore.ProjectAlpha, TempStore.ProjectBeta });
        Assert.Single(Directory.GetFiles(temp.Store.SessionsDirectory, AlphaSession + ".p*.csv"));
    }

    /// <summary>같은 프로젝트가 같은 파트를 다시 보내면 예외 없이 새 내용으로 교체된다.</summary>
    [Fact]
    public void SavePartFiles_SameProjectResend_ReplacesPartRows()
    {
        using TempStore temp = new();
        temp.Publish(temp.NewBatch(AlphaSession, TempStore.ProjectAlpha, 0, new[] { TempStore.Entry("first-run") }));
        temp.Publish(temp.NewBatch(AlphaSession, TempStore.ProjectAlpha, 0, new[] { TempStore.Entry("second-run") }));

        string merged = StorageFile.ReadText(temp.Store.SessionCsvPath(AlphaSession));
        Assert.DoesNotContain("first-run", merged);
        Assert.Contains("second-run", merged);
        Assert.Equal(2, CsvText.ParseRows(merged).Count);
    }

    public static TheoryData<string> ForeignProjects => new()
    {
        TempStore.ProjectBeta,
        string.Empty,
    };

    /// <summary>
    /// 다른 프로젝트(또는 공용) 배치가 기존 세션에 오면 거부하고,
    /// 메타·통합 CSV·지표·파트·raw 바이트가 전부 그대로 남아야 한다.
    /// </summary>
    [Theory]
    [MemberData(nameof(ForeignProjects))]
    public void SavePartFiles_ForeignProjectBatch_ThrowsAndKeepsBytes(string project)
    {
        using TempStore temp = new();
        SeedOwnedSession(temp, AlphaSession, TempStore.ProjectAlpha);
        Snapshot before = Snapshot.Of(temp, AlphaSession);

        UploadBatch intruder = temp.NewBatch(AlphaSession, project, 1);

        SessionOwnershipException ex = Assert.Throws<SessionOwnershipException>(
            () => temp.Store.SavePartFiles(intruder, Encoding.UTF8.GetBytes("{\"seed\":\"beta\"}"), false));
        Assert.Equal(AlphaSession, ex.SessionId);

        Assert.Equal(before.Meta, StorageFile.ReadText(temp.Store.MetaPath(AlphaSession)));
        Assert.Equal(before.MergedCsv, StorageFile.ReadText(temp.Store.SessionCsvPath(AlphaSession)));
        Assert.Equal(before.Metrics, StorageFile.ReadText(temp.Store.MetricsCsvPath(AlphaSession)));
        Assert.Equal(before.Part0, StorageFile.ReadText(temp.Store.PartCsvPath(AlphaSession, 0)));
        Assert.Equal(before.RawHash, TempStore.Hash(temp.Store.ReadRawMerged(AlphaSession)!));
        Assert.False(File.Exists(temp.Store.PartCsvPath(AlphaSession, 1)));
    }

    /// <summary>프로젝트 없이(공용) 만들어진 세션에는 명명 프로젝트 배치를 받을 수 없다.</summary>
    [Fact]
    public void SavePartFiles_PublicSessionRejectsNamedProject()
    {
        using TempStore temp = new();
        temp.Publish(temp.NewBatch(PublicSession, string.Empty, 0));

        UploadBatch intruder = temp.NewBatch(PublicSession, TempStore.ProjectAlpha, 1);

        Assert.Throws<SessionOwnershipException>(() => temp.Store.SavePartFiles(intruder, null, false));
        Assert.False(File.Exists(temp.Store.PartCsvPath(PublicSession, 1)));
    }

    /// <summary>공용 세션에 같은 공용 배치를 계속 보내는 것은 정상(멱등)이다.</summary>
    [Fact]
    public void SavePartFiles_PublicSessionAcceptsPublicBatch()
    {
        using TempStore temp = new();
        temp.Publish(temp.NewBatch(PublicSession, string.Empty, 0));
        temp.Publish(temp.NewBatch(PublicSession, string.Empty, 1));

        Assert.Equal(2, Directory.GetFiles(temp.Store.SessionsDirectory, PublicSession + ".p*.csv").Length);
    }

    /// <summary>파트 파일은 있는데 메타가 없거나 깨져 있으면 소유권을 확인할 수 없어 거부한다.</summary>
    [Theory]
    [InlineData("{ broken json")]
    [InlineData("null")]
    public void SavePartFiles_CorruptMeta_Throws(string metaJson)
    {
        using TempStore temp = new();
        SeedOwnedSession(temp, AlphaSession, TempStore.ProjectAlpha);
        StorageFile.WriteAtomicText(temp.Store.MetaPath(AlphaSession), metaJson, TempStore.PlainUtf8);

        UploadBatch next = temp.NewBatch(AlphaSession, TempStore.ProjectAlpha, 1);

        Assert.Throws<SessionOwnershipException>(() => temp.Store.SavePartFiles(next, null, false));
        Assert.Null(temp.Store.ReadMeta(AlphaSession));
    }

    /// <summary>메타만 사라지고 파트가 남아 있는 세션도 같은 이유로 거부한다.</summary>
    [Fact]
    public void SavePartFiles_MissingMetaWithParts_Throws()
    {
        using TempStore temp = new();
        SeedOwnedSession(temp, AlphaSession, TempStore.ProjectAlpha);
        File.Delete(temp.Store.MetaPath(AlphaSession));

        UploadBatch next = temp.NewBatch(AlphaSession, TempStore.ProjectAlpha, 1);

        Assert.Throws<SessionOwnershipException>(() => temp.Store.SavePartFiles(next, null, false));
        Assert.True(File.Exists(temp.Store.PartCsvPath(AlphaSession, 0)));
    }

    /// <summary>abc와 abc.prod는 저장·병합·raw 조회·삭제에서 서로 간섭하지 않는다.</summary>
    [Fact]
    public void SessionIds_SharingPrefix_DoNotInterfere()
    {
        using TempStore temp = new();
        UploadBatch plain = temp.NewBatch("abc", TempStore.ProjectAlpha, 0, new[] { TempStore.Entry("row-plain") });
        plain.Metrics = new[] { new MetricSample { Key = "plain_only", Count = 1L, Sum = 0.0 } };
        temp.Publish(plain, "{\"which\":\"plain\"}");

        UploadBatch dotted = temp.NewBatch("abc.prod", TempStore.ProjectAlpha, 0, new[] { TempStore.Entry("row-dotted") });
        dotted.Metrics = new[] { new MetricSample { Key = "dotted_only", Count = 2L, Sum = 0.0 } };
        temp.Publish(dotted, "{\"which\":\"dotted\"}");

        string plainCsv = StorageFile.ReadText(temp.Store.SessionCsvPath("abc"));
        string dottedCsv = StorageFile.ReadText(temp.Store.SessionCsvPath("abc.prod"));
        Assert.Contains("row-plain", plainCsv);
        Assert.DoesNotContain("row-dotted", plainCsv);
        Assert.Contains("row-dotted", dottedCsv);
        Assert.DoesNotContain("row-plain", dottedCsv);
        Assert.Equal(2, CsvText.ParseRows(plainCsv).Count);
        Assert.Equal(2, CsvText.ParseRows(dottedCsv).Count);

        Assert.Contains("\"plain\"", Gunzip(temp.Store.ReadRawMerged("abc")!));
        Assert.DoesNotContain("dotted", Gunzip(temp.Store.ReadRawMerged("abc")!));
        Assert.Contains("\"dotted\"", Gunzip(temp.Store.ReadRawMerged("abc.prod")!));

        Assert.Contains("plain_only", StorageFile.ReadText(temp.Store.MetricsCsvPath("abc")));
        Assert.DoesNotContain("dotted_only", StorageFile.ReadText(temp.Store.MetricsCsvPath("abc")));

        Assert.True(temp.Store.DeleteSessionFiles("abc") > 0);

        Assert.False(temp.Store.SessionExists("abc"));
        Assert.False(File.Exists(temp.Store.MetaPath("abc")));
        Assert.True(temp.Store.SessionExists("abc.prod"));
        Assert.True(File.Exists(temp.Store.MetaPath("abc.prod")));
        Assert.True(File.Exists(temp.Store.PartCsvPath("abc.prod", 0)));
        Assert.True(File.Exists(temp.Store.MetricsCsvPath("abc.prod")));
        Assert.Contains("row-dotted", StorageFile.ReadText(temp.Store.SessionCsvPath("abc.prod")));
        Assert.Contains("dotted", Gunzip(temp.Store.ReadRawMerged("abc.prod")!));
    }

    public static TheoryData<string> ReservedSessionIds => new()
    {
        "CON",
        "con.txt",
        "nul",
        "NUL",
        "PRN",
        "COM1",
        "LPT9.txt",
        "abc.metrics",
        "abc.p0001",
        "abc.p123456",
    };

    /// <summary>Windows 예약명과 저장 파일명 형태로 보이는 ID는 모두 거부한다.</summary>
    [Theory]
    [MemberData(nameof(ReservedSessionIds))]
    public void IsValidSessionId_RejectsReservedNames(string sessionId)
    {
        Assert.False(CsvSessionStore.IsValidSessionId(sessionId));
    }

    /// <summary>정상적인 세션 ID는 통과한다.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("abc.prod")]
    [InlineData("Session-01_2")]
    [InlineData("a")]
    public void IsValidSessionId_AcceptsOrdinaryNames(string sessionId)
    {
        Assert.True(CsvSessionStore.IsValidSessionId(sessionId));
    }

    /// <summary>거부되는 ID는 저장 시도 자체도 ArgumentException으로 막힌다.</summary>
    [Theory]
    [MemberData(nameof(ReservedSessionIds))]
    public void SavePartFiles_RejectsReservedSessionIds(string sessionId)
    {
        using TempStore temp = new();
        UploadBatch batch = temp.NewBatch(sessionId, TempStore.ProjectAlpha);

        Assert.Throws<ArgumentException>(() => temp.Store.SavePartFiles(batch, null, false));
        Assert.Empty(Directory.GetFiles(temp.Store.SessionsDirectory));
    }

    /// <summary>
    /// 파싱되지 않는 타임스탬프에 쉼표·따옴표·개행이 섞여도 CSV 행은 7열로 복원되어야 한다.
    /// 통합 CSV를 CsvText로 다시 읽어 열 수와 값을 확인한다.
    /// </summary>
    [Fact]
    public void SavePartFiles_EscapesUnparseableTimestamps()
    {
        using TempStore temp = new();
        string[] weird =
        {
            "not-a-time, with \"quotes\"",
            "multi\nline,value",
            "2024-06-01 10:00:00\r, trailing-cr",
        };
        UploadBatch batch = temp.NewBatch(AlphaSession, TempStore.ProjectAlpha, 0, new[]
        {
            TempStore.Entry("m0", timestampUtc: weird[0]),
            TempStore.Entry("m1", timestampUtc: weird[1]),
            TempStore.Entry("m2", timestampUtc: weird[2]),
            TempStore.Entry("m3", timestampUtc: "2024-06-01T10:00:04.000Z"),
        });
        temp.Publish(batch);

        List<string[]> rows = CsvText.ParseRows(StorageFile.ReadText(temp.Store.SessionCsvPath(AlphaSession)));
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row => Assert.Equal(7, row.Length));

        Assert.Equal(weird[0], rows[1][0]);
        Assert.Equal("multi\nline,value", rows[2][0]);
        Assert.Equal("2024-06-01 10:00:00\n, trailing-cr", rows[3][0]);
        Assert.Equal("2024-06-01 10:00:04.000", rows[4][0]);
        Assert.Equal(new[] { "Info", "Test", "Main", "m1", string.Empty, string.Empty }, rows[2][1..]);
    }

    /// <summary>
    /// 읽어 열던 핸들이 있는 동안 원자적 교체 쓰기가 성공해야 한다(FileShare.Delete).
    /// 예전 핸들은 옛 내용을, 새로 연 핸들은 새 내용을 본다.
    /// </summary>
    [Fact]
    public void WriteAtomicText_SucceedsWhileFileIsOpen()
    {
        using TempStore temp = new();
        string path = temp.RootOf("atomic/notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        StorageFile.WriteAtomicText(path, "old-content", TempStore.PlainUtf8);

        using FileStream held = StorageFile.OpenRead(path);
        StorageFile.WriteAtomicText(path, "new-content-and-more", TempStore.PlainUtf8);

        using StreamReader heldReader = new(held, Encoding.UTF8);
        Assert.Equal("old-content", heldReader.ReadToEnd());
        Assert.Equal("new-content-and-more", StorageFile.ReadText(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    /// <summary>여러 writer가 같은 파일을 교체 써도 임시 파일 충돌 없이 전부 성공한다.</summary>
    [Fact]
    public async Task WriteAtomicText_ConcurrentWriters_AllSucceed()
    {
        using TempStore temp = new();
        string path = temp.RootOf("atomic/contended.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        StorageFile.WriteAtomicText(path, "initial", TempStore.PlainUtf8);

        const int Writers = 8;
        const int Rounds = 10;
        string[] payloads = Enumerable.Range(0, Writers).Select(i => "writer-" + i).ToArray();
        Task[] jobs = new Task[Writers];
        for (int i = 0; i < Writers; i++)
        {
            string payload = payloads[i];
            jobs[i] = Task.Run(() =>
            {
                for (int round = 0; round < Rounds; round++)
                {
                    StorageFile.WriteAtomicText(path, payload + "-" + round, TempStore.PlainUtf8);
                }
            });
        }

        await Task.WhenAll(jobs);

        string final = StorageFile.ReadText(path);
        Assert.Contains(payloads, payload => final.StartsWith(payload + "-", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    /// <summary>project 열이 없던 11열 요약 CSV를 그대로 읽고 프로젝트는 빈 값으로 처리한다.</summary>
    [Fact]
    public void SessionSummary_ReadsLegacyElevenColumnRows()
    {
        using TempStore temp = new();
        string csv = string.Join("\r\n", new[]
        {
            "session_id,date_utc,duration_sec,ended_cleanly,total,warnings,errors,exceptions,is_editor,platform,app_version",
            "legacy01,2024-05-04 08:30:00,12.5,true,42,3,1,0,false,Standalone,0.9.0",
        }) + "\r\n";
        StorageFile.WriteAtomicText(Path.Combine(temp.Summary.SummaryDirectory, "2024-05.csv"), csv, TempStore.PlainUtf8);

        List<SessionRow> rows = temp.Summary.GetMonthSessions("2024-05");

        SessionRow row = Assert.Single(rows);
        Assert.Equal("legacy01", row.SessionId);
        Assert.Equal(string.Empty, row.Project);
        Assert.Equal(42, row.Total);
        Assert.Equal(12.5, row.DurationSec);
        Assert.True(row.EndedCleanly);
        Assert.Equal("Standalone", row.Platform);
        MonthInfo month = Assert.Single(temp.Summary.ListMonths());
        Assert.Equal("2024-05", month.Month);
        Assert.Equal(1, month.Sessions);
        Assert.Equal(42, month.Total);
        Assert.Equal(3, month.Warnings);
    }

    /// <summary>같은 sessionId가 두 요약 파일에 흩어져 있으면 최신 월(yyyy-MM 내림차순) 행을 돌려준다.</summary>
    [Fact]
    public void FindSession_AcrossMonths_PicksNewestMonth()
    {
        using TempStore temp = new();
        temp.Summary.RestoreRow(new SessionRow
        {
            SessionId = "shared01",
            Project = TempStore.ProjectAlpha,
            DateUtc = "2024-05-20 09:00:00",
            Total = 10,
        });
        temp.Summary.RestoreRow(new SessionRow
        {
            SessionId = "shared01",
            Project = TempStore.ProjectBeta,
            DateUtc = "2024-06-02 09:00:00",
            Total = 20,
        });

        (string Month, SessionRow Row)? found = temp.Summary.FindSession("shared01");

        Assert.NotNull(found);
        Assert.Equal("2024-06", found!.Value.Month);
        Assert.Equal(TempStore.ProjectBeta, found.Value.Row.Project);
        Assert.Equal(20, found.Value.Row.Total);
        Assert.Equal(new[] { "2024-06", "2024-05" }, temp.Summary.ListMonths().Select(info => info.Month));
    }

    /// <summary>요약 행이 없어도 저장된 세션에서 요약 계산해 FindSession이 찾도록 만든다.</summary>
    [Fact]
    public void UpsertSession_ComputesRowFromStoredSession()
    {
        using TempStore temp = new();
        SeedOwnedSession(temp, AlphaSession, TempStore.ProjectAlpha);

        UploadSummary? summary = temp.Summary.UpsertSession(AlphaSession, temp.Store);

        Assert.NotNull(summary);
        Assert.Equal(2, summary!.Total);
        Assert.Equal(1, summary.Warnings);
        Assert.Equal("2024-06", summary.Month);
        (string Month, SessionRow Row)? found = temp.Summary.FindSession(AlphaSession);
        Assert.Equal("2024-06", found!.Value.Month);
        Assert.Equal(TempStore.ProjectAlpha, found.Value.Row.Project);
    }
}
