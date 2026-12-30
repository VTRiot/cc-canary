using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B65: a delete from inside WSL shows only WSL's file relay (DllHost.exe). The AI agent that ran the command is looked for above the running wsl.exe.
// Every process here is a light one this test starts itself; only the record says it is a DllHost.exe or a wsl.exe.
[Collection("RealFreeze")]
public class B65WslRelayTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b65-test-agent";
    private static readonly AgentRegistry Agents = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static readonly string System32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
    private static readonly string DllHost = Path.Combine(System32, "dllhost.exe");
    private static readonly string Wsl = Path.Combine(System32, "wsl.exe");
    private const string RelayLine = @"C:\WINDOWS\system32\DllHost.exe /Processid:{DFB65C4C-B34F-435D-AFE9-A86218684AA8}";

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private sealed class Scene : IDisposable
    {
        private readonly SleepyChildren _kids = new();
        public AttributionBook Book { get; } = new();
        public DateTimeOffset Now { get; private set; }
        private long _last;

        /// <summary>One more light process, started strictly after the one before (a child cannot be older than its parent).</summary>
        public (Process P, ProcessIdentity Id) Start()
        {
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(30);
                var p = _kids.Start();
                var id = _kids.IdentityOf(p);
                if (id.StartFileTime > _last) { _last = id.StartFileTime; return (p, id); }
            }
            throw new InvalidOperationException("could not start a later process (test setup)");
        }

        public (Process P, ProcessIdentity Id) Add(string? image, int parent = 1, string? line = "cmd /c ping")
        {
            var x = Start();
            Book.Add(new ProcessBirth(x.Id, parent, "cmd.exe", image ?? TestProcessImage.PathOf(x.P), line));
            return x;
        }

        public (Process P, ProcessIdentity Id) Agent() => Add(null, line: "cmd /c ping " + Marker);
        public (Process P, ProcessIdentity Id) WslUnder(ProcessIdentity parent) => Add(Wsl, parent.Pid, "wsl.exe --exec /bin/true");
        public (Process P, ProcessIdentity Id) Relay(string? line = RelayLine) => Add(DllHost, line: line);

        public void EndInRecord(ProcessIdentity id) => Book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow));

        public StopOutcome Ring(IReadOnlyList<ProcessIdentity> deleting, Action<StopResponder>? setup = null)
        {
            Now = DateTimeOffset.UtcNow;
            foreach (var id in deleting) Book.Add(new FileOpen(id.Pid, id.StartFileTime, Decoy, Now, FileOpKind.Delete));
            using var responder = new StopResponder(Book, Policy(), Agents, killOnClose: true);
            setup?.Invoke(responder);
            return responder.Respond(Decoy, Now, null, TimeSpan.Zero);
        }

        public void Dispose() => _kids.Dispose();
    }

    private static StoppedParty Party(StopOutcome o, ProcessIdentity id) => Assert.Single(o.Parties, p => p.Pid == id.Pid);

    private static void Frozen(StopOutcome o, ProcessIdentity id, string role)
    {
        var p = Party(o, id);
        Assert.Equal(role, p.Role);
        Assert.True(p.Frozen, p.Note);
    }

    [Theory]
    [InlineData("dllhost.exe", "dllhost", RelayLine, true)]
    [InlineData("DLLHOST.EXE", "DLLHOST", @"x /PROCESSID:{dfb65c4c-b34f-435d-afe9-a86218684aa8}", true)]
    [InlineData("other.exe", "dllhost", RelayLine, false)]
    [InlineData("dllhost.exe", "elsewhere", RelayLine, false)]
    [InlineData("dllhost.exe", "syswow64", RelayLine, false)]
    [InlineData("dllhost.exe", null, RelayLine, false)]
    [InlineData("dllhost.exe", "dllhost", @"x /Processid:{17696EAC-9568-4CF5-BB8C-82515AAD6C09}", false)]
    [InlineData("dllhost.exe", "dllhost", @"x /Processid:{DFB65C4C-B34F-435D-AFE9-A86218684AA8}x", false)]
    [InlineData("dllhost.exe", "dllhost", null, false)]
    public void The_relay_is_told_by_name_path_and_AppID(string name, string? where, string? line, bool expected)
    {
        string? path = where is null ? null
            : where == "elsewhere" ? @"C:\tools\dllhost.exe"
            : where == "syswow64" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "dllhost.exe")
            : DllHost.ToUpperInvariant();
        Assert.Equal(expected, WslRelay.Is(name, path, () => line));
    }

    [Fact]
    public void The_command_line_of_a_running_process_is_read_from_the_OS()
    {
        using var s = new Scene();
        var (_, id) = s.Start();
        Assert.Contains("ping -n 60 127.0.0.1", WslRelay.CommandLineOf(id.Pid));
    }

    // The real source records no image path, and may have no command line: both come from the OS then.
    [Theory]
    [InlineData(null, RelayLine, true)]
    [InlineData("", RelayLine, true)]
    [InlineData(null, null, false)]
    public void A_record_with_no_path_and_no_command_line_is_told_from_what_the_OS_says(string? recorded, string? osLine, bool relay)
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        s.WslUnder(agent);
        var (_, dll) = s.Start();
        s.Book.Add(new ProcessBirth(dll, 1, "dllhost.exe", null, recorded));

        using var responder = new StopResponder(s.Book, Policy(), Agents, killOnClose: true, imagePathOf: pid => pid == dll.Pid ? DllHost : null);
        responder.CommandLineOf = pid => pid == dll.Pid ? osLine : null;
        var now = DateTimeOffset.UtcNow;
        s.Book.Add(new FileOpen(dll.Pid, dll.StartFileTime, Decoy, now, FileOpKind.Delete));
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

        Assert.True(Party(o, dll).Frozen, Party(o, dll).Note);
        Assert.Equal(relay, o.Parties.Any(p => p.Pid == agent.Pid));
    }

    [Fact]
    public void With_the_relay_as_the_culprit_the_agent_above_a_wsl_and_everything_under_it_are_frozen()
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (_, shell) = s.Add(null, agent.Pid);
        var (_, outer) = s.WslUnder(shell);
        var (_, inner) = s.WslUnder(outer);   // the usual pair: wsl.exe and its own child wsl.exe
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Frozen(o, dll, "主");
        Frozen(o, agent, StopResponder.WslOriginRole);
        foreach (var id in new[] { shell, outer, inner }) Frozen(o, id, StopResponder.DescendantRole);
        Assert.Equal(5, o.Parties.Count);
    }

    [Theory]
    [InlineData(true)]    // no wsl.exe at all
    [InlineData(false)]   // a wsl.exe the person opened: no agent above it
    public void With_no_wsl_under_an_agent_only_the_relay_is_frozen(bool noWsl)
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();   // an agent with no wsl.exe under it
        if (!noWsl) { var (_, terminal) = s.Add(null); s.WslUnder(terminal); }
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        Frozen(o, dll, "主");
        Assert.Single(o.Parties);
    }

    [Fact]
    public void Each_agent_above_a_wsl_is_added_once_and_a_wsl_of_the_person_adds_nothing()
    {
        using var s = new Scene();
        var (_, a) = s.Agent();
        var (_, b) = s.Agent();
        var (_, terminal) = s.Add(null);
        s.WslUnder(a); s.WslUnder(a); s.WslUnder(b);
        var (_, mine) = s.WslUnder(terminal);
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        Frozen(o, a, StopResponder.WslOriginRole);
        Frozen(o, b, StopResponder.WslOriginRole);
        Assert.DoesNotContain(o.Parties, p => p.Pid == mine.Pid || p.Pid == terminal.Pid);
        Assert.Equal(6, o.Parties.Count);   // relay, two agents, three wsl
    }

    [Fact]
    public void Only_the_nearest_agent_above_a_wsl_is_added()
    {
        using var s = new Scene();
        var (_, outer) = s.Agent();
        var (_, near) = s.Add(null, outer.Pid, "cmd /c ping " + Marker);
        s.WslUnder(near);
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        Frozen(o, near, StopResponder.WslOriginRole);
        Assert.DoesNotContain(o.Parties, p => p.Pid == outer.Pid);
        Assert.Equal(3, o.Parties.Count);
    }

    // The reader of the history not reading: every registered agent is added late. The one above the wsl.exe is not listed twice and keeps its role.
    [Fact]
    public void With_the_registry_added_too_the_agent_above_a_wsl_is_listed_once_with_its_role()
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (_, idle) = s.Agent();
        s.WslUnder(agent);
        var (_, dll) = s.Relay();
        var now = DateTimeOffset.UtcNow;
        s.Book.Add(new FileOpen(dll.Pid, dll.StartFileTime, Decoy, now, FileOpKind.Delete));
        using var responder = new StopResponder(s.Book, Policy(), Agents, killOnClose: true);

        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero, false, sourceNotReading: true);

        Frozen(o, agent, StopResponder.WslOriginRole);
        Frozen(o, idle, StopResponder.RegisteredAgentRole);
        Assert.Equal(4, o.Parties.Count);
    }

    [Theory]
    [InlineData(true)]    // the wsl.exe has ended: nothing is added
    [InlineData(false)]   // the shell between has ended: the agent is still found through the record
    public void Something_ended_on_the_way(bool wslEnded)
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (sh, shell) = s.Add(null, agent.Pid);
        var (w, wsl) = s.WslUnder(shell);
        var (p, id) = wslEnded ? (w, wsl) : (sh, shell);
        p.Kill(); p.WaitForExit(5000); s.EndInRecord(id);
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        if (wslEnded) { Assert.Single(o.Parties); return; }
        Frozen(o, agent, StopResponder.WslOriginRole);
        Frozen(o, wsl, StopResponder.DescendantRole);
    }

    [Fact]
    public void A_wsl_gone_from_the_OS_but_not_yet_ended_in_the_record_adds_nothing()
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (w, _) = s.WslUnder(agent);
        w.Kill(); w.WaitForExit(5000);
        var (_, dll) = s.Relay();

        Assert.Single(s.Ring(new[] { dll }).Parties);
    }

    [Fact]
    public void An_agent_that_has_ended_is_listed_and_the_wsl_left_under_it_is_still_frozen()
    {
        using var s = new Scene();
        var (a, agent) = s.Agent();
        var (_, wsl) = s.WslUnder(agent);
        a.Kill(); a.WaitForExit(5000); s.EndInRecord(agent);
        var (_, dll) = s.Relay();

        var o = s.Ring(new[] { dll });

        Assert.False(Party(o, agent).Frozen);
        Assert.Equal(StopResponder.WslOriginRole, Party(o, agent).Role);
        Frozen(o, wsl, StopResponder.DescendantRole);
    }

    // A relay that has ended cannot be read, so it is not told apart: the old rule for an ended culprit with no known origin (every registered agent) still applies.
    [Fact]
    public void A_relay_that_has_already_ended_is_dealt_with_as_any_ended_culprit()
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (_, idle) = s.Agent();
        s.WslUnder(agent);
        var (d, dll) = s.Relay();
        d.Kill(); d.WaitForExit(5000);

        var o = s.Ring(new[] { dll });

        Frozen(o, agent, StopResponder.RegisteredAgentRole);
        Frozen(o, idle, StopResponder.RegisteredAgentRole);
    }

    // Several candidates: nothing is walked below anyone (the rule for candidates), so the wsl.exe under the agent is put in the list by itself: "終了する" must end it, or the delete inside WSL goes on.
    [Fact]
    public void With_the_relay_as_one_of_several_candidates_the_agent_and_its_wsl_are_added()
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        var (_, wsl) = s.WslUnder(agent);
        var (_, dll) = s.Relay();
        var (_, other) = s.Add(null);

        var o = s.Ring(new[] { dll, other });

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Frozen(o, dll, "候補");
        Frozen(o, agent, StopResponder.WslOriginRole);
        Frozen(o, wsl, StopResponder.DescendantRole);
    }

    [Theory]
    [InlineData(@"C:\WINDOWS\system32\DllHost.exe /Processid:{17696EAC-9568-4CF5-BB8C-82515AAD6C09}")]
    [InlineData("cmd /c ping")]
    public void A_culprit_that_is_not_the_relay_adds_no_agent_even_with_a_wsl_under_one(string line)
    {
        using var s = new Scene();
        var (_, agent) = s.Agent();
        s.WslUnder(agent);
        var (_, dll) = s.Relay(line);

        Assert.Equal(dll.Pid, Assert.Single(s.Ring(new[] { dll }).Parties).Pid);
    }
}
