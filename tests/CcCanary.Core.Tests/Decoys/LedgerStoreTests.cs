using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

public class LedgerStoreTests
{
    private static DecoyLedger Sample(string root, int n, string tag = "a") =>
        new(1, root, Enumerable.Range(0, n).Select(i => new LedgerEntry(
            "1000c" + i.ToString("D3") + "\\f" + tag + i, DecoyKind.HeadFile, 8192 + i, new string('A', 64), new DateTimeOffset(2026, 12, 9, 0, 0, i % 60, TimeSpan.Zero))).ToList());

    private sealed class FailingStream(Stream inner, int failAfter) : Stream
    {
        private int _written;
        public override void Write(byte[] buffer, int offset, int count)
        {
            int ok = Math.Max(0, Math.Min(count, failAfter - _written));
            if (ok > 0) inner.Write(buffer, offset, ok);
            _written += ok;
            if (ok < count) throw new IOException("injected failure while writing");
        }
        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void AssertSame(DecoyLedger expected, DecoyLedger? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Format, actual!.Format);
        Assert.Equal(expected.Root, actual.Root);
        Assert.Equal(expected.Entries, actual.Entries); // IReadOnlyList compared element by element
    }

    [Fact]
    public void SaveThenLoadGivesTheSameLedger()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "sub", "ledger.json");
        var l = Sample(t.Path, 30);
        LedgerStore.Save(path, l);
        var r = LedgerStore.Load(path);
        Assert.Equal(LedgerLoadStatus.Ok, r.Status);
        Assert.Equal(l.Entries.Count, r.Ledger!.Entries.Count);
        Assert.True(l.Entries.SequenceEqual(r.Ledger.Entries));
        Assert.Equal(l.Root, r.Ledger.Root);
        Assert.False(File.Exists(LedgerStore.TempPathFor(path)));
    }

    [Fact]
    public void ASecondSaveReplacesTheFirst()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        LedgerStore.Save(path, Sample(t.Path, 3));
        var second = Sample(t.Path, 5, "b");
        LedgerStore.Save(path, second);
        var r = LedgerStore.Load(path);
        Assert.True(second.Entries.SequenceEqual(r.Ledger!.Entries));
        Assert.False(File.Exists(LedgerStore.TempPathFor(path)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(200)]
    public void AFailureWhileWritingLeavesThePreviousLedgerReadable(int failAfterBytes)
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var old = Sample(t.Path, 4);
        LedgerStore.Save(path, old);
        byte[] before = File.ReadAllBytes(path);

        var hooks = new LedgerSaveHooks(WrapTempStream: s => new FailingStream(s, failAfterBytes));
        Assert.Throws<IOException>(() => LedgerStore.Save(path, Sample(t.Path, 40, "new"), hooks));

        Assert.Equal(before, File.ReadAllBytes(path));
        var r = LedgerStore.Load(path);
        Assert.Equal(LedgerLoadStatus.Ok, r.Status);
        Assert.True(old.Entries.SequenceEqual(r.Ledger!.Entries));
        Assert.False(File.Exists(LedgerStore.TempPathFor(path))); // the half-written file is gone
    }

    [Fact]
    public void AFailureJustBeforeTheReplacementLeavesThePreviousLedger()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var old = Sample(t.Path, 4);
        LedgerStore.Save(path, old);
        var hooks = new LedgerSaveHooks(BeforeReplace: () => throw new InvalidOperationException("injected: process died here"));
        Assert.Throws<InvalidOperationException>(() => LedgerStore.Save(path, Sample(t.Path, 9, "new"), hooks));
        var r = LedgerStore.Load(path);
        Assert.True(old.Entries.SequenceEqual(r.Ledger!.Entries));
        Assert.False(File.Exists(LedgerStore.TempPathFor(path)));
    }

    [Fact]
    public void ACompletedTempFileLeftByACrashDoesNotHideThePreviousLedger()
    {
        // the process died after writing the temp file and before replacing: the ledger itself is still the old one
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var old = Sample(t.Path, 4);
        LedgerStore.Save(path, old);
        File.WriteAllText(LedgerStore.TempPathFor(path), "{ half written");
        var r = LedgerStore.Load(path);
        Assert.True(old.Entries.SequenceEqual(r.Ledger!.Entries));
        // and the next save overwrites the leftover
        var next = Sample(t.Path, 2, "n");
        LedgerStore.Save(path, next);
        Assert.True(next.Entries.SequenceEqual(LedgerStore.Load(path).Ledger!.Entries));
    }

    [Fact]
    public void AFailureOnTheFirstSaveLeavesNoLedger()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var hooks = new LedgerSaveHooks(WrapTempStream: s => new FailingStream(s, 20));
        Assert.Throws<IOException>(() => LedgerStore.Save(path, Sample(t.Path, 40), hooks));
        Assert.Equal(LedgerLoadStatus.Missing, LedgerStore.Load(path).Status);
        Assert.False(File.Exists(LedgerStore.TempPathFor(path)));
    }

    [Fact]
    public void MissingAndCorruptAreToldApart()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        Assert.Equal(LedgerLoadStatus.Missing, LedgerStore.Load(path).Status);

        File.WriteAllText(path, "not json at all");
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);

        LedgerStore.Save(path, Sample(t.Path, 20));
        string good = File.ReadAllText(path);
        File.WriteAllText(path, good[..(good.Length / 2)]); // torn
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);

        File.WriteAllText(path, "");
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
        File.WriteAllText(path, "null");
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
    }

    [Theory]
    [InlineData("..\\outside.txt")]
    [InlineData("a\\..\\..\\b")]
    [InlineData("C:\\x\\y")]
    [InlineData("\\\\host\\share\\x")]
    [InlineData("/abs")]
    [InlineData("a//b")]
    [InlineData("")]
    public void ALedgerWithAPathOutsideTheFolderIsCorrupt(string rel)
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var bad = new DecoyLedger(1, t.Path, new[] { new LedgerEntry(rel, DecoyKind.HeadFile, 1, "AA", DateTimeOffset.UtcNow) });
        LedgerStore.Save(path, bad);
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
    }

    [Fact]
    public void WrongFormatOrDuplicateOrNullFieldsAreCorrupt()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "ledger.json");
        var e = new LedgerEntry("1000c000", DecoyKind.HeadDir, 0, "", DateTimeOffset.UtcNow);
        LedgerStore.Save(path, new DecoyLedger(2, t.Path, new[] { e }));
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
        LedgerStore.Save(path, new DecoyLedger(1, t.Path, new[] { e, e with { Rel = "1000C000" } }));
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
        File.WriteAllText(path, "{\"Format\":1,\"Root\":\"x\",\"Entries\":null}");
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
        File.WriteAllText(path, "{\"Format\":1,\"Root\":\"x\",\"Entries\":[{\"Rel\":\"a\",\"Kind\":\"Nonsense\",\"Size\":1,\"Sha256\":\"\",\"PlacedAt\":\"2026-12-09T00:00:00+00:00\"}]}");
        Assert.Equal(LedgerLoadStatus.Corrupt, LedgerStore.Load(path).Status);
    }

    [Fact]
    public void PlaceSaveLoadVerifyWorkTogether()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        string ledgerPath = Path.Combine(t.Sub("state"), "ledger.json"); // the ledger lives outside the guarded folder
        var placed = DecoyPlacer.Place(root);
        LedgerStore.Save(ledgerPath, placed.Ledger);
        var loaded = LedgerStore.Load(ledgerPath);
        var rep = DecoyPlacer.Verify(root, loaded.Ledger!);
        Assert.True(rep.IsClean);
        Assert.Equal(256, DecoyPlacer.CountUsable(loaded.Ledger!, rep));
    }
}
