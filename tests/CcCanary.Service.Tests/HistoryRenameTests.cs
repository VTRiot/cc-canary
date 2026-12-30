using CcCanary.Core.Freeze;

namespace CcCanary.Service.Tests;

// 1.4 stage A (asked for first): can the writer put a new version in place (File.Move with overwrite, HistoryStore.Save) while the reader has the old one open?
// Observed on this machine: no (UnauthorizedAccessException), even with FileShare.Delete. So the second test shows that the writer's next round puts it in place.
[Collection("RealFreeze")]
public class HistoryRenameTests
{
    [Fact]
    public void T5_the_writers_rename_while_the_file_is_being_read_is_refused_or_works_afterwards()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "a.json"), temp = path + ".tmp";
        File.WriteAllText(path, "old");
        File.WriteAllText(temp, "new");
        Exception? during;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            during = Record.Exception(() => File.Move(temp, path, true));
        if (during is not null)
        {
            Assert.Equal("old", File.ReadAllText(path));
            File.Move(temp, path, true);
        }
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void T5_the_writer_puts_the_record_in_place_in_a_later_round_when_it_was_being_read()
    {
        using var h = new AdminHarness(tweak: o => o with { HistoryPeriod = Timeout.InfiniteTimeSpan });
        h.RingWith(h.Kids.Sleeper());
        h.Engine.HistoryTickForTest();
        string file = Assert.Single(Directory.GetFiles(Path.Combine(h.Opt.ConfigDir, "history"), "*Z-*.json"));
        string before = File.ReadAllText(file);
        h.Engine.Resolve(ResolveAction.Terminate);
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            h.Engine.HistoryTickForTest();
            Assert.Equal(before, File.ReadAllText(file));   // the rename was refused
            Assert.Contains(h.Engine.Notes, n => n.StartsWith("could not write the detection record", StringComparison.Ordinal));
        }
        Assert.True(Wait.Until(() => { h.Engine.HistoryTickForTest(); return File.ReadAllText(file) != before && File.ReadAllText(file).Contains("endedAt"); }), string.Join(" | ", h.Engine.Notes));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }
}
