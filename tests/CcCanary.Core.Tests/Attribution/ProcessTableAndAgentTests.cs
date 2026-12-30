using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

public class ProcessTableAndAgentTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();
    private static ProcessBirth Born(int pid, int parent, int startSecAgo, string img, string? cmd = null)
        => new(new ProcessIdentity(pid, Ft(T0.AddSeconds(-startSecAgo))), parent, img, null, cmd);

    [Fact]
    public void The_chain_is_walked_up_through_a_relay_that_already_ended()
    {
        var t = new ProcessTable();
        t.Add(Born(10, 1, 100, "claude.exe"));
        t.Add(Born(20, 10, 90, "bash.exe"));
        t.Add(Born(30, 20, 80, "rm.exe"));
        t.End(new ProcessDeath(20, null, T0.AddSeconds(-70)));   // the relay is gone, the child lives on
        var chain = t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-80))));
        Assert.Equal(new[] { 20, 10 }, chain.Select(c => c.Pid));
    }

    [Fact]
    public void A_stale_parent_pid_reused_by_a_later_process_is_not_followed()
    {
        var t = new ProcessTable();
        t.Add(Born(20, 1, 100, "bash.exe"));
        t.Add(Born(30, 20, 90, "rm.exe"));
        t.End(new ProcessDeath(20, null, T0.AddSeconds(-95)));      // ended before the child began: PID 20 in the child is stale... (kept inconsistent on purpose)
        t.Add(Born(20, 1, 10, "other.exe"));                        // a later user of PID 20
        Assert.Empty(t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-90)))));
    }

    [Fact]
    public void A_missing_parent_stops_the_chain_and_a_loop_cannot_hang_it()
    {
        var t = new ProcessTable();
        t.Add(Born(30, 999, 80, "rm.exe"));
        Assert.Empty(t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-80)))));
        t.Add(Born(40, 41, 50, "a.exe"));
        t.Add(Born(41, 40, 50, "b.exe"));
        Assert.True(t.Ancestors(new ProcessIdentity(40, Ft(T0.AddSeconds(-50)))).Count <= 2);
    }

    // B49-6 (design D3, line 85): was "the outermost registered one"; the design says the nearest one (the sub-agent is the origin; what is above or beside it is not).
    [Fact]
    public void The_origin_agent_is_the_nearest_registered_one_and_nothing_above_it_is_taken()
    {
        var t = new ProcessTable();
        t.Add(Born(5, 1, 200, "WindowsTerminal.exe"));
        t.Add(Born(10, 5, 100, "claude.exe"));
        t.Add(Born(15, 10, 95, "claude.exe"));      // an agent started by an agent
        t.Add(Born(20, 15, 90, "bash.exe"));
        t.Add(Born(30, 20, 80, "rm.exe"));
        var reg = AgentRegistry.Default();
        var origin = reg.Origin(t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-80)))));
        Assert.Equal(15, origin!.Pid);
    }

    [Fact]
    public void A_process_that_is_itself_a_registered_agent_is_its_own_origin_and_one_that_is_not_takes_the_nearest_above()
    {
        var t = new ProcessTable();
        t.Add(Born(10, 1, 100, "claude.exe"));
        t.Add(Born(15, 10, 95, "claude.exe"));
        t.Add(Born(30, 15, 80, "rm.exe"));
        var reg = AgentRegistry.Default();
        var self = t.Find(new ProcessIdentity(15, Ft(T0.AddSeconds(-95))))!;
        Assert.Equal(15, reg.Origin(self, t.Ancestors(self.Identity))!.Pid);                 // itself, not the one above it
        var rm = t.Find(new ProcessIdentity(30, Ft(T0.AddSeconds(-80))))!;
        Assert.Equal(15, reg.Origin(rm, t.Ancestors(rm.Identity))!.Pid);                     // the nearest above
        Assert.Null(reg.Origin(null, Array.Empty<ProcessRecord>()));
    }

    [Fact]
    public void One_registered_agent_above_is_the_origin_with_a_relay_or_the_explorer_in_between_and_none_means_none()
    {
        var t = new ProcessTable();
        t.Add(Born(5, 1, 200, "explorer.exe"));
        t.Add(Born(10, 5, 100, "claude.exe"));
        t.Add(Born(20, 10, 90, "bash.exe"));        // a relay that is not registered
        t.Add(Born(30, 20, 80, "rm.exe"));
        var reg = AgentRegistry.Default();
        Assert.Equal(10, reg.Origin(t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-80)))))!.Pid);
        Assert.Null(reg.Origin(t.Ancestors(new ProcessIdentity(10, Ft(T0.AddSeconds(-100))))));   // only the explorer above (no registered agent)
    }

    [Fact]
    public void No_agent_in_the_chain_means_no_origin()
    {
        var t = new ProcessTable();
        t.Add(Born(10, 1, 100, "explorer.exe"));
        t.Add(Born(30, 10, 80, "rm.exe"));
        Assert.Null(AgentRegistry.Default().Origin(t.Ancestors(new ProcessIdentity(30, Ft(T0.AddSeconds(-80))))));
    }

    [Fact]
    public void Node_is_an_agent_only_with_the_agents_command_line()
    {
        var reg = AgentRegistry.Default();
        var plain = new ProcessRecord(new ProcessIdentity(1, 1), 0, "node.exe", null, "node server.js", null);
        var claude = new ProcessRecord(new ProcessIdentity(2, 1), 0, "node.exe", null, "node C:\\x\\@anthropic-ai\\claude-code\\cli.js", null);
        var codex = new ProcessRecord(new ProcessIdentity(3, 1), 0, "node.exe", null, "node @openai/codex/bin/codex.js", null);
        Assert.Null(reg.Match(plain));
        Assert.Equal("Claude Code", reg.Match(claude)!.Name);
        Assert.Equal("Codex", reg.Match(codex)!.Name);
    }
}
