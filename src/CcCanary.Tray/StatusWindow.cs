using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;

namespace CcCanary.Tray;

// Scenes 01 / 14 / 05: the whole state, each place with its state name, usable decoys n／256, the last checked time.
// All words come from StatusViewModel. What the service does not tell (detections in the last hour, "check again", search, sort, where a ring was) is left out.
public sealed class StatusWindow : PageView
{
    public static string Tutorial => Words.T("チュートリアル");
    public static string GuideButton => Words.T("チュートリアルを開く");
    public static string AddButton => Words.T("場所を足す");
    public static string RemoveButton => Words.T("外す");
    public static string OpenButton => Words.T("フォルダを開く");
    public static string ServicesButton => Words.T("サービスの状態を見る");
    public static string DetectionButton => Words.T("検知アラートを開く");
    public static string AgreeButton => Words.T("承知しました");
    public static string FixButton => Words.T("対策します");
    public static string ConfirmingLine => Words.T("囮が鳴りました。検知かどうかを判定しています");
    public static string NextStepLine => Words.T("PC を再起動してください。それでも繋がらない時は、インストーラをもう一度実行してください");

    /// <summary>"場所を足す" pressed (the tray opens the window that picks the folder).</summary>
    public Action? AddPlaceRequested { get; set; }
    /// <summary>"外す" pressed on a place (its path; the tray starts CcCanary.Window.exe).</summary>
    public Action<string>? RemovePlaceRequested { get; set; }
    /// <summary>"承知しました" pressed on the notice about UAC (it goes away).</summary>
    public Action? NoticeAgreed { get; set; }
    /// <summary>"対策します" pressed on the notice about UAC.</summary>
    public Action? NoticeFixRequested { get; set; }
    /// <summary>"はじめの案内を開く" pressed.</summary>
    public Action? GuideRequested { get; set; }
    /// <summary>"検知の窓を開く" pressed.</summary>
    public Action? DetectionRequested { get; set; }
    /// <summary>"フォルダを開く" pressed (a test puts its own here).</summary>
    public Action<string> OpenFolder { get; set; } = path => Start("explorer.exe", ExplorerArguments(path));

    /// <summary>The folder quoted for explorer. A drive root goes bare: its backslash before a closing quote would be read as part of the name.</summary>
    public static string ExplorerArguments(string path) => StatusViewModel.IsDriveRoot(path) ? path : "\"" + path + "\"";
    /// <summary>"サービスの状態を見る" pressed (a test puts its own here).</summary>
    public Action OpenServices { get; set; } = () => Start("services.msc", "");

    private string? _shown;
    private TextBlock? _serviceLine;

    public StatusWindow() : base(NavPage.Home) { }

    /// <summary>The mark and its colour for a whole state (also the tray menu's).</summary>
    public static (Glyph Icon, string Colour) Mark(ServiceCondition c) => c switch
    {
        ServiceCondition.Watching => (Glyph.ShieldCheck, Keys.Accent),
        ServiceCondition.Alert => (Glyph.Octagon, Keys.Accent),
        ServiceCondition.Confirming => (Glyph.Search, Keys.Caution),
        ServiceCondition.Paused => (Glyph.Pause, Keys.Caution),
        _ => (Glyph.Warning, Keys.Caution),
    };

    public void Update(StatusViewModel vm)
    {
        // Built again only when something but the time of the answer changed: this window is updated every few seconds, and a button replaced between press and release loses the click.
        string key = Words.Current + System.Text.Json.JsonSerializer.Serialize(vm with { ServiceLine = "" });
        if (key == _shown) { if (_serviceLine != null) _serviceLine.Text = vm.ServiceLine; return; }
        _shown = key;
        _serviceLine = null;

        Tone = vm.Condition is ServiceCondition.Alert or ServiceCondition.Confirming ? CanaryTone.Alert : CanaryTone.Normal;
        bool confirming = vm.Connected && vm.Condition == ServiceCondition.Confirming;
        Shell.ShowBand = confirming;
        if (!vm.Connected) ShowDisconnected(vm);
        else if (confirming) ShowConfirming(vm);
        else ShowPlaces(vm);
    }

    // Scene 14, the service does not answer.
    private void ShowDisconnected(StatusViewModel vm)
    {
        Shell.Header = Kit.Headline(Glyph.Warning, vm.Headline, Keys.Caution);
        Shell.Corner = Kit.Canary(CanaryPose.Stand);
        Shell.Body = Kit.Column(Metrics.Gap,
            vm.Note is null ? null : Kit.Card(Kit.IconLine(Glyph.Warning, vm.Note, Metrics.TitleText, Keys.Caution)),
            Kit.Card(Kit.Column(10, Kit.IconLine(Glyph.Calendar, vm.LastCheckedLine), Kit.IconLine(Glyph.Refresh, NextStepLine))),
            Notice(vm));
        // Only while the service answers can anything be set, so there is no password, place or settings button here.
        Shell.Footer = UiKit.Wrap([Kit.PrimaryButton(ServicesButton, Glyph.External, () => OpenServices())]);
    }

    // Scene 05. The answer has neither the place that rang nor the seconds gone by, so only the sentence and the state are shown.
    private void ShowConfirming(StatusViewModel vm)
    {
        Shell.Header = null;
        Shell.Corner = null;
        var said = new Grid { Margin = new Thickness(0, Metrics.SideMargin, 0, 0) };
        said.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        said.ColumnDefinitions.Add(new ColumnDefinition());
        said.Children.Add(Kit.WarningCanary(CanaryPose.Stand, 300));
        var bubble = Kit.Bubble(ConfirmingLine);
        Grid.SetColumn(bubble, 1);
        said.Children.Add(bubble);
        var state = Kit.Headline(Glyph.Search, vm.Headline, Keys.Caution);
        Shell.Body = Kit.Column(Metrics.Gap, said, Kit.Card(state), Kit.Card(Kit.IconLine(Glyph.Calendar, vm.LastCheckedLine)));
        Shell.Footer = null;
    }

    // Scene 01, and scene 14 while some places are not fully watched.
    private void ShowPlaces(StatusViewModel vm)
    {
        var (icon, colour) = Mark(vm.Condition);
        var head = Kit.Headline(icon, vm.Headline, colour, (Glyph.Calendar, vm.LastCheckedLine));
        // The next thing a new user has to do, above everything else.
        Border? guide = null;
        if (vm.Guide != null)
        {
            var words = Kit.Text(vm.Guide, Metrics.TitleText, bold: true);
            words.VerticalAlignment = VerticalAlignment.Center;
            var open = Kit.PrimaryButton(GuideButton, Glyph.ArrowRight, () => GuideRequested?.Invoke());
            open.Height = 68;
            open.Margin = new Thickness(0, 0, 0, 0);
            var line = new DockPanel();
            DockPanel.SetDock(open, Dock.Right);
            line.Children.Add(open);
            line.Children.Add(words);
            guide = Kit.Card(line, new Thickness(24, 12, 14, 12));
            guide.SetResourceReference(Border.BorderBrushProperty, Keys.Accent);
        }
        Shell.Header = head;
        Shell.Corner = Kit.Canary(vm.Condition == ServiceCondition.Alert ? CanaryPose.Halt : CanaryPose.Stand);

        var body = new DockPanel();
        void Top(FrameworkElement? e)
        {
            if (e is null) return;
            e.Margin = new Thickness(0, 0, 0, Metrics.Gap - 4);
            DockPanel.SetDock(e, Dock.Top);
            body.Children.Add(e);
        }
        var notice = Notice(vm);
        Top(guide);
        Top(notice);
        bool gapCard = vm.Condition == ServiceCondition.Partial && vm.Gaps.Count > 0;
        if (gapCard) Top(Gaps(vm.Gaps));

        // The counts by state, and at the far end of the same line which service answered and when.
        var c = vm.Counts;
        var chips = vm.Rows.Count == 0 ? null : Kit.Line(14,
            Kit.Chip(Glyph.ShieldCheck, Keys.Good, Words.T("見張れている {0}", c.Watching)),
            Kit.Chip(Glyph.Warning, Keys.Caution, Words.T("一部欠け {0}", c.Partial)),
            Kit.Chip(Glyph.Error, Keys.Danger, Words.T("見張れていない {0}", c.NotWatching)),
            c.Other > 0 ? Kit.Chip(Glyph.Clock, Keys.Muted, Words.T("そのほか {0}", c.Other)) : null);
        var service = _serviceLine = Kit.Text(vm.ServiceLine, Metrics.SmallText - 4, Keys.Muted);
        service.HorizontalAlignment = HorizontalAlignment.Right;
        service.VerticalAlignment = VerticalAlignment.Bottom;
        var countsLine = new Grid();
        if (chips != null) { chips.HorizontalAlignment = HorizontalAlignment.Left; countsLine.Children.Add(chips); }
        countsLine.Children.Add(service);
        Top(countsLine);

        if (vm.Rows.Count > 0) body.Children.Add(Places(vm, showReason: !gapCard));
        else body.Children.Add(new Border { VerticalAlignment = VerticalAlignment.Top, Child = Kit.Card(Kit.IconLine(Glyph.Folder, vm.Note ?? "")) });
        if (gapCard)
        {
            // The reasons and the whole table do not fit together: the page scrolls, the reasons first.
            body.LastChildFill = false;
            foreach (FrameworkElement child in body.Children) DockPanel.SetDock(child, Dock.Top);
            Shell.Body = Kit.Scroll(body);
        }
        else
        {
            // With nothing above them the counts stand beside the canary's feet, as in scene 01, and the table gets the room.
            if (guide is null && notice is null) body.Margin = new Thickness(0, -34, 0, 0);
            Shell.Body = body;
        }

        var buttons = new List<System.Windows.Controls.Button>();
        if (vm.Condition == ServiceCondition.Alert) buttons.Add(Kit.PrimaryButton(DetectionButton, Glyph.Octagon, () => DetectionRequested?.Invoke()));
        // The settings and the password are on the settings screen (left column), not here again. While no password is set the way to it is the guide at the top.
        // One orange button at a time: the guide or the detection, when there is one.
        bool primary = vm.Guide == null && vm.Condition != ServiceCondition.Alert;
        if (!vm.PasswordNeeded) buttons.Add(primary
            ? Kit.PrimaryButton(AddButton, Glyph.Plus, () => AddPlaceRequested?.Invoke())
            : Kit.SecondaryButton(AddButton, Glyph.Plus, () => AddPlaceRequested?.Invoke()));
        Shell.Footer = buttons.Count == 0 ? null : UiKit.Wrap(buttons);
    }

    private static Border Gaps(IReadOnlyList<PlaceRow> gaps)
    {
        var lines = Kit.Column(6, [.. gaps.Select(g => (UIElement)Kit.IconLine(Glyph.Warning, Words.T("{0}　{1}", g.Path, g.GapReason ?? g.StateName), Metrics.SmallText + 2, Keys.Caution, 30))]);
        return Kit.Card(Kit.Column(8, Kit.Text(Words.T("欠けている場所と理由"), Metrics.Text, bold: true), lines), new Thickness(24, 12, 24, 12));
    }

    private Border Places(StatusViewModel vm, bool showReason) => Kit.Table(
        [new(2.7, GridUnitType.Star), new(2.4, GridUnitType.Star), new(2.0, GridUnitType.Star), new(2.4, GridUnitType.Star), new(3.0, GridUnitType.Star)],
        [Words.T("場所"), Words.T("状態"), Words.T("使える囮"), Words.T("最後に確かめた時刻"), Words.T("操作")],
        vm.Rows.Select(r =>
        {
            var (glyph, colour) = r.State switch
            {
                PlaceState.P2Watching => (Glyph.ShieldCheck, Keys.Good),
                PlaceState.P4CannotPlace => (Glyph.Error, Keys.Danger),
                _ => (Glyph.Warning, Keys.Caution),
            };
            var name = Kit.Column(0, UiKit.OneLine(r.Name, Metrics.Text - 2, bold: true), UiKit.OneLine(r.Path, Metrics.SmallText - 3));
            var folder = new DockPanel();
            var mark = Kit.Icon(Glyph.Folder, 38);
            mark.Margin = new Thickness(0, 0, 14, 0);
            DockPanel.SetDock(mark, Dock.Left);
            folder.Children.Add(mark);
            folder.Children.Add(name);
            // The state is always written as words; the mark and the colour are only a help.
            var state = Kit.Column(2,
                Kit.Line(10, Kit.Icon(glyph, 30, colour), Kit.Text(r.StateName, Metrics.SmallText)),
                showReason && r.GapReason != null ? Kit.Text(r.GapReason, Metrics.SmallText - 5, Keys.Caution) : null);
            double fraction = r.Total > 0 ? (double)r.Usable / r.Total : 0;
            var open = Kit.SmallButton(OpenButton, () => OpenFolder(r.Path));
            System.Windows.Controls.Button? remove = null;
            // Only where the operation table allows removing this place now; the password is asked in CcCanary.Window's own window.
            if (UserOperations.CanRemovePlace(vm.Condition, r.State)) remove = Kit.SmallButton(RemoveButton, () => RemovePlaceRequested?.Invoke(r.Path));
            open.Padding = new Thickness(14, 0, 14, 0);
            if (remove != null) remove.Padding = new Thickness(16, 0, 16, 0);
            return new UIElement?[]
            {
                folder,
                state,
                Kit.Line(12, Kit.Ring(fraction, 40), Kit.Text(r.DecoyText, Metrics.SmallText)),
                Kit.Text(r.CheckedText, Metrics.SmallText + 2),
                Kit.Line(10, open, remove),
            };
        }));

    // B57: the UAC notice, until it is agreed to (then only on the settings screen). Also while the service is stopped.
    private Border? Notice(StatusViewModel vm)
    {
        if (vm.ElevationNotice is null) return null;
        var buttons = Kit.Line(10,
            Kit.SmallButton(AgreeButton, () => NoticeAgreed?.Invoke()),
            Kit.SmallButton(FixButton, () => NoticeFixRequested?.Invoke()));
        buttons.VerticalAlignment = VerticalAlignment.Center;
        buttons.Margin = new Thickness(16, 0, 0, 0);
        var line = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        line.Children.Add(buttons);
        var words = Kit.Text(vm.ElevationNotice, Metrics.SmallText);
        words.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(words);
        return Kit.Card(line, new Thickness(20, 8, 12, 8));
    }

    private static void Start(string file, string arguments)
    {
        try { using var p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            MessageBox.Show(Words.T("開けませんでした（{0}）", e.Message), "CC Canary");
        }
    }
}
