using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;

namespace CcCanary.Service.Tests;

/// <summary>The two widths and the deadline of the "who touched the decoy" window: read, change (with the password), reset, saved across a restart, and in force at the next ring.</summary>
public class AttributionSettingsAdminTests
{
    private static AdminRequest Get() => new(AdminProtocol.GetAttributionSettingsKind);
    private static AdminRequest Set(int? before, int? after, int? deadline = 3000, string? pw = AdminHarness.Pw) =>
        new(AdminProtocol.SetAttributionSettingsKind, pw, WindowBeforeMs: before, WindowAfterMs: after, DeadlineMs: deadline);
    private static AdminRequest Reset(string? pw = AdminHarness.Pw) => new(AdminProtocol.ResetAttributionSettingsKind, pw);

    [Fact]
    public async Task Reading_needs_no_password_and_gives_the_defaults_at_first_over_the_real_pipe()
    {
        using var h = new AdminHarness(setPassword: false);
        var call = await h.Send(Get());
        Assert.True(call.IsOk, call.Detail);
        Assert.Equal(AdminResult.Done, call.Response!.Result);
        Assert.Equal(new AttributionSettings(2000, 100, 3000), call.Response.Attribution);
        Assert.Equal(new AttributionSettings(2000, 100, 3000), h.Status().AttributionWindow);   // the screen reads it from the status without elevation
    }

    [Fact]
    public async Task The_right_password_changes_both_values_and_the_status_and_the_file_show_them()
    {
        using var h = new AdminHarness();
        var res = (await h.Send(Set(3000, 500, 4500))).Response!;
        Assert.Equal(AdminResult.Done, res.Result);
        Assert.Contains("期限 4500 ミリ秒", res.Message);
        Assert.Equal(new AttributionSettings(3000, 500, 4500), res.Attribution);
        Assert.Equal(new AttributionSettings(3000, 500, 4500), (await h.Send(Get())).Response!.Attribution);
        Assert.Equal(new AttributionSettings(3000, 500, 4500), h.Status().AttributionWindow);
        Assert.Equal(new AttributionSettings(3000, 500, 4500), AttributionSettingsStore.Load(h.Opt.AttributionSettingsFile).Settings);
    }

    [Fact]
    public async Task A_wrong_or_missing_password_changes_nothing_and_checks_nothing_else_first()
    {
        using var h = new AdminHarness();
        foreach (var req in new[] { Set(3000, 500, 4000, "wrong-pw-0000"), Set(3000, 500, 4000, null), Set(5, 99999, 1, "wrong-pw-0000"), Reset("wrong-pw-0000") })
            Assert.Equal(AdminResult.WrongPassword, (await h.Send(req)).Response!.Result);   // an out-of-range value is not even looked at before the password is right
        Assert.Equal(AttributionSettings.Default, h.Engine.AttributionWindow);
        Assert.False(File.Exists(h.Opt.AttributionSettingsFile));
    }

    [Fact]
    public async Task No_password_set_yet_refuses_a_change()
    {
        using var h = new AdminHarness(setPassword: false);
        Assert.Equal(AdminResult.PasswordNotSet, (await h.Send(Set(3000, 500))).Response!.Result);
        Assert.Equal(AttributionSettings.Default, h.Engine.AttributionWindow);
    }

    [Theory]
    [InlineData(99, 250, 3000)]
    [InlineData(10001, 250, 3000)]
    [InlineData(2000, -1, 3000)]
    [InlineData(2000, 2001, 3000)]
    [InlineData(2000, 250, 499)]
    [InlineData(2000, 250, 10001)]
    [InlineData(2000, 250, 0)]
    [InlineData(2000, 700, 600)]      // deadline shorter than the after width
    [InlineData(2000, 600, 599)]      // one below the edge
    [InlineData(null, 250, 3000)]
    [InlineData(2000, null, 3000)]
    [InlineData(2000, 250, null)]
    public async Task A_value_outside_the_range_is_refused_with_the_reason_and_changes_nothing(int? before, int? after, int? deadline)
    {
        using var h = new AdminHarness();
        Assert.Equal(AdminResult.Done, (await h.Send(Set(3000, 500, 4000))).Response!.Result);
        var res = (await h.Send(Set(before, after, deadline))).Response!;
        Assert.Equal(AdminResult.BadRequest, res.Result);
        Assert.False(string.IsNullOrEmpty(res.Message));
        Assert.Equal(new AttributionSettings(3000, 500, 4000), h.Engine.AttributionWindow);   // the earlier value stays
        Assert.Equal(new AttributionSettings(3000, 500, 4000), AttributionSettingsStore.Load(h.Opt.AttributionSettingsFile).Settings);
    }

    [Fact]
    public async Task The_edges_of_the_ranges_are_accepted()
    {
        using var h = new AdminHarness();
        Assert.Equal(AdminResult.Done, (await h.Send(Set(2000, 600, 600))).Response!.Result);   // deadline = after width
        Assert.Equal(AdminResult.Done, (await h.Send(Set(100, 0, 500))).Response!.Result);
        Assert.Equal(new AttributionSettings(100, 0, 500), h.Engine.AttributionWindow);
        Assert.Equal(AdminResult.Done, (await h.Send(Set(10000, 2000, 10000))).Response!.Result);
        Assert.Equal(new AttributionSettings(10000, 2000, 10000), h.Engine.AttributionWindow);
    }

    [Fact]
    public async Task The_refusal_for_a_short_deadline_names_both_values()
    {
        using var h = new AdminHarness();
        var res = (await h.Send(Set(2000, 700, 600))).Response!;
        Assert.Equal(AdminResult.BadRequest, res.Result);
        Assert.Contains("期限は後の幅以上にしてください（後の幅 700 ミリ秒、期限 600 ミリ秒）", res.Message);
    }

    [Fact]
    public async Task Reset_goes_back_to_the_defaults_and_needs_the_password()
    {
        using var h = new AdminHarness();
        await h.Send(Set(4000, 700, 8000));
        Assert.Equal(new AttributionSettings(4000, 700, 8000), h.Engine.AttributionWindow);
        var res = (await h.Send(Reset())).Response!;
        Assert.Equal(AdminResult.Done, res.Result);
        Assert.Equal(AttributionSettings.Default, res.Attribution);          // all three go back, the deadline too
        Assert.Equal(3000, h.Engine.AttributionWindow.DeadlineMs);
        Assert.Equal(AttributionSettings.Default, AttributionSettingsStore.Load(h.Opt.AttributionSettingsFile).Settings);
    }

    [Fact]
    public async Task The_values_are_kept_when_the_service_starts_again_on_the_same_folder()
    {
        using var h = new AdminHarness();
        await h.Send(Set(6000, 900, 7500));
        using var again = new WatchEngine(h.Opt);
        again.Load();
        Assert.Equal(new AttributionSettings(6000, 900, 7500), again.AttributionWindow);
    }

    [Fact]
    public void An_unusable_file_is_set_aside_and_the_defaults_are_used_with_a_note()
    {
        using var h = new AdminHarness();
        File.WriteAllText(h.Opt.AttributionSettingsFile, "{\"Format\":1,\"WindowBeforeMs\":1,\"WindowAfterMs\":99999}");
        using var again = new WatchEngine(h.Opt);
        again.Load();
        Assert.Equal(AttributionSettings.Default, again.AttributionWindow);
        Assert.Contains(again.Notes, n => n.Contains("attribution settings"));
        Assert.True(File.Exists(h.Opt.AttributionSettingsFile + ".corrupt"));
    }

    [Fact]
    public async Task A_save_that_fails_keeps_the_old_values_and_says_so()
    {
        using var h = new AdminHarness();
        await h.Send(Set(3000, 500, 3500));
        // a folder where the new file must be written makes the save fail
        Directory.CreateDirectory(AttributionSettingsStore.TempPathFor(h.Opt.AttributionSettingsFile));
        var res = (await h.Send(Set(4000, 600, 9000))).Response!;
        Assert.Equal(AdminResult.Failed, res.Result);
        Assert.Equal(new AttributionSettings(3000, 500, 3500), h.Engine.AttributionWindow);
    }

    // A service that restarts on the file a previous version wrote (no deadline in it): the widths are kept, the deadline is the default.
    [Fact]
    public void A_file_whose_deadline_is_shorter_than_its_after_width_is_set_aside_and_the_defaults_are_used()
    {
        using var h = new AdminHarness();
        File.WriteAllText(h.Opt.AttributionSettingsFile, "{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":700,\"DeadlineMs\":600}");
        using var again = new WatchEngine(h.Opt);
        again.Load();
        Assert.Equal(AttributionSettings.Default, again.AttributionWindow);
        Assert.True(File.Exists(h.Opt.AttributionSettingsFile + ".corrupt"));
    }

    [Fact]
    public void A_file_of_the_previous_version_is_read_and_the_deadline_is_the_default()
    {
        using var h = new AdminHarness();
        File.WriteAllText(h.Opt.AttributionSettingsFile, "{\"Format\":1,\"WindowBeforeMs\":2500,\"WindowAfterMs\":250}");
        using var again = new WatchEngine(h.Opt);
        again.Load();
        Assert.Equal(new AttributionSettings(2500, 250, 3000), again.AttributionWindow);
        Assert.DoesNotContain(again.Notes, n => n.Contains("attribution settings"));
        Assert.False(File.Exists(h.Opt.AttributionSettingsFile + ".corrupt"));
    }

    // The deadline in the settings is what a real ring waits (no test override): a 0.5 s deadline ends the wait for an unknown opponent well before the 3 s default would.
    [Fact]
    public async Task A_changed_deadline_is_what_the_next_ring_waits_through_the_engine()
    {
        using var h = new AdminHarness(settingsDeadline: true);
        Assert.Equal(AdminResult.Done, (await h.Send(Set(2000, 100, 500))).Response!.Result);
        string decoy = h.FirstHeadFile();                       // nothing is on record: the ring can only wait and give up
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Attribution is not null, 15000), "the ring was not handled");
        long took = sw.ElapsedMilliseconds;
        Assert.True(del.WaitForExit(15000));
        Assert.Equal("Unknown", h.Status().Attribution);
        Assert.True(took < 2500, "the ring waited " + took + " ms: longer than the changed 500 ms deadline plus its margin (the default is 3000)");
    }

    // A ring whose only request on the decoy began 2.6 s before it: outside the default 2 s, inside a 5 s width.
    private static async Task<StatusResponse> RingWithAnOldOpen(AdminHarness h, System.Diagnostics.Process p)
    {
        string decoy = h.FirstHeadFile();
        var id = AdminHarness.Id(p);
        h.Src.Emit(new ProcessBirth(new ProcessIdentity(p.Id, DateTimeOffset.UtcNow.AddMinutes(-5).UtcDateTime.ToFileTimeUtc()), 1, "x.exe", null, null));
        h.Src.Emit(new FileOpen(p.Id, null, decoy, DateTimeOffset.UtcNow.AddMilliseconds(-2600), FileOpKind.Create));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Attribution is not null), "the ring was not handled");
        Assert.True(del.WaitForExit(15000));
        await Task.CompletedTask;
        return h.Status();
    }

    [Fact]
    public async Task A_changed_before_width_decides_the_next_ring_through_the_engine()
    {
        using (var h1 = new AdminHarness(attributionWait: TimeSpan.FromMilliseconds(300)))
        {
            var s = await RingWithAnOldOpen(h1, h1.Kids.Sleeper());
            Assert.Equal("Unknown", s.Attribution);                 // 2.6 s is outside the default 2 s
        }
        using var h = new AdminHarness(attributionWait: TimeSpan.FromMilliseconds(300));
        Assert.Equal(AdminResult.Done, (await h.Send(Set(5000, 250))).Response!.Result);
        var st = await RingWithAnOldOpen(h, h.Kids.Sleeper());
        Assert.Equal("Unique", st.Attribution);                     // inside 5 s: a plain open with no access given is a candidate
        Assert.Single(st.Stopped!);
    }

    [Fact]
    public async Task A_plain_open_with_no_access_names_the_opponent_and_freezes_it_through_the_engine()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper, kind: FileOpKind.Create);
        Assert.Equal("Unique", h.Status().Attribution);
        Assert.True(AdminHarness.IsFrozen(sleeper));
    }

    [Fact]
    public async Task The_services_own_open_is_left_out_so_the_other_opponent_is_unique()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.FirstHeadFile();
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(sleeper), 1, "ping.exe", null, null));
        // the policy of the harness names this test process as "us": its own open of the decoy must not make the ring "multiple"
        h.Src.Emit(new ProcessBirth(new ProcessIdentity(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-5).UtcDateTime.ToFileTimeUtc()), 1, "testhost.exe", null, null));
        h.Src.Emit(new FileOpen(Environment.ProcessId, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Create));
        h.Src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Create));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count >= 1));
        Assert.True(del.WaitForExit(15000));
        Assert.Equal("Unique", h.Status().Attribution);
        Assert.Equal(sleeper.Id, Assert.Single(h.Status().Stopped!).Pid);
        await Task.CompletedTask;
    }
}
