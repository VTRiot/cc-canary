using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// B63-2 stage C (plan 3-5): the same opponent can have a settled row and a new one (it rang again). The new one must not be hidden behind the settled one.
public class B632cTrayTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private static StoppedParty Row(bool frozen, string? resolution) => new("explorer.exe", 5, T0, "主", frozen, null, resolution);

    private static DetectionFacts Read(params StoppedParty[] rows) =>
        DetectionFactsReader.From(new(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "t", T0, rows, "Unique"))!;

    [Theory]
    [InlineData(true, false)]   // the settled row was frozen, the new one is not: the order of "frozen first" alone would take the settled one
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_row_that_is_not_settled_wins_in_either_order(bool settledFrozen, bool newFrozen)
    {
        var old = Row(settledFrozen, StoppedParty.ResolvedWithoutStopping);
        var again = Row(newFrozen, null);
        foreach (var rows in new[] { new[] { old, again }, new[] { again, old } })
        {
            var f = Read(rows);
            Assert.Equal((1, newFrozen ? 1 : 0, newFrozen ? 0 : 1), (f.Found, f.Frozen, f.Unstoppable.Count));
            Assert.Equal(again, Assert.Single(f.Stopped!));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StoppedParty.ResolvedGone)]
    public void Among_rows_of_the_same_kind_the_frozen_one_still_wins(string? resolution)
    {
        foreach (var rows in new[] { new[] { Row(false, resolution), Row(true, resolution) }, new[] { Row(true, resolution), Row(false, resolution) } })
            Assert.True(Assert.Single(Read(rows).Stopped!).Frozen);
    }
}
