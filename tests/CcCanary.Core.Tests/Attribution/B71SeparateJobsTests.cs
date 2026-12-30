using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B71: the opponents of one answer can already be in different jobs of their own (a tool that puts each child in a job, a packaged app such as wsl.exe). The OS refuses to put two such processes into one new job,
// so the one refused was listed as "not put in the job: AssignFailed" and went on running. Only light processes this test starts itself (cmd.exe waiting on ping) are touched.
[Collection("RealFreeze")]
public class B71SeparateJobsTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b71-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static (Process P, ProcessIdentity Id) Born(SleepyChildren kids, ProcessIdentity? after = null)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(30);
            var p = kids.Start();
            var id = kids.IdentityOf(p);
            if (after is null || id.StartFileTime > after.Value.StartFileTime) return (p, id);
        }
        throw new InvalidOperationException("could not start a process later than the other (test setup)");
    }

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, int parentPid, bool agent = false) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    /// <summary>The job the process was in before CC Canary came (not frozen, not closed on the process: closing it does not end its members).</summary>
    private static FreezeJob OwnJob(ProcessIdentity id)
    {
        var j = FreezeJob.Create();
        Assert.Equal(AttachResult.Attached, j.Attach(id));
        return j;
    }

    [Fact]
    public void The_OS_refuses_one_new_job_for_two_processes_in_different_jobs()
    {
        using var kids = new SleepyChildren();
        var (_, ia) = Born(kids); var (_, ib) = Born(kids, ia);
        using var jb = OwnJob(ib);
        using var one = FreezeJob.Create();
        Assert.Equal(AttachResult.Attached, one.Attach(ia));
        Assert.Equal(AttachResult.AssignFailed, one.Attach(ib));
    }

    [Theory]
    [InlineData(false, true, true)]    // the culprit and its child each in a job of their own, the agent in none (a tool that puts its children in a job)
    [InlineData(true, false, false)]   // only the agent is in one
    [InlineData(true, true, true)]     // all of them
    [InlineData(false, false, false)]  // none: as before
    public void Everyone_of_the_answer_is_frozen_whatever_jobs_they_were_in_and_can_be_let_go_and_ended(bool agentJob, bool culpritJob, bool childJob)
    {
        using var kids = new SleepyChildren();
        var (pa, ia) = Born(kids); var (pm, im) = Born(kids, ia); var (pc, ic) = Born(kids, im);
        var own = new List<FreezeJob>();
        try
        {
            if (agentJob) own.Add(OwnJob(ia));
            if (culpritJob) own.Add(OwnJob(im));
            if (childJob) own.Add(OwnJob(ic));
            var now = DateTimeOffset.UtcNow;
            var book = new AttributionBook();
            Record(book, pa, ia, 1, agent: true); Record(book, pm, im, ia.Pid); Record(book, pc, ic, im.Pid);
            book.Add(new FileOpen(im.Pid, im.StartFileTime, Decoy, now, FileOpKind.Delete));
            int jobs = 0;
            using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true) { JobSetup = _ => jobs++ };

            var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

            Assert.Equal(3, o.Parties.Count);
            Assert.All(o.Parties, p => Assert.True(p.Frozen, p.Pid + " " + p.Role + ": " + p.Note));
            if (!agentJob && !culpritJob && !childJob) Assert.Equal(1, jobs);   // nothing is split without a reason

            // a second answer about the same ones does not freeze them into more jobs
            int before = jobs;
            var again = responder.Respond(Decoy, now, null, TimeSpan.Zero);
            Assert.All(again.Parties, p => Assert.True(p.Frozen, p.Note));
            Assert.Equal(before, jobs);

            // one party alone let go: the others stay (the row of the culprit does not let the agent go when they are in different jobs), then all
            var rows = o.Parties.ToList();
            var free = responder.Unfreeze(rows);
            Assert.All(free, r => Assert.True(r.Done, r.Note));
            foreach (var p in new[] { pa, pm, pc }) Assert.False(AllSuspended(p));
            var ended = responder.Terminate(rows);
            Assert.All(ended, r => Assert.True(r.Done, r.Note));
            foreach (var p in new[] { pa, pm, pc }) Assert.True(p.WaitForExit(5000));
        }
        finally { foreach (var j in own) j.Dispose(); }
    }

    [Fact]
    public void Many_children_each_in_a_job_of_their_own_are_all_frozen()
    {
        using var kids = new SleepyChildren();
        var (pm, im) = Born(kids);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, pm, im, 1);
        var own = new List<FreezeJob>();
        try
        {
            for (int i = 0; i < StopResponder.MaxJobsTried + 3; i++) { var (p, id) = Born(kids, im); own.Add(OwnJob(id)); Record(book, p, id, im.Pid); }
            book.Add(new FileOpen(im.Pid, im.StartFileTime, Decoy, now, FileOpKind.Delete));
            using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
            var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);
            Assert.Equal(StopResponder.MaxJobsTried + 4, o.Parties.Count);
            Assert.All(o.Parties, p => Assert.True(p.Frozen, p.Note));
        }
        finally { foreach (var j in own) j.Dispose(); }
    }

    [Fact]
    public void The_jobs_of_one_answer_share_one_limit_of_the_confirming_wait()
    {
        using var kids = new SleepyChildren();
        var (pm, im) = Born(kids); var (pa, ia) = Born(kids, im); var (pb, ib) = Born(kids, im);
        using var ja = OwnJob(ia); using var jb = OwnJob(ib);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, pm, im, 1); Record(book, pa, ia, im.Pid); Record(book, pb, ib, im.Pid);
        book.Add(new FileOpen(im.Pid, im.StartFileTime, Decoy, now, FileOpKind.Delete));
        long clock = 0; int jobs = 0, looks = 0;
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true)
        {
            JobSetup = j => { jobs++; j.ElapsedMsHook = () => clock; j.SleepMsHook = ms => clock += ms; int seen = 0; j.SnapshotHook = () => { if (seen++ == 0) looks++; return null; }; },   // never readable: every job would wait to its limit
        };
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);
        Assert.Equal(3, jobs);
        Assert.Equal(3, looks);                                                     // each job had its look
        Assert.InRange(clock, FreezeJob.ConfirmLimitMs, FreezeJob.ConfirmLimitMs + 100);
        Assert.All(o.Parties, p => Assert.False(p.Frozen));                         // what could not be seen is not claimed
    }

    private static bool AllSuspended(Process p)
    {
        using var q = Process.GetProcessById(p.Id);
        return q.Threads.Cast<ProcessThread>().All(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
    }
}
