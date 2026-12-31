using System.Text.RegularExpressions;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Settings;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Language;

// 1.6.0: the history screen, the advanced settings and the UAC notice, in English.
public class EnglishHistorySettingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static void NoJapanese(IEnumerable<string?> said)
    {
        foreach (var s in said) Assert.False(s is not null && Guards.IsJapanese(s), s);
    }

    private static HistoryItem Item(int days, bool ended = true, bool resumed = false, HistoryOutcomes? outcomes = null, bool awaiting = false, int places = 1, params HistoryVerdictInfo[] verdicts) =>
        new(Now.AddDays(-days).AddHours(-2), resumed, Now.AddDays(-days).AddHours(-1), ended ? Now.AddDays(-days) : null,
            Enumerable.Range(0, places).Select(i => @"E:\w" + i).ToArray(), places, verdicts, verdicts.Length == 0 ? 0 : verdicts.Length + 2,
            outcomes ?? new(0, 0, 0, 0, 0, 0, 0), awaiting);

    private static HistoryViewModel Vm(HistoryResponse? data, HistoryOutcomeKind kind = HistoryOutcomeKind.Ok, bool unreachable = false) =>
        HistoryViewModel.From(new HistoryScreenState(kind, data), Enumerable.Range(0, 5).Select(i => new PlaceStatus(@"E:\gap" + i, PlaceState.P3PartialGap)).ToArray(), TimeZoneInfo.Utc, 0, unreachable);

    private static IEnumerable<string?> Said(HistoryViewModel v) =>
        new[] { v.Status, v.LastDetection, v.Range, v.WatchedProblem, v.Empty, v.NotShownLine, v.UnreadableLine, v.GapLine, v.ReadAt, v.UnwrittenLine, v.UnreachableLine }
            .Concat(v.Days.SelectMany(d => d.Extra.Append(d.Main).Append(d.Watched)))
            .Concat(v.Rows.SelectMany(r => new[] { r.When, r.Resumed, r.Place, r.Verdict, r.End }));

    [Fact]
    public void The_history_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        var items = new[]
        {
            Item(0, false, false, new(1, 2, 3, 4, 5, 6, 7), true, 3, new("AI", "a.exe"), new("Script", null), new("Unknown", "WSL の受け渡し役（DllHost.exe）"), new("Unknown", null)),
            Item(1, true, true, places: 0),
            Item(3, false),
        };
        var v = Vm(new HistoryResponse(1, true, items, 2, 1, Now.AddDays(-4), Enumerable.Repeat((byte)15, 100).ToArray(), Now, 3));

        Assert.Equal(@"E:\w0 and 2 more", v.Rows[0].Place);
        Assert.Equal("AI agent (a.exe), Script, AI or script unknown (WSL relay (DllHost.exe)), Unknown, 2 more", v.Rows[0].Verdict);
        Assert.Equal("No end recorded. As of 11:00: Ended: 1, Unfrozen: 2, Already gone: 3, Continued without freezing: 4, Not handled yet (frozen): 5, "
            + "Not handled yet (not frozen): 6, No details: 7, waiting for acknowledgment", v.Rows[0].End);
        Assert.Equal(("Resumed after restart", "No folder recorded", "Unknown", "No record of targeted processes"), (v.Rows[1].Resumed, v.Rows[1].Place, v.Rows[1].Verdict, v.Rows[1].End));
        Assert.Equal("2 more records are not shown here", v.NotShownLine);
        Assert.Equal("Unreadable records: 1", v.UnreadableLine);
        Assert.Equal("3 detections could not be recorded. Check the free disk space.", v.UnwrittenLine);
        Assert.Equal("Last triggered (in readable records): 12/26 10:00", v.LastDetection);
        Assert.Equal("12/13 to 12/26", v.Range);
        Assert.Equal("Read at 12:00", v.ReadAt);
        Assert.StartsWith(@"Right now does not count as watched time, because some folders are not watched: E:\gap0, E:\gap1, E:\gap2 and 2 more. ", v.GapLine);
        Assert.Contains(v.Days, d => d.Main == "Resumed");
        Assert.Contains(v.Days, d => d.Main == "1");
        Assert.Contains(v.Days, d => d.Watched == "No watch record");
        NoJapanese(Said(v));

        var one = Vm(new HistoryResponse(1, true, [Item(0, outcomes: new(1, 0, 0, 0, 0, 0, 0))], 1, 0, null, null, Now, 1));
        Assert.Equal("Ended: 1 (ended 12:00)", one.Rows[0].End);
        Assert.Equal("1 more record is not shown here", one.NotShownLine);
        Assert.Equal("1 detection could not be recorded. Check the free disk space.", one.UnwrittenLine);
        Assert.Equal("Could not read the watched time", one.WatchedProblem);
    }

    [Fact]
    public void Every_state_of_the_history_has_no_Japanese_and_never_says_zero_or_safe()
    {
        using var _ = Words.Use(UiLanguage.English);
        var datas = new HistoryResponse?[]
        {
            null,
            new(1, true, [], 0, 0, null, [], Now),
            new(1, true, [], 3, 0, Now.AddDays(-20), [1], Now),
            new(1, true, [Item(5)], 3, 0, Now.AddDays(-4), [15], Now),
        };
        var forbidden = new Regex(@"(?<![0-9])\b0 (more )?(detections?|records?)\b|\bsafe\b", RegexOptions.IgnoreCase);
        foreach (var kind in Enum.GetValues<HistoryOutcomeKind>())
            foreach (var data in datas)
                foreach (bool unreachable in new[] { false, true })
                {
                    var v = Vm(data, kind, unreachable);
                    NoJapanese(Said(v));
                    Assert.DoesNotContain(Said(v), s => s is not null && forbidden.IsMatch(s));
                    Assert.DoesNotContain(v.Days, d => d.Main == "0");
                }
        NoJapanese([HistoryViewModel.ReadingLine, HistoryViewModel.NotConnectedLine, HistoryViewModel.OldServiceLine, HistoryViewModel.UnavailableLine, HistoryViewModel.NoRecords,
            HistoryViewModel.NothingToShow, HistoryViewModel.CarriedDay, HistoryViewModel.Unreachable, HistoryViewModel.BeforeUnreachable, HistoryViewModel.Explanation]);
    }

    [Fact]
    public void The_explanation_names_the_labels_the_screen_shows()
    {
        using var _ = Words.Use(UiLanguage.English);
        Assert.Contains("\"" + Words.T("続き") + "\"", HistoryViewModel.Explanation);
        Assert.Contains("\"" + HistoryViewModel.CarriedDay + "\"", HistoryViewModel.Explanation);
    }

    [Fact]
    public void The_advanced_settings_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        var status = new StatusResponse(default, ServiceCondition.Watching, default, [], "1.6.0", Now, AttributionWindow: new(2000, 100, 3000));
        var vm = AttributionSettingsViewModel.From(status);
        Assert.Equal("Current: before 2000 ms, after 100 ms, deadline 3000 ms (default)", vm.CurrentLine);
        Assert.Equal("Current: before 2000 ms, after 250 ms, deadline 3000 ms", AttributionSettingsViewModel.From(status with { AttributionWindow = new(2000, 250, 3000) }).CurrentLine);
        Assert.Equal("Range 100–10000, default 2000", AttributionSettingsWording.BeforeHint);
        Assert.Equal("Enter whole numbers: window before must be 100–10000 ms (entered: 1); window after must be 0–2000 ms (entered: 9999)",
            AttributionSettings.Problem(1, 9999, 3000));
        Assert.Equal("Enter \"Window before\" as a whole number of milliseconds (100–10000). Enter \"Deadline\" as a whole number of milliseconds (500–10000)",
            vm.PlanChange("x", "100", "").Problem);
        Assert.Equal("Already set to the default values", vm.PlanReset().Problem);

        var lines = Enum.GetValues<AdminResult>().Select(r => AttributionReply.Line(new AdminResponse(r, "", WaitSeconds: 1))).ToList();
        Assert.Contains("Wrong password (the values were not changed)", lines);
        Assert.Contains("Too many wrong attempts. Wait 1 more second (the values were not changed)", lines);
        Assert.Contains("Couldn't save the settings (the old values are still in use)", lines);
        Assert.Contains("Changed. Applies from the next time a decoy is triggered.", lines);
        NoJapanese(lines);
        NoJapanese([AttributionSettingsViewModel.From(null).CurrentLine, AttributionSettingsViewModel.From(null).Warning,
            AttributionSettingsViewModel.From(status with { AttributionWindow = null }).Warning,
            AttributionSettings.Problem(null, 1, 1), AttributionSettings.Problem(100, 1000, 600),
            AttributionSettingsWording.WindowTitle, AttributionSettingsWording.PasswordHeading, AttributionSettingsWording.PasswordWhat, AttributionSettingsWording.TutorialWhat,
            AttributionSettingsWording.MoreButton, AttributionSettingsWording.Heading, AttributionSettingsWording.What, AttributionSettingsWording.Effect, AttributionSettingsWording.WhenEffective,
            AttributionSettingsWording.BeforeLabel, AttributionSettingsWording.AfterLabel, AttributionSettingsWording.DeadlineLabel, AttributionSettingsWording.DeadlineWhat,
            AttributionSettingsWording.ChangeButton, AttributionSettingsWording.ResetButton, AttributionSettingsWording.Launched, AttributionSettingsWording.NoChange,
            AttributionSettingsWording.AlreadyDefault, AttributionSettingsWording.CannotRead, AttributionSettingsWording.AfterHint, AttributionSettingsWording.DeadlineHint,
            AttributionSettingsWording.DefaultLine]);
    }

    [Fact]
    public void The_UAC_notice_in_English()
    {
        using var _ = Words.Use(UiLanguage.English);
        Assert.Equal("UAC prompts are turned off. On this PC, an AI with administrator rights could stop CC Canary and delete files.", ElevationWording.Headline(ElevationVerdict.NoPrompt));
        Assert.Equal("Can't check the UAC settings. On this PC, an AI with administrator rights could stop CC Canary and delete files.", ElevationWording.Headline(ElevationVerdict.Unknown));
        Assert.Equal("To fix this, open \"Change User Account Control settings\" in Windows and choose a level that shows a prompt.", ElevationWording.Detail(ElevationVerdict.Unknown));
        Assert.Null(ElevationWording.Headline(ElevationVerdict.Prompts));
    }
}
