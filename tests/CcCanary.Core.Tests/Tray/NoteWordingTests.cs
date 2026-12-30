using System.Text.RegularExpressions;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// Why an opponent is not frozen arrives in English from the service: the detection window says it in Japanese, every one of them.
public class NoteWordingTests
{
    // Every note that can stand in a party that is not frozen (StopResponder, the service's restart and clean-up).
    private static IEnumerable<string> EveryNote() =>
    [
        .. Enum.GetValues<FreezeVerdict>().Where(v => v != FreezeVerdict.Freeze).Select(v => "not frozen: " + v),
        .. Enum.GetValues<AttachResult>().Where(r => r != AttachResult.Attached).Select(r => "not put in the job: " + r),
        "not frozen: the identity could not be confirmed (the clock may have jumped between its birth and when it was told)",
        "already ended or cannot be opened",
        "the PID now belongs to another process (start time differs)",
        "the PID now belongs to another process (start time differs from when it was found)",
        "not frozen: refused by the bench",
        "the job could not be made",
        "not frozen: an error stopped the answer before it was dealt with",
        StopResponder.EndedBeforeFreezeNote,
        "its threads could not be read, so the freeze is not confirmed",
        "frozen call accepted but a thread was still running",
        "the freeze call failed",
        "it is running again (not frozen any more)",
        "片付けの操作の間に新しい検知が加わった",
    ];

    // Words a Japanese sentence may hold.
    private static readonly string[] Allowed = ["CC Canary", "Windows", "Ctrl", "Shift", "Esc", "LAN", "Wi-Fi", "PID"];

    private static void NoInsideWords(string said)
    {
        foreach (var a in Allowed) said = said.Replace(a, "");
        Assert.DoesNotMatch("[A-Za-z]{2,}", said);
    }

    private static DetectionViewModel Vm(string? note) => DetectionViewModel.From(DetectionFactsReader.From(new StatusResponse(
        OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "t", DateTimeOffset.UnixEpoch,
        [new StoppedParty("x", 1, DateTimeOffset.UnixEpoch, "主", false, note)], "Unique")), TimeZoneInfo.Utc);

    [Fact]
    public void Every_note_that_can_arrive_is_said_in_Japanese_with_a_way_to_go_on()
    {
        foreach (var note in EveryNote())
        {
            var words = Assert.Single(NoteWording.Read(note));
            var vm = Vm(note);
            var card = Assert.Single(vm.Subjects);
            Assert.Equal(words.Advice == NoteAdvice.AsWritten ? words.Reason + "　対象プロセスはフリーズできません" : words.Reason, card.Text);
            Assert.NotEmpty(card.Actions);
            var line = Assert.Single(vm.Opponents!);
            Assert.Contains(words.Reason, line);
            foreach (var said in card.Actions.Append(card.Text).Append(line.Replace("x（PID 1、", ""))) NoInsideWords(said);
        }
    }

    // A new note written in StopResponder without its words here is caught.
    [Fact]
    public void The_notes_written_in_the_code_are_all_in_the_list()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CcCanary.slnx"))) dir = dir.Parent;
        var code = File.ReadAllLines(Path.Combine(dir!.FullName, "src", "CcCanary.Core", "Attribution", "StopResponder.cs"));
        var written = code.Where(l => l.Contains("Party(t", StringComparison.Ordinal))
            .SelectMany(l => Regex.Matches(l, "false, \"([^\"]+)\"").Select(m => m.Groups[1].Value)).ToList();
        Assert.True(written.Count >= 8, "the scan finds the notes: " + written.Count);
        foreach (var note in written)
            if (note is not ("not frozen: " or "not put in the job: ")) Assert.NotEmpty(NoteWording.Read(note));
    }

    [Theory]
    [InlineData("ExplorerCulpritOwnFlow")]
    [InlineData("ProtectedExplorerAncestor")]
    public void Explorer_is_said_with_the_decided_sentence(string verdict)
    {
        var vm = Vm("not frozen: " + verdict);
        Assert.Equal("エクスプローラーはフリーズしません（フリーズすると画面全体が固まるため）", Assert.Single(vm.Subjects).Text);
        Assert.EndsWith("　エクスプローラーはフリーズしません（フリーズすると画面全体が固まるため）", Assert.Single(vm.Opponents!));
    }

    [Fact]
    public void A_note_nobody_knows_shows_no_English_and_two_notes_are_both_said()
    {
        var vm = Vm("something new happened in the kernel");
        Assert.StartsWith("理由は分かっておりません", Assert.Single(vm.Subjects).Text);
        Assert.EndsWith("フリーズを確認できておりません", Assert.Single(vm.Opponents!));
        Assert.Equal(2, NoteWording.Read("the freeze call failed / 片付けの操作の間に新しい検知が加わった").Count);
    }
}
