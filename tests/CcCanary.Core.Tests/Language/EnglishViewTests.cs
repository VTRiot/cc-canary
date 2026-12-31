using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Language;

// 1.6.0: the sentences of the status window, the detection window and the card, in English.
public class EnglishViewTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 31, 12, 41, 7, TimeSpan.Zero);
    private static readonly TimeZoneInfo Tz = TimeZoneInfo.Utc;

    private static StoppedParty Party(string name, string role = "主", bool frozen = true, string? note = null, string? resolution = null) =>
        new(name, 7, T0, role, frozen, note, resolution);

    private static DetectionViewModel View(int found, int frozen, string? attribution = "Unique", bool opened = false, params StoppedParty[] parties) =>
        DetectionViewModel.From(new DetectionFacts(found, frozen, T0, new CountRecord(false, false, 0, 0, null), T0, null, null, [], parties, attribution, OpenedOnly: opened), Tz);

    private static void NoJapanese(params IEnumerable<string?>[] said)
    {
        foreach (var s in said.SelectMany(x => x)) Assert.False(s is not null && Guards.IsJapanese(s), s);
    }

    private static void NoJapanese(DetectionViewModel v) => NoJapanese(
        [v.StopLine, v.ChangeLine, v.CountLine, v.MaxLine, v.ClassificationLine, v.RecommendLine, v.Footnote, v.AttributionLine, v.OmittedLine, v.StaleLine],
        v.Buttons, v.Opponents ?? [], v.Subjects.SelectMany(s => s.Actions.Append(s.Text).Append(s.Name)));

    [Fact]
    public void The_status_window_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        var places = Enum.GetValues<PlaceState>().SelectMany(s => new[] { new PlaceStatus(@"Q:\", s), new PlaceStatus(@"C:\Data", s, 3, 256, T0) }).ToList();
        foreach (var vm in new[]
        {
            StatusViewModel.FromResponse(null, Tz),
            StatusViewModel.FromResponse(new StatusResponse(default, ServiceCondition.Partial, default, places, "1.6.0", T0), Tz),
            StatusViewModel.FromResponse(new StatusResponse(default, ServiceCondition.Watching, default, [], "1.6.0", T0, PasswordSet: false), Tz),
        })
            NoJapanese([vm.Headline, vm.LastCheckedLine, vm.Note, vm.ServiceLine, vm.Guide],
                vm.Rows.SelectMany(r => new[] { r.Name, r.StateName, r.DecoyText, r.CheckedText, r.GapReason }));
        NoJapanese([StatusViewModel.PasswordButton, StatusViewModel.PasswordGuide, StatusViewModel.NoPlaceHeadline, StatusViewModel.PlaceGuide,
            StatusViewModel.RenameNote, StatusViewModel.DriveRootReason(@"Q:\")]);
        Assert.Equal("Drive Q root", StatusViewModel.PlaceName(@"q:\"));
        var one = StatusViewModel.FromResponse(new StatusResponse(default, ServiceCondition.Partial, default, [new PlaceStatus(@"C:\Data", PlaceState.P3PartialGap, 3, 256, T0)], "1.6.0", T0), Tz);
        Assert.Equal(("Partly watched", "Usable decoys: 3/256", "3/256"), (one.Rows[0].StateName, one.Rows[0].GapReason, one.Rows[0].DecoyText));
        Assert.Equal("Service version 1.6.0 (answered at 12:41:07)", one.ServiceLine);
        Assert.Equal("Last checked: 12:41", one.LastCheckedLine);
    }

    [Fact]
    public void The_detection_window_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        var all = View(2, 2);
        Assert.Equal("A decoy was deleted. All 2 processes are frozen (confirmed at 12:41).", all.StopLine);
        Assert.Equal("A decoy was deleted. The process is frozen (1 of 1, confirmed at 12:41).", View(1, 1).StopLine);
        Assert.Equal("A decoy was deleted. Frozen: 1 of 3 processes (confirmed at 12:41). Freeze not confirmed: 2.", View(3, 1).StopLine);
        Assert.Equal("A decoy was deleted. Freeze not confirmed for any process (processes: 2).", View(2, 0).StopLine);
        Assert.Equal("A decoy was opened with write access. No process could be frozen.", View(0, 0, null, true).StopLine);
        Assert.Equal("We recommend ending the process", all.RecommendLine);
        Assert.Equal(["End process (all targeted)", "False alarm: unfreeze", "More options"], all.Buttons);
        Assert.Equal("The process that deleted the decoy has not been identified. Targeted: registered AI agents. Other processes may not be frozen. Check running scripts and terminals, and disconnect the network if needed.",
            View(1, 1, "Unknown", false, Party("a", "登録のエージェント")).AttributionLine);
        foreach (bool opened in new[] { false, true })
        {
            foreach (var (n, m) in new[] { (0, 0), (2, 0), (3, 1), (1, 1) })
                foreach (var a in new[] { null, "Unknown", "Multiple" })
                    foreach (var parties in new StoppedParty[][] { [], [Party("a")], [Party("a", "登録のエージェント")], [Party("a"), Party("b", "登録のエージェント")] })
                        NoJapanese(View(n, m, a, opened, parties));
        }
        var counted = DetectionViewModel.From(new DetectionFacts(1, 1, T0, new CountRecord(true, true, 1200, 1, null), T0, 2500, "cleanup", [], Totals: new StoppedTotals(70, 60, 50, 6)), Tz);
        Assert.Equal("Deletions, moves and changes recorded by 12:41, not counting decoys: 1,199 (attempts: 1,200; failed and not included: 1)", counted.ChangeLine);
        Assert.Equal("Succeeded: 1199 (attempts: 1200, failed: 1)", counted.CountLine);
        NoJapanese(counted);
        NoJapanese(DetectionViewModel.From(new DetectionFacts(1, 1, T0, new CountRecord(true, false, 3, 0, null), T0, null, null, []), Tz));
        NoJapanese(DetectionViewModel.From(new DetectionFacts(1, 1, T0, new CountRecord(false, false, 0, 0, 4), T0, null, null, [], Over: true), Tz));
        NoJapanese(DetectionViewModel.From(null, Tz));
    }

    [Fact]
    public void Opponents_and_those_that_cannot_be_stopped_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        var notes = Enum.GetValues<FreezeVerdict>().Select(v => "not frozen: " + v)
            .Concat(Enum.GetValues<AttachResult>().Select(v => "not put in the job: " + v))
            .Concat(["already ended or cannot be opened", "not frozen: refused by the bench", "the job could not be made", "the freeze call failed",
                "not frozen: an error stopped the answer before it was dealt with", "not frozen: the identity could not be confirmed",
                "the PID now belongs to another process", StopResponder.EndedBeforeFreezeNote, "its threads could not be read, so the freeze is not confirmed",
                "frozen call accepted but a thread was still running", "it is running again (not frozen any more)", "片付けの操作の間に新しい検知が加わった", "unknown words"])
            .ToList();
        var parties = notes.Select(n => Party("x.exe", frozen: false, note: n))
            .Concat(new[] { "候補", "元のエージェント", StopResponder.WslOriginRole, "子孫" }.Select(r => Party(WslRelay.ShownName, r)))
            .Concat(new[] { "終了した", "解凍した", "もう居ない", "止めないまま承知した" }.Select(r => Party("y.exe", resolution: r)))
            .Append(Party("z.exe") with { TerminateOnly = true })
            .ToArray();
        NoJapanese(DetectionViewModel.From(new DetectionFacts(1, 0, T0, default, T0, null, null,
            [.. notes.Select(n => new UnstoppableSubject(WslRelay.ShownName, UnstoppableReason.Unknown, n)),
             .. Enum.GetValues<UnstoppableReason>().Select(r => new UnstoppableSubject("n", r))], parties), Tz));
        Assert.Equal("x.exe (PID 7, started 12:41, Process that touched the decoy) – Freeze not confirmed (Freeze failed / A new detection arrived during cleanup)",
            DetectionViewModel.BuildOpponents([Party("x.exe", frozen: false, note: "the freeze call failed / 片付けの操作の間に新しい検知が加わった")], Tz)[0]);
        Assert.Equal("WSL relay (DllHost.exe) (PID 7, started 12:41, Child process) – Ended",
            DetectionViewModel.BuildOpponents([Party(WslRelay.ShownName, "子孫", resolution: StoppedParty.ResolvedTerminated)], Tz)[0]);
        // a real process name is never translated, Japanese or not
        Assert.StartsWith("掃除.exe (PID 7", DetectionViewModel.BuildOpponents([Party("掃除.exe")], Tz)[0]);
    }

    [Theory]
    [InlineData(DetectionAnswer.Terminate, "End process (all targeted)", ConfirmArgs.Terminate)]
    [InlineData(DetectionAnswer.Unfreeze, "False alarm: unfreeze", ConfirmArgs.Unfreeze)]
    [InlineData(DetectionAnswer.Other, "More options", null)]
    public void The_argument_of_a_button_comes_from_its_kind_in_both_languages(DetectionAnswer answer, string english, string? argument)
    {
        using (Words.Use(UiLanguage.English))
        {
            Assert.Equal(english, DetectionViewModel.ButtonText(answer));
            Assert.Equal(argument, DetectionViewModel.ArgumentsFor(answer));
        }
        Assert.Equal(argument, DetectionViewModel.ArgumentsFor(answer));
    }

    [Fact]
    public void The_card_and_the_kept_facts_in_English()
    {
        var answer = new StatusResponse(default, ServiceCondition.Alert, default, [], "t", T0, [Party("a")], "Unique");
        var memory = new DetectionMemory();
        memory.Take(new StatusReadResult(StatusReadKind.Ok, answer, ""));
        memory.Take(null);   // kept while the language was still Japanese
        using var _ = Words.Use(UiLanguage.English);
        Assert.Equal("Waiting for the CC Canary service to answer (information as of 12:41)", memory.View(Tz).StaleLine);
        NoJapanese(memory.View(Tz));
        var judging = DetectionCardContent.From(answer with
        {
            Condition = ServiceCondition.Confirming,
            Places = [new PlaceStatus(@"D:\Data", PlaceState.P6RangCleaning), new PlaceStatus(@"E:\x", PlaceState.P6RangCleaning)],
        }, DetectionViewModel.From(null, Tz));
        Assert.Equal(("A decoy was triggered. Checking whether this is a detection.", @"Triggered in: D:\Data (and 1 more)"), (judging.Words, judging.PlaceLine));
        // "only opened" is told by a kind, not by the Japanese full stop in the sentence
        Assert.Equal("The process that opened the decoy has not been identified", DetectionCardContent.From(answer, View(1, 1, "Unknown", true)).Words);
        Assert.Equal("The process that deleted the decoy has not been identified", DetectionCardContent.From(answer, View(1, 1, "Unknown")).Words);
    }
}
