using CcCanary.Core.Decoys;
using CcCanary.Core.Places;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Places;

public class PlaceStoreTests
{
    private static PlaceList Sample() => new(PlaceList.CurrentFormat, new[]
    {
        new PlaceEntry("C:\\Data\\one", PlaceState.P2Watching),
        new PlaceEntry("C:\\Data\\two", PlaceState.P6RangCleaning),
    });

    [Fact]
    public void A_saved_list_loads_back_the_same()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "sub", "places.json");
        PlaceStore.Save(f, Sample());
        var r = PlaceStore.Load(f);
        Assert.Equal(PlaceListLoadStatus.Ok, r.Status);
        Assert.Equal(Sample().Places, r.List!.Places);
        Assert.False(File.Exists(PlaceStore.TempPathFor(f)));
    }

    [Fact]
    public void A_missing_file_is_missing_and_a_broken_one_is_corrupt()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "places.json");
        Assert.Equal(PlaceListLoadStatus.Missing, PlaceStore.Load(f).Status);
        File.WriteAllText(f, "{ nope");
        Assert.Equal(PlaceListLoadStatus.Corrupt, PlaceStore.Load(f).Status);
        File.WriteAllText(f, "null");
        Assert.Equal(PlaceListLoadStatus.Corrupt, PlaceStore.Load(f).Status);
    }

    [Theory]
    [InlineData("relative\\dir", PlaceState.P2Watching)]
    [InlineData("", PlaceState.P2Watching)]
    [InlineData("C:\\Data\\one", PlaceState.P0NotListed)]
    public void Unusable_entries_are_refused_on_load_and_on_save(string path, PlaceState state)
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "places.json");
        var bad = new PlaceList(PlaceList.CurrentFormat, new[] { new PlaceEntry(path, state) });
        Assert.Throws<ArgumentException>(() => PlaceStore.Save(f, bad));
        File.WriteAllText(f, System.Text.Json.JsonSerializer.Serialize(bad, new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
        Assert.Equal(PlaceListLoadStatus.Corrupt, PlaceStore.Load(f).Status);
    }

    [Fact]
    public void The_same_folder_twice_in_other_spellings_is_refused()
    {
        var dup = new PlaceList(PlaceList.CurrentFormat, new[]
        {
            new PlaceEntry("C:\\Data\\one", PlaceState.P2Watching),
            new PlaceEntry("c:\\data\\ONE\\", PlaceState.P3PartialGap),
        });
        Assert.NotNull(PlaceStore.Validate(dup));
    }

    [Fact]
    public void A_wrong_format_number_is_refused()
    {
        Assert.NotNull(PlaceStore.Validate(new PlaceList(99, Array.Empty<PlaceEntry>())));
    }

    [Fact]
    public void A_failed_save_leaves_the_previous_list_and_no_temp_file()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "places.json");
        PlaceStore.Save(f, Sample());
        var next = new PlaceList(PlaceList.CurrentFormat, new[] { new PlaceEntry("C:\\Data\\three", PlaceState.P2Watching) });
        Assert.Throws<IOException>(() => PlaceStore.Save(f, next, new PlaceSaveHooks(BeforeReplace: () => throw new IOException("boom"))));
        Assert.Equal(Sample().Places, PlaceStore.Load(f).List!.Places);
        Assert.False(File.Exists(PlaceStore.TempPathFor(f)));
    }

    [Fact]
    public void A_death_while_writing_the_temp_file_leaves_the_previous_list()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "places.json");
        PlaceStore.Save(f, Sample());
        var next = new PlaceList(PlaceList.CurrentFormat, new[] { new PlaceEntry("C:\\Data\\three", PlaceState.P2Watching) });
        Assert.Throws<IOException>(() => PlaceStore.Save(f, next, new PlaceSaveHooks(WrapTempStream: s => new FailingStream(s))));
        Assert.Equal(Sample().Places, PlaceStore.Load(f).List!.Places);
    }

    [Fact]
    public void Saving_over_an_existing_list_replaces_it()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "places.json");
        PlaceStore.Save(f, Sample());
        var next = new PlaceList(PlaceList.CurrentFormat, new[] { new PlaceEntry("C:\\Data\\three", PlaceState.P3PartialGap) });
        PlaceStore.Save(f, next);
        Assert.Equal(next.Places, PlaceStore.Load(f).List!.Places);
    }

    [Fact]
    public void Two_spellings_of_a_folder_share_one_key()
    {
        Assert.Equal(PlaceStore.NormalizeKey("C:\\Data\\one"), PlaceStore.NormalizeKey("C:\\Data\\one\\"));
        Assert.Equal("C:\\", PlaceStore.NormalizeKey("C:\\"));
    }

    private sealed class FailingStream : Stream
    {
        private readonly Stream _inner;
        public FailingStream(Stream inner) => _inner = inner;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count / 2); // half of it reaches the file, then the process "dies"
            throw new IOException("died while writing");
        }
    }
}
