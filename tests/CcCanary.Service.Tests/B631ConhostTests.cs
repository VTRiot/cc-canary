using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using CcCanary.Core.Attribution;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Service.Tests;

// B63-1: the real conhost.exe (marked by the freeze) is not listed on the screen, and it does not hold the clean-up. The ledger of acknowledgements and the records of rings get it as before.
[Collection("RealFreeze")]
public class B631ConhostTests
{
    private static readonly string ConhostPath = Path.Combine(Environment.SystemDirectory, "conhost.exe");

    private static StoppedParty Row(string name, int pid, DateTimeOffset at, bool screenPart, string note = "n") =>
        new(name, pid, at, screenPart ? StopResponder.DescendantRole : "主", false, note) { IsScreenPart = screenPart };

    private static StopOutcome Outcome(params StoppedParty[] parties) => new(AttributionKind.Unknown, "r", parties, AckReasons: CcCanary.Core.Attribution.AckReason.MainUnknown);

    [Fact]
    public void Absorb_leaves_an_unmarked_row_as_before()
    {
        using var h = new AdminHarness();
        var at = DateTimeOffset.UtcNow;
        Assert.True(h.Engine.Absorb(Outcome(Row("g.exe", 0x7FFFFFE1, at, screenPart: false))));
        Assert.Equal("g.exe", Assert.Single(h.Status().Stopped!).Name);
        Assert.False(h.Engine.Absorb(Outcome(Row("g.exe", 0x7FFFFFE1, at, screenPart: false))));
        Assert.Single(h.Status().Stopped!);
    }

    [Fact]
    public void Absorb_does_not_add_a_marked_row_but_counts_it_as_new_and_keeps_it_for_the_acknowledgement()
    {
        using var h = new AdminHarness();
        var at = DateTimeOffset.UtcNow;
        var main = Row("g.exe", 0x7FFFFFE1, at, screenPart: false);
        var conhost = Row("conhost.exe", 0x7FFFFFE2, at, screenPart: true);
        Assert.True(h.Engine.Absorb(Outcome(main, conhost)));
        Assert.Equal("g.exe", Assert.Single(h.Status().Stopped!).Name);
        Assert.Equal(2, Assert.Single(h.Engine.DetectionsAwaitingAck()).PartyCount);   // the same number as before the change
        Assert.True(h.Engine.Absorb(Outcome(conhost)));   // it was not listed, so it is "new" again (the value of added is as before the change)
        Assert.Single(h.Status().Stopped!);
    }

    [Fact]
    public void Absorb_updates_the_row_that_is_already_listed_when_the_new_answer_marks_it()
    {
        using var h = new AdminHarness();
        var at = DateTimeOffset.UtcNow;
        Assert.True(h.Engine.Absorb(Outcome(Row("conhost.exe", 0x7FFFFFE2, at, screenPart: false, note: "first"))));
        Assert.False(h.Engine.Absorb(Outcome(Row("conhost.exe", 0x7FFFFFE2, at, screenPart: true, note: "second"))));
        Assert.Equal("second", Assert.Single(h.Status().Stopped!).Note);
    }

    // the same process again after its row was settled, while another row holds the list: a marked one is not added, an unmarked one is a new row (as before)
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void Absorb_when_only_a_settled_row_of_the_same_process_is_listed(bool marked, int conhostRows)
    {
        using var h = new AdminHarness();
        var at = DateTimeOffset.UtcNow;
        var settled = Row("conhost.exe", 0x7FFFFFE2, at, screenPart: false, note: "first") with { Resolution = StoppedParty.ResolvedGone };
        Assert.True(h.Engine.Absorb(Outcome(Row("g.exe", 0x7FFFFFE1, at, screenPart: false), settled)));
        Assert.True(h.Engine.Absorb(Outcome(Row("conhost.exe", 0x7FFFFFE2, at, screenPart: marked, note: "second"))));
        var rows = h.Status().Stopped!.Where(s => s.Name == "conhost.exe").ToList();
        Assert.Equal(conhostRows, rows.Count);
        Assert.Equal("first", rows[0].Note);   // the settled row is left as it was
    }

    [Fact]
    public void A_marked_answer_takes_back_a_row_that_was_confirmed_frozen_and_records_it()
    {
        using var h = new AdminHarness();
        var at = DateTimeOffset.UtcNow;
        Assert.True(h.Engine.Absorb(Outcome(Row("conhost.exe", 0x7FFFFFE2, at, screenPart: false) with { Frozen = true })));
        Assert.False(h.Engine.Absorb(Outcome(Row("conhost.exe", 0x7FFFFFE2, at, screenPart: true))));
        Assert.False(Assert.Single(h.Status().Stopped!).Frozen);
        Assert.Contains("FreezeRecheck", File.ReadAllText(h.Opt.RingsFile));
    }

    /// <summary>The whole way: a real freeze of the culprit, a second process of this test that the history calls its child conhost.exe (never frozen), then a false alarm.</summary>
    [Fact]
    public async Task A_detection_of_the_culprit_and_the_real_conhost_counts_only_the_culprit_and_the_clean_up_ends_without_acknowledgement()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        Thread.Sleep(100);   // a child is born after its parent
        var conhost = h.Kids.Sleeper();
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(conhost), culprit.Id, "conhost.exe", ConhostPath, null));
        string decoy = h.RingWith(culprit);

        var status = h.Status();
        var facts = DetectionFactsReader.From(status)!;
        Assert.Equal(1, facts.Found);
        Assert.Equal(facts.Found, facts.Frozen);
        Assert.Empty(facts.Unstoppable);
        Assert.Equal(culprit.Id, Assert.Single(status.Stopped!).Pid);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        string rings = File.ReadAllText(h.Opt.RingsFile);
        // the record of the ring has it as before: who, what it was, not frozen and why
        using (var doc = JsonDocument.Parse(rings.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]))
        {
            string text = Regex.Unescape(doc.RootElement.GetRawText());
            var row = Regex.Match(text, "\\{[^{}]*conhost\\.exe[^{}]*\\}");
            Assert.True(row.Success, text);
            Assert.Contains(conhost.Id.ToString(), row.Value);
            Assert.Contains(StopResponder.DescendantRole, row.Value);
            Assert.Contains("ProtectedHostWindow", row.Value);
        }
        Assert.DoesNotContain("ScreenPart", rings, StringComparison.OrdinalIgnoreCase);
        Assert.False(AdminHarness.IsFrozen(conhost));

        var call = await h.Send(new AdminRequest(AdminProtocol.UnfreezeKind, AdminHarness.Pw));

        Assert.Equal(AdminResult.Done, call.Response!.Result);
        conhost.Refresh();
        Assert.False(conhost.HasExited);   // still running: the clean-up did not wait for it
        Assert.True(File.Exists(decoy));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
    }
}
