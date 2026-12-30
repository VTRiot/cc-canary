using System.Text.Json;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Tray;

/// <summary>1.4.1: a decoy that was only opened for writing is not called deleted (the access, the watch's count, the words, the answer on the pipe, the history's words).</summary>
public class OpenedOnlyViewTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 11, 52, 0, TimeSpan.Zero);

    private static LockBreak Break(bool provided, uint? access) => new("x", 1, 3, 0, 0, provided, access, null, 0);

    [Theory]
    [InlineData(true, 0x12019Fu, true)]     // generic read + write as mapped
    [InlineData(true, 0x120116u, true)]     // generic write as mapped
    [InlineData(true, 0x2u, true)]
    [InlineData(true, 0x4u, true)]
    [InlineData(true, 0x40000000u, true)]
    [InlineData(true, 0xC0000000u, true)]
    [InlineData(true, 0x13019Fu, false)]    // + DELETE
    [InlineData(true, 0x10000u, false)]     // delete / rename alone
    [InlineData(true, 0x1F01FFu, false)]    // all access
    [InlineData(true, 0x10000000u | 0x2u, false)]   // GENERIC_ALL
    [InlineData(true, 0x02000000u | 0x2u, false)]   // MAXIMUM_ALLOWED
    [InlineData(true, 0x40000u | 0x2u, false)]      // WRITE_DAC
    [InlineData(true, 0x80000u | 0x2u, false)]      // WRITE_OWNER
    [InlineData(true, 0x40u | 0x2u, false)]         // FILE_DELETE_CHILD
    [InlineData(true, 0x120089u, false)]    // reading only
    [InlineData(true, 0x100u, false)]       // attributes only
    [InlineData(true, 0u, false)]
    [InlineData(false, 0x2u, false)]        // the OS gave no access
    public void Only_a_write_without_delete_is_an_open_for_writing(bool provided, uint access, bool expected) =>
        Assert.Equal(expected, Break(provided, access).IsWriteOpenOnly);

    [Fact]
    public void No_access_at_all_is_not_known() => Assert.False(Break(true, null).IsWriteOpenOnly);

    [Theory]
    [InlineData(RingSource.Lock, 0x2u, 0)]
    [InlineData(RingSource.Lock, 0x10000u, 1)]
    [InlineData(RingSource.Lock, null, 1)]
    [InlineData(RingSource.Change, null, 1)]
    [InlineData(RingSource.ChangeFailure, null, 1)]
    public void The_watch_counts_everything_else_that_reaches_it_the_follow_ups_too(RingSource source, uint? access, int counted)
    {
        using var t = new Decoys.TempDir();
        var ledger = new DecoyLedger(DecoyLedger.CurrentFormat, t.Path, [new LedgerEntry("a.txt", DecoyKind.HeadFile, 1, "AA", T0)]);
        var count = new GenerationCounter();
        var watch = new DecoyWatch(t.Path, ledger) { NotOpenOnly = count };
        var lk = source == RingSource.Lock ? Break(true, access) : null;
        watch.Note(source, "a", 1, lk, null, null);
        Assert.Equal(counted, count.Value);
        watch.Note(source, "b", 2, lk, null, null);   // while the first is open
        Assert.Equal(2 * counted, count.Value);
        Assert.Equal(0, watch.Current!.NotOpenOnlyBefore);
    }

    private static StatusResponse Status(bool? opened, ServiceCondition condition = ServiceCondition.Alert, params StoppedParty[] rows) =>
        new(OverallState.S5Alert, condition, TrayIcon.Alert, [], "1.4.1", T0, rows, "Unique", OpenedOnly: opened);

    private static readonly StoppedParty Party = new("powershell.exe", 7, T0, "実行元", true);

    private static DetectionViewModel View(StatusResponse r) => DetectionViewModel.From(DetectionFactsReader.From(r), TimeZoneInfo.Utc);

    [Fact]
    public void Opened_only_changes_the_head_and_the_advice()
    {
        var vm = View(Status(true, rows: Party));
        Assert.StartsWith("カナリアが、書き込みもできる形で開かれました。", vm.StopLine);
        Assert.DoesNotContain("削除を検知", vm.StopLine);
        Assert.Equal("自分で開いただけなら「誤報なのでフリーズを解除する」を選んでください。「終了する」は、フリーズの対象を全部終わらせます", vm.RecommendLine);
    }

    [Fact]
    public void Opened_only_names_no_deleter_when_the_culprit_is_not_known()
    {
        var opened = View(Status(true, rows: Party) with { Attribution = "Unknown" });
        var deleted = View(Status(null, rows: Party) with { Attribution = "Unknown" });
        Assert.StartsWith("カナリアを開いた相手は特定できておりません。", opened.AttributionLine);
        Assert.DoesNotContain("削除の主", opened.AttributionLine);
        Assert.StartsWith("削除の主は特定できておりません。", deleted.AttributionLine);
        // What follows the first sentence is the same for both.
        string o = opened.AttributionLine!, d = deleted.AttributionLine!;
        Assert.Equal(d[d.IndexOf('。')..], o[o.IndexOf('。')..]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void Without_it_the_words_are_the_ones_of_a_deletion(bool? opened)
    {
        var vm = View(Status(opened, rows: Party));
        Assert.StartsWith("カナリアの削除を検知しました。", vm.StopLine);
        Assert.Equal("プロセスの終了を推奨します", vm.RecommendLine);
    }

    [Fact]
    public void Facts_kept_while_the_service_is_confirming_stop_saying_it_when_the_answer_does()
    {
        var memory = new DetectionMemory();
        memory.Take(new StatusReadResult(StatusReadKind.Ok, Status(true, rows: Party), ""));
        memory.Take(new StatusReadResult(StatusReadKind.Ok, Status(true, ServiceCondition.Confirming), ""));
        Assert.StartsWith(DetectionViewModel.OpenedHead, memory.View(TimeZoneInfo.Utc).StopLine);
        memory.Take(new StatusReadResult(StatusReadKind.Ok, Status(null, ServiceCondition.Confirming), ""));
        Assert.StartsWith("カナリアの削除を検知しました。", memory.View(TimeZoneInfo.Utc).StopLine);
    }

    private sealed record OldAnswer(string ServiceVersion, string? Attribution);   // what a screen without the item reads

    [Fact]
    public void The_item_is_left_out_when_not_set_and_an_older_screen_reads_an_answer_that_has_it()
    {
        Assert.DoesNotContain("penedOnly", JsonSerializer.Serialize(Status(null), IpcProtocol.Json));
        string with = JsonSerializer.Serialize(Status(true), IpcProtocol.Json);
        Assert.Contains("penedOnly", with);
        Assert.Equal("1.4.1", JsonSerializer.Deserialize<OldAnswer>(with, IpcProtocol.Json)!.ServiceVersion);
        Assert.Null(JsonSerializer.Deserialize<StatusResponse>(JsonSerializer.Serialize(Status(null), IpcProtocol.Json), IpcProtocol.Json)!.OpenedOnly);
    }

    [Fact]
    public void Cutting_a_long_answer_keeps_it()
    {
        var rows = Enumerable.Range(1, 2000).Select(i => Party with { Pid = i }).ToArray();
        var cut = StatusFit.Fit(Status(true, rows: rows));
        Assert.True(cut.StoppedTotals is { Omitted: > 0 });
        Assert.True(cut.OpenedOnly);
    }
}
