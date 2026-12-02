using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// SessionTrash의 이동·목록·복원 회귀 테스트.
/// 세션 파일(sessions·raw)과 요약 행이 실제로 옮겨지고 되돌아오는지, 없는 ID와 재생성된 ID에서
/// 어떤 결과를 돌려주는지 본다(복원 반환형은 TrashRestoreResult).
/// </summary>
public sealed class SessionTrashTests
{
    private const string Session = "trash-0001";
    private const string ItemFile = "trash.json";

    /// <summary>지표와 원문을 실은 배치를 저장·병합하고 요약 행까지 기록한다.</summary>
    private static void Publish(TempStore temp, string sessionId, string message, string rawText)
    {
        UploadBatch batch = temp.NewBatch(sessionId, TempStore.ProjectAlpha, 0, new[]
        {
            TempStore.Entry(message),
            TempStore.Entry(message + "-warn", "Warning"),
        });
        batch.Metrics = new[] { new MetricSample { Key = "moves", Count = 4L, Sum = 2.0 } };
        temp.Publish(batch, rawText);
        temp.Summary.UpsertSession(sessionId, temp.Store);
    }

    private static string ItemDirectory(TempStore temp, string sessionId) =>
        Path.Combine(temp.RootPath, "trash", sessionId);

    /// <summary>휴지통 폴더에 들어간 세션 파일 수(trash.json 제외).</summary>
    private static int MovedFileCount(string itemDirectory) =>
        Directory.GetFiles(itemDirectory, "*", SearchOption.AllDirectories).Length - 1;

    /// <summary>세션 파일과 요약 행을 휴지통으로 옮겼다 되돌린다.</summary>
    [Fact]
    public void MoveToTrash_ThenRestore_RoundTripsFilesAndSummaryRow()
    {
        using TempStore temp = new();
        temp.Options.TrashRetentionDays = 5;
        Publish(temp, Session, "alpha", "{\"evt\":\"raw\"}");

        string mergedCsv = StorageFile.ReadText(temp.Store.SessionCsvPath(Session));
        string rawHash = TempStore.Hash(temp.Store.ReadRawMerged(Session)!);
        string metaJson = StorageFile.ReadText(temp.Store.MetaPath(Session));

        SessionTrash trash = new(temp.Options, temp.Store, temp.Summary);

        Assert.True(trash.MoveToTrash(Session));
        Assert.False(temp.Store.SessionExists(Session));
        Assert.False(temp.Store.HasSessionFiles(Session));
        Assert.Null(temp.Summary.FindSession(Session));

        string itemDirectory = ItemDirectory(temp, Session);
        Assert.True(File.Exists(Path.Combine(itemDirectory, ItemFile)));
        TrashItem item = Assert.Single(trash.List(), entry => entry.SessionId == Session);
        Assert.Equal(MovedFileCount(itemDirectory), item.Files);
        Assert.Equal(5, item.Files);
        Assert.NotNull(item.Row);
        Assert.Equal(TempStore.ProjectAlpha, item.Row!.Project);
        Assert.Equal(5d, Math.Round((item.PurgeAtUtc - item.DeletedUtc).TotalDays));
        Assert.Equal(mergedCsv, StorageFile.ReadText(Path.Combine(itemDirectory, "sessions", Session + ".csv")));

        Assert.Equal(TrashRestoreResult.Restored, trash.Restore(Session));

        Assert.True(temp.Store.SessionExists(Session));
        Assert.Equal(mergedCsv, StorageFile.ReadText(temp.Store.SessionCsvPath(Session)));
        Assert.Equal(metaJson, StorageFile.ReadText(temp.Store.MetaPath(Session)));
        Assert.Equal(rawHash, TempStore.Hash(temp.Store.ReadRawMerged(Session)!));
        Assert.Equal(2, temp.Store.ReadSessionEntries(Session)!.Count);
        Assert.False(Directory.Exists(itemDirectory));
        Assert.Empty(trash.List());

        (string Month, SessionRow Row)? found = temp.Summary.FindSession(Session);
        Assert.NotNull(found);
        Assert.Equal("2024-06", found!.Value.Month);
        Assert.Equal(TempStore.ProjectAlpha, found.Value.Row.Project);
        Assert.Equal(2, found.Value.Row.Total);
        Assert.Equal(1, found.Value.Row.Warnings);
    }

    /// <summary>없는 ID는 이동 실패(false), 복원 실패(NotFound)다.</summary>
    [Fact]
    public void MoveToTrash_UnknownSession_FailsAndRestoreIsNotFound()
    {
        using TempStore temp = new();
        SessionTrash trash = new(temp.Options, temp.Store, temp.Summary);

        Assert.False(trash.MoveToTrash("ghost-0001"));
        Assert.Equal(TrashRestoreResult.NotFound, trash.Restore("ghost-0001"));
        Assert.Empty(trash.List());
        Assert.False(trash.Purge("ghost-0001"));
    }

    /// <summary>휴지통에 있는 ID로 새 세션이 만들어진 뒤 복원하면 Conflict이고, 양쪽 데이터가 남는다.</summary>
    [Fact]
    public void Restore_AfterSessionRecreated_ConflictsAndKeepsBothCopies()
    {
        using TempStore temp = new();
        Publish(temp, Session, "first-run", "{\"run\":\"first\"}");
        SessionTrash trash = new(temp.Options, temp.Store, temp.Summary);

        Assert.True(trash.MoveToTrash(Session));
        Publish(temp, Session, "second-run", "{\"run\":\"second\"}");

        Assert.Equal(TrashRestoreResult.Conflict, trash.Restore(Session));

        string activeCsv = StorageFile.ReadText(temp.Store.SessionCsvPath(Session));
        Assert.Contains("second-run", activeCsv);
        Assert.DoesNotContain("first-run", activeCsv);

        string itemDirectory = ItemDirectory(temp, Session);
        TrashItem item = Assert.Single(trash.List(), entry => entry.SessionId == Session);
        Assert.Equal(Session, item.SessionId);
        Assert.True(item.Files > 0);
        Assert.True(MovedFileCount(itemDirectory) > 0);
        Assert.Contains("first-run", StorageFile.ReadText(Path.Combine(itemDirectory, "sessions", Session + ".p0000.csv")));
        Assert.True(File.Exists(Path.Combine(itemDirectory, "raw", Session + ".p0000.jsonl.gz")));

        Assert.True(trash.Purge(Session));
        Assert.False(Directory.Exists(itemDirectory));
        Assert.Contains("second-run", StorageFile.ReadText(temp.Store.SessionCsvPath(Session)));
        Assert.NotNull(temp.Summary.FindSession(Session));
    }

    /// <summary>같은 세션을 두 번 지우면(다시 업로드 후 삭제) 휴지통 항목은 최신본 하나로 남는다.</summary>
    [Fact]
    public void MoveToTrash_TwiceForSameSession_KeepsSingleItem()
    {
        using TempStore temp = new();
        Publish(temp, Session, "first-run", "{\"run\":\"first\"}");
        SessionTrash trash = new(temp.Options, temp.Store, temp.Summary);
        Assert.True(trash.MoveToTrash(Session));
        Publish(temp, Session, "second-run", "{\"run\":\"second\"}");

        Assert.True(trash.MoveToTrash(Session));

        TrashItem item = Assert.Single(trash.List(), entry => entry.SessionId == Session);
        Assert.Equal(Session, item.SessionId);
        Assert.False(temp.Store.HasSessionFiles(Session));
        Assert.Equal(TrashRestoreResult.Restored, trash.Restore(Session));
        Assert.Contains("second-run", StorageFile.ReadText(temp.Store.SessionCsvPath(Session)));
    }

    /// <summary>휴지통을 비우면 항목 수가 반환되고 활성 세션 파일은 건드리지 않는다.</summary>
    [Fact]
    public void PurgeAll_EmptiesTrashOnly()
    {
        using TempStore temp = new();
        Publish(temp, "trash-a", "a-message", "{\"which\":\"a\"}");
        Publish(temp, "trash-b", "b-message", "{\"which\":\"b\"}");
        Publish(temp, "keep-me", "keep-message", "{\"which\":\"keep\"}");
        SessionTrash trash = new(temp.Options, temp.Store, temp.Summary);
        Assert.True(trash.MoveToTrash("trash-a"));
        Assert.True(trash.MoveToTrash("trash-b"));

        Assert.Equal(2, trash.PurgeAll());

        Assert.Empty(trash.List());
        Assert.True(temp.Store.SessionExists("keep-me"));
        Assert.False(temp.Store.SessionExists("trash-b"));
    }
}
