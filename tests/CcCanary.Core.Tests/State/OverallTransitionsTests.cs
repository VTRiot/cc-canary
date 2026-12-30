using CcCanary.Core.State;
using static CcCanary.Core.State.OverallState;
using static CcCanary.Core.State.OverallEvent;

namespace CcCanary.Core.Tests.State;

public class OverallTransitionsTests
{
    // Each arrow of docs/10 section 1 (figure, then the table "図に描かなかった矢印"), one entry per arrow.
    private static readonly (OverallState From, OverallEvent Ev, OverallState To, string Source)[] DocEdges =
    [
        (S0NotInstalled, Install, S1FirstSetup, "figure: インストール"),
        (S1FirstSetup, PlacesDecided, S2Inspecting, "figure: 場所を決めて囮を置く"),
        (S2Inspecting, InspectionPassed, S3Watching, "figure: 全部通る"),
        (S2Inspecting, InspectionHasGaps, S4PartiallyWatching, "figure: 欠けがある"),
        (S3Watching, RecheckRequested, S2Inspecting, "figure: 10 分ごと・点検し直す"),
        (S4PartiallyWatching, RecheckRequested, S2Inspecting, "figure: 10 分ごと・点検し直す"),
        (S3Watching, DecoyTriggered, S5Alert, "figure: 囮が鳴り検知"),
        (S4PartiallyWatching, DecoyTriggered, S5Alert, "figure: 囮が鳴り検知"),
        (S5Alert, CleanupFinished, S2Inspecting, "figure: 片付けの後"),
        (S2Inspecting, RestartCleanupPending, S5Alert, "figure: 再起動の後も片付けが残る"),
        (S3Watching, StopWatching, S6Paused, "figure: 見張りを止める"),
        (S6Paused, ResumeRequested, S2Inspecting, "figure: 再開"),
        (S6Paused, StopLimitReached, S2Inspecting, "figure: 上限"),
        (S6Paused, MachineRestarted, S2Inspecting, "figure: 再起動"),
        (S4PartiallyWatching, StopWatching, S6Paused, "table: S4 -> S6"),
        (S2Inspecting, MachineRestarted, S2Inspecting, "table: S2〜S6 -> S2"),
        (S3Watching, MachineRestarted, S2Inspecting, "table: S2〜S6 -> S2"),
        (S4PartiallyWatching, MachineRestarted, S2Inspecting, "table: S2〜S6 -> S2"),
        (S5Alert, MachineRestarted, S2Inspecting, "table: S2〜S6 -> S2"),
        (S2Inspecting, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0"),
        (S3Watching, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0"),
        (S4PartiallyWatching, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0"),
        (S5Alert, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0 (4-2)"),
        (S6Paused, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0"),
        (S7Disconnected, Uninstall, S0NotInstalled, "table: S2〜S7 -> S0 (4-2)"),
        (S6Paused, StopWatching, S6Paused, "table: S6 -> S6 (stop again)"),
    ];

    // Not drawn in docs/10; the provisional choices (see the comments in OverallTransitions.cs).
    private static readonly (OverallState From, OverallEvent Ev, OverallState To, string Source)[] ProvisionalEdges =
    [
        (S2Inspecting, ConnectionLost, S7Disconnected, "provisional: S7 entry"),
        (S3Watching, ConnectionLost, S7Disconnected, "provisional: S7 entry"),
        (S4PartiallyWatching, ConnectionLost, S7Disconnected, "provisional: S7 entry"),
        (S5Alert, ConnectionLost, S7Disconnected, "provisional: S7 entry"),
        (S6Paused, ConnectionLost, S7Disconnected, "provisional: S7 entry"),
        (S2Inspecting, DecoyTriggered, S5Alert, "provisional: periodic inspection keeps watching"),
        (S5Alert, DecoyTriggered, S5Alert, "provisional: new detection while in alert"),
    ];

    private static (OverallState, OverallEvent, OverallState)[] AllEdges =>
        DocEdges.Concat(ProvisionalEdges).Select(e => (e.From, e.Ev, e.To)).ToArray();

    public static TheoryData<OverallState, OverallEvent, OverallState> DocEdgeData()
    {
        var d = new TheoryData<OverallState, OverallEvent, OverallState>();
        foreach (var e in DocEdges) d.Add(e.From, e.Ev, e.To);
        return d;
    }

    public static TheoryData<OverallState, OverallEvent, OverallState> ProvisionalEdgeData()
    {
        var d = new TheoryData<OverallState, OverallEvent, OverallState>();
        foreach (var e in ProvisionalEdges) d.Add(e.From, e.Ev, e.To);
        return d;
    }

    [Theory, MemberData(nameof(DocEdgeData))]
    public void EveryArrowInDocs10Passes(OverallState from, OverallEvent ev, OverallState to)
    {
        var r = OverallTransitions.Next(from, ev);
        Assert.True(r.Accepted);
        Assert.Equal(to, r.State);
    }

    [Theory, MemberData(nameof(ProvisionalEdgeData))]
    public void ProvisionalArrowsPass(OverallState from, OverallEvent ev, OverallState to)
    {
        var r = OverallTransitions.Next(from, ev);
        Assert.True(r.Accepted);
        Assert.Equal(to, r.State);
    }

    [Fact]
    public void EveryPairNotInTheTableIsRejectedAndLeavesTheStateAlone()
    {
        var allowed = AllEdges.Select(e => (e.Item1, e.Item2)).ToHashSet();
        int rejected = 0;
        foreach (var s in Enum.GetValues<OverallState>())
            foreach (var ev in Enum.GetValues<OverallEvent>())
            {
                if (allowed.Contains((s, ev))) continue;
                var r = OverallTransitions.Next(s, ev);
                Assert.False(r.Accepted, $"{s} + {ev} must be rejected");
                Assert.Equal(s, r.State);
                rejected++;
            }
        Assert.Equal(8 * 14 - AllEdges.Length, rejected);
    }

    [Fact]
    public void TableHasNoDuplicateEdges() =>
        Assert.Equal(AllEdges.Length, AllEdges.Select(e => (e.Item1, e.Item2)).Distinct().Count());

    // Named rejections that docs/10 states in words.
    [Fact]
    public void AlertNeverGoesDirectlyToWatching()
    {
        // docs/10 1-2: S5 -> S3 has no arrow; the only way out of S5 is cleanup -> inspection (S2).
        foreach (var ev in Enum.GetValues<OverallEvent>())
        {
            var r = OverallTransitions.Next(S5Alert, ev);
            if (r.Accepted) Assert.NotEqual(S3Watching, r.State);
        }
    }

    [Theory]
    [InlineData(S2Inspecting)]
    [InlineData(S5Alert)]
    public void CannotStopWhileInspectingOrInAlert(OverallState s) =>
        Assert.False(OverallTransitions.Next(s, StopWatching).Accepted);

    [Fact]
    public void UninstallFromFirstSetupIsRejected_ProvisionalReadingOfS2ToS7() =>
        Assert.False(OverallTransitions.Next(S1FirstSetup, Uninstall).Accepted);

    [Fact]
    public void NothingHappensInS0ExceptInstall()
    {
        foreach (var ev in Enum.GetValues<OverallEvent>().Where(e => e != Install))
            Assert.False(OverallTransitions.Next(S0NotInstalled, ev).Accepted);
    }

    [Theory]
    [InlineData(S2Inspecting)]
    [InlineData(S3Watching)]
    [InlineData(S4PartiallyWatching)]
    [InlineData(S5Alert)]
    [InlineData(S6Paused)]
    public void ReconnectAdoptsTheReportedStateOfARunningService(OverallState reported)
    {
        var r = OverallTransitions.Reconnect(S7Disconnected, reported);
        Assert.True(r.Accepted);
        Assert.Equal(reported, r.State);
    }

    [Theory]
    [InlineData(S0NotInstalled)]
    [InlineData(S1FirstSetup)]
    [InlineData(S7Disconnected)]
    public void ReconnectRejectsReportsThatNeedNoRunningService(OverallState reported) =>
        Assert.False(OverallTransitions.Reconnect(S7Disconnected, reported).Accepted);

    [Theory]
    [InlineData(S3Watching)]
    [InlineData(S0NotInstalled)]
    public void ReconnectOnlyFromS7(OverallState current)
    {
        var r = OverallTransitions.Reconnect(current, S3Watching);
        Assert.False(r.Accepted);
        Assert.Equal(current, r.State);
    }
}
