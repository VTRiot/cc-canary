using System.Text;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;

namespace CcCanary.Service.Tests;

// 1.6.0: a record as 1.5.4 wrote it (Japanese roles and outcomes in the file) is read as it is, and shown in English.
public class History154EnglishTests
{
    private const string Record = """
        {"format":1,"id":"0123456789abcdef0123456789abcdef","startedAt":"2026-12-20T10:00:00+00:00","savedAt":"2026-12-20T10:05:00+00:00","endedAt":"2026-12-20T10:05:00+00:00",
         "places":["D:\\work","E:\\data"],
         "verdicts":[{"kind":"AI","name":"claude.exe"},{"kind":"Unknown","name":"WSL の受け渡し役（DllHost.exe）"},{"kind":"Unknown","name":null}],
         "chains":[[{"name":"WSL の受け渡し役（DllHost.exe）","pid":10,"passed":null}]],
         "parties":[
          {"name":"a.exe","pid":1,"startedAt":"2026-12-20T09:00:00+00:00","role":"主","frozen":false,"everFrozen":true,"outcome":"終了した"},
          {"name":"b.exe","pid":2,"startedAt":"2026-12-20T09:00:00+00:00","role":"候補","frozen":false,"everFrozen":true,"outcome":"解凍した"},
          {"name":"c.exe","pid":3,"startedAt":"2026-12-20T09:00:00+00:00","role":"元のエージェント","frozen":false,"everFrozen":false,"outcome":"もう居ない"},
          {"name":"d.exe","pid":4,"startedAt":"2026-12-20T09:00:00+00:00","role":"登録のエージェント","frozen":false,"everFrozen":false,"outcome":"止めないまま承知した"},
          {"name":"e.exe","pid":5,"startedAt":"2026-12-20T09:00:00+00:00","role":"子孫","frozen":true,"everFrozen":true,"outcome":null}],
         "omitted":0,"acknowledged":true,"awaitingAck":false,"personActed":true}
        """;

    // kana, CJK ideographs, CJK punctuation and full width forms
    private static bool Japanese(char c) => (int)c is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x9FFF or >= 0xFF00 and <= 0xFFEF;

    [Fact]
    public void A_1_5_4_record_is_shown_in_English()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        Directory.CreateDirectory(dir);
        var at = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        File.WriteAllBytes(Path.Combine(dir, HistoryStore.FileNameOf(at, "0123456789abcdef0123456789abcdef")), Encoding.UTF8.GetBytes(Record));
        var response = HistoryReading.Read(dir, null, at.AddDays(1));
        Assert.Equal((1, 0), (response.Items.Count, response.Unreadable));

        using var _ = Words.Use(UiLanguage.English);
        var vm = HistoryViewModel.From(new HistoryScreenState(HistoryOutcomeKind.Ok, response), null, TimeZoneInfo.Utc);
        var row = Assert.Single(vm.Rows);
        Assert.Equal("D:\\work and 1 more", row.Place);
        Assert.Equal("AI agent (claude.exe), AI or script unknown (WSL relay (DllHost.exe)), Unknown", row.Verdict);
        Assert.Equal("Ended: 1, Unfrozen: 1, Already gone: 1, Continued without freezing: 1, Not handled yet (frozen): 1 (ended 10:05)", row.End);
        var said = new[] { vm.Status, vm.LastDetection, vm.Range, vm.WatchedProblem, vm.Empty, vm.NotShownLine, vm.UnreadableLine, vm.GapLine, vm.ReadAt, row.When, row.Resumed, row.Place, row.Verdict, row.End }
            .Concat(vm.Days.SelectMany(d => d.Extra.Append(d.Main).Append(d.Watched)));
        Assert.DoesNotContain(said, s => s is not null && s.Any(Japanese));
    }
}
