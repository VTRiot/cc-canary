using System.Diagnostics;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

public class PermissionWritesTests
{
    private const string A = @"C:\p\1000c000\a.txt", B = @"C:\p\1000c000\b.txt";

    private static long Ms(int ms) => ms * Stopwatch.Frequency / 1000;
    private static long Now => Stopwatch.GetTimestamp();

    private sealed class Answers
    {
        private readonly List<bool> _got = new();
        public void Take(bool b) { lock (_got) _got.Add(b); }
        public int Count { get { lock (_got) return _got.Count; } }
        public bool One { get { Assert.True(Wait.Until(() => Count > 0, 5000), "no answer"); Thread.Sleep(30); lock (_got) return Assert.Single(_got); } }
    }

    // Long: the answer must come from what the test does, not from the clock (a busy machine once took more than the product's half second: j1585).
    private const int Long = 60_000;
    private static PermissionWrites Opened(Action? flush = null, int waitMs = PermissionWrites.WaitMs) { var p = new PermissionWrites(flush ?? (() => { })) { WaitLimitMs = waitMs }; p.Open(); return p; }

    private static bool Asked(PermissionWrites p, string path, long brokeAt)
    {
        var a = new Answers();
        p.Ask(path, brokeAt, a.Take);
        return a.One;
    }

    [Theory]
    [InlineData(-99, true)]
    [InlineData(19, true)]
    [InlineData(0, true)]
    [InlineData(-101, false)]
    [InlineData(21, false)]
    public void A_record_counts_only_from_100_ms_before_the_break_to_20_ms_after(int offsetMs, bool expected)
    {
        using var p = Opened(waitMs: expected ? Long : PermissionWrites.WaitMs);
        long broke = Now;
        p.Noted(new[] { A }, broke + Ms(offsetMs));
        Assert.Equal(expected, Asked(p, A, broke));
    }

    [Theory]
    [InlineData(-101)]
    [InlineData(21)]
    public void A_record_out_of_the_time_does_not_answer_a_waiting_break(int offsetMs)
    {
        using var p = Opened();
        var a = new Answers();
        long broke = Now;
        p.Ask(A, broke, a.Take);
        p.Noted(new[] { A }, broke + Ms(offsetMs));
        Assert.False(a.One);
    }

    [Fact]
    public void One_record_answers_one_break_only()
    {
        using var p = Opened(waitMs: Long);
        long broke = Now;
        p.Noted(new[] { A, @"D:\mount\1000c000\a.txt" }, broke);
        Assert.True(Asked(p, A, broke));
        var again = new Answers(); var otherName = new Answers();
        p.Ask(A, broke, again.Take);
        p.Ask(@"D:\mount\1000c000\a.txt", broke, otherName.Take);   // its other name is used up with it
        Assert.Equal((0, 0), (again.Count, otherName.Count));   // a kept record would have answered on this thread
        p.Close();
        Assert.False(again.One);
        Assert.False(otherName.One);
    }

    [Fact]
    public void A_record_that_comes_while_a_break_waits_answers_it_and_only_it()
    {
        using var p = Opened(waitMs: Long);
        var a = new Answers(); var b = new Answers();
        long broke = Now;
        p.Ask(A, broke, a.Take);
        p.Ask(B, broke, b.Take);
        Assert.Equal(0, a.Count);
        p.Noted(new[] { B.ToUpperInvariant() }, broke - Ms(5));   // the later asked one: the path decides, not the order
        Assert.True(b.One);
        Assert.Equal(0, a.Count);   // another decoy's record is not A's
        p.Close();
        Assert.False(a.One);
    }

    [Fact]
    public void Without_a_record_the_answer_is_no_at_half_a_second_after_the_break()
    {
        using var p = Opened();
        var a = new Answers();
        var sw = Stopwatch.StartNew();
        p.Ask(A, Now, a.Take);
        Assert.False(a.One);
        Assert.True(sw.ElapsedMilliseconds >= 400, "answered after " + sw.ElapsedMilliseconds + " ms");
    }

    [Fact]
    public void A_break_older_than_the_wait_is_answered_no_at_once_even_with_a_record()
    {
        using var p = Opened();
        long broke = Now - Ms(PermissionWrites.WaitMs + 1);
        p.Noted(new[] { A }, broke);
        var a = new Answers();
        p.Ask(A, broke, a.Take);
        Assert.Equal(1, a.Count);   // on the caller's thread
        Assert.False(a.One);
    }

    [Fact]
    public void Closed_answers_no_at_once_and_closing_answers_the_waiting_ones_and_forgets_the_records()
    {
        using var p = new PermissionWrites(() => { }) { WaitLimitMs = Long };
        var a = new Answers();
        p.Noted(new[] { A }, Now);
        p.Ask(A, Now, a.Take);
        Assert.Equal(1, a.Count);
        Assert.False(a.One);

        p.Open();
        var b = new Answers();
        long broke = Now;
        p.Noted(new[] { A }, broke);
        p.Ask(B, broke, b.Take);
        Assert.Equal(0, b.Count);
        p.Close();
        Assert.False(b.One);   // by the closing: its own time is a minute away
        p.Open();
        var c = new Answers();
        p.Ask(A, broke, c.Take);
        Assert.Equal(0, c.Count);   // a kept record would have answered on this thread
    }

    [Fact]
    public void What_is_noted_while_closed_is_not_kept()
    {
        using var p = new PermissionWrites(() => { });
        long broke = Now;
        p.Noted(new[] { A }, broke);
        p.Open();
        Assert.False(Asked(p, A, broke));
    }

    [Fact]
    public void The_source_is_asked_to_hand_over_again_and_again_only_while_a_break_waits()
    {
        int flushed = 0;
        using var p = Opened(() => { Interlocked.Increment(ref flushed); throw new InvalidOperationException("ignored"); }, Long);
        var a = new Answers();
        long broke = Now;
        p.Ask(A, broke, a.Take);
        Assert.True(Wait.Until(() => Volatile.Read(ref flushed) >= 3), "flushed " + flushed);
        p.Noted(new[] { A }, broke);
        Assert.True(a.One);
        // at most one more hand-over was already on its way when the last break was answered
        int seen = -1;
        Assert.True(Wait.Until(() => { int now = Volatile.Read(ref flushed); bool still = now == seen; seen = now; Thread.Sleep(200); return still; }), "it is still asked");
        int after = Volatile.Read(ref flushed);
        Thread.Sleep(300);
        Assert.Equal(after, Volatile.Read(ref flushed));
    }

    [Fact]
    public void Many_breaks_wait_without_holding_a_thread_and_all_are_answered()
    {
        using var p = Opened(waitMs: Long);
        var a = new Answers();
        for (int i = 0; i < 256; i++) p.Ask(A + i, Now, a.Take);
        Assert.Equal(0, a.Count);   // asking came back 256 times while every answer is still a minute away
        p.Close();
        Assert.True(Wait.Until(() => a.Count == 256), "answered " + a.Count);
    }
}

public class DecoyFileObjectsTests
{
    private const string Head = @"\Device\HarddiskVolume3\u\1000c000\1000c001.txt";

    [Theory]
    [InlineData(Head, true)]
    [InlineData(@"\Device\HarddiskVolume3\u\ｚ1000c000\ｚ1000c000.txt", true)]
    [InlineData(@"\Device\HarddiskVolume3\u\1000c000.txt", true)]
    [InlineData(@"\Device\HarddiskVolume3\u\memo.txt", false)]
    [InlineData(@"\Device\HarddiskVolume3\u\1000c000", false)]
    [InlineData(@"\Device\HarddiskVolume3\u\1000c000x\a.txt", false)]
    public void Only_names_of_the_shape_of_a_decoy_file_are_kept(string name, bool kept)
    {
        var t = new DecoyFileObjects();
        t.Opened(7, name);
        Assert.Equal(kept ? name : null, t.Find(7));
    }

    [Fact]
    public void Every_decoy_file_of_the_plan_has_the_shape() =>
        Assert.All(CcCanary.Core.Decoys.DecoyPlan.Create().Items.Where(i => i.Kind is not (CcCanary.Core.Decoys.DecoyKind.HeadDir or CcCanary.Core.Decoys.DecoyKind.TailDir)),
            i => Assert.True(DecoyFileObjects.IsDecoyShaped(@"\Device\HarddiskVolume3\u\" + i.Rel), i.Rel));

    [Fact]
    public void A_closed_or_reused_or_cleared_object_is_forgotten()
    {
        var t = new DecoyFileObjects();
        t.Opened(1, Head); t.Opened(2, Head); t.Opened(3, Head); t.Opened(4, Head);
        t.Forget(1);                                   // closed, or renamed through
        t.Opened(2, @"\Device\HarddiskVolume3\u\memo.txt");   // the address used for another file
        t.Opened(3, null);
        Assert.Null(t.Find(1)); Assert.Null(t.Find(2)); Assert.Null(t.Find(3));
        Assert.Equal(Head, t.Find(4));
        t.Clear();
        Assert.Null(t.Find(4));
    }

    [Fact]
    public void Over_the_limit_the_oldest_is_forgotten()
    {
        var t = new DecoyFileObjects();
        for (ulong i = 0; i <= DecoyFileObjects.Limit; i++) t.Opened(i, Head);
        Assert.Null(t.Find(0));
        Assert.Equal(Head, t.Find(1));
        Assert.Equal(Head, t.Find(DecoyFileObjects.Limit));
    }
}
