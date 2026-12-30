using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

public class DetectionFactsReaderTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset At = new(2026, 12, 9, 12, 41, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 40, 0, TimeSpan.Zero);

    private static StatusResponse Resp(IReadOnlyList<StoppedParty>? stopped, string? attribution) =>
        new(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "1", At, stopped, attribution);

    private static StoppedParty P(string name, int pid, bool frozen, string? note = null, string role = "主") =>
        new(name, pid, Start, role, frozen, note);

    private static DetectionViewModel Vm(StatusResponse? r) => DetectionViewModel.From(DetectionFactsReader.From(r), Utc);

    [Fact]
    public void NothingHandled_StaysInvestigating()
    {
        Assert.Null(DetectionFactsReader.From(null));
        Assert.Null(DetectionFactsReader.From(Resp(null, null)));
        Assert.Null(DetectionFactsReader.From(Resp([], null)));
        Assert.Equal(DetectionScene.Investigating, Vm(Resp(null, null)).Scene);
    }

    [Fact]
    public void OneFrozen_IsScene06_WithOpponentLine()
    {
        var vm = Vm(Resp([P("python.exe", 4321, true)], "Unique"));
        Assert.Equal(DetectionScene.AllFrozen, vm.Scene);
        Assert.Equal("カナリアの削除を検知しました。対象プロセスはフリーズしております（1 件の全部。12:41 に確認）", vm.StopLine);
        Assert.Equal(["python.exe（PID 4321、開始 12:40、主）　フリーズを確認しました"], vm.Opponents);
        Assert.Null(vm.AttributionLine);
        Assert.Empty(vm.Subjects);
        Assert.Equal("件数不明", vm.CountLine);
        Assert.Equal("囮のほかの削除などの件数は分かりません", vm.ChangeLine);
        Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, "ほかの選び方"], vm.Buttons);
    }

    [Fact]
    public void Several_AllFrozen_CountsEach()
    {
        var vm = Vm(Resp([P("python.exe", 1, true), P("node.exe", 2, true, role: "候補"), P("claude.exe", 3, true, role: "元のエージェント")], "Multiple"));
        Assert.Equal(DetectionScene.AllFrozen, vm.Scene);
        Assert.Contains("3 件の全部", vm.StopLine);
        Assert.Equal(3, vm.Opponents!.Count);
        Assert.Equal("削除の主は 1 つに絞れておりません。候補の全部を対象にしております", vm.AttributionLine);
    }

    [Fact]
    public void NotFrozen_IsScene07_WithSubjectCardAndNote()
    {
        var vm = Vm(Resp([P("python.exe", 1, true), P("sshd.exe", 2, false, "権限が足りません")], "Unique"));
        Assert.Equal(DetectionScene.NotAllStopped, vm.Scene);
        Assert.Equal("カナリアの削除を検知しました。2 件中 1 件のプロセスをフリーズしております（12:41 に確認）。1 件はフリーズを確認できておりません", vm.StopLine);
        var s = Assert.Single(vm.Subjects);
        Assert.Equal("sshd.exe", s.Name);
        Assert.Contains("対象プロセスはフリーズできません", s.Text);
        Assert.Contains("フリーズを確認できておりません（権限が足りません）", vm.Opponents![1]);
        Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, "ほかの選び方"], vm.Buttons);   // B48: 07 also leads to 10 until 09 is built
    }

    [Fact]
    public void NoneFrozen_SaysNoneConfirmed()
    {
        var vm = Vm(Resp([P("a.exe", 1, false), P("b.exe", 2, false)], "Multiple"));
        Assert.Equal("カナリアの削除を検知しました。2 件の相手のどれもフリーズを確認できておりません", vm.StopLine);
        Assert.Null(vm.RecommendLine);
        Assert.Equal(2, vm.Subjects.Count);
    }

    [Fact]
    public void AttributionUnknown_NobodyStopped_SaysSubjectNotIdentified()
    {
        var vm = Vm(Resp([], "Unknown"));
        Assert.Equal("カナリアの削除を検知しました。フリーズできた相手はおりません", vm.StopLine);
        Assert.StartsWith("削除の主は特定できておりません。", vm.AttributionLine);
        Assert.Contains("ほかの処理はフリーズできていないかもしれません", vm.AttributionLine);
        Assert.Empty(vm.Opponents!);
    }

    [Fact]
    public void AttributionUnknown_WithRegisteredAgentsFrozen_ShowsBoth()
    {
        var vm = Vm(Resp([P("claude.exe", 9, true, role: "元のエージェント")], "Unknown"));
        Assert.Equal(DetectionScene.AllFrozen, vm.Scene);
        Assert.StartsWith("削除の主は特定できておりません。", vm.AttributionLine);
        Assert.Single(vm.Opponents!);
    }

    [Fact]
    public void DuplicateProcess_CountsOnce_FrozenWins()
    {
        var vm = Vm(Resp([P("a.exe", 1, false), P("a.exe", 1, true)], "Unique"));
        Assert.Contains("1 件の全部", vm.StopLine);
    }

    [Fact]
    public void NeverSaysProtectedOrStoppedBefore()
    {
        var vm = Vm(Resp([P("a.exe", 1, true), P("b.exe", 2, false, "x")], "Unknown"));
        var all = string.Join("\n", new[] { vm.StopLine, vm.ChangeLine, vm.CountLine, vm.AttributionLine, vm.RecommendLine }.Concat(vm.Opponents!).Concat(vm.Subjects.Select(s => s.Text)));
        Assert.DoesNotContain("守った", all);
        Assert.DoesNotContain("手前で止めた", all);
    }
}
