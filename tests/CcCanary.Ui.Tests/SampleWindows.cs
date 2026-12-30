using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.State;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Ui.Tests;

// The two sample windows: scene 01 (everyday) and scene 06 (warning), made of the shared parts only, to lay beside the decided pictures.
// The values are the pictures' own examples. What the program does not have is left out and the rest closes up
// (search, sort, detections in the last hour, "check again", the graph, the guess about what kind of program it was).
internal static class SampleWindows
{
    public static CanaryShell Watching()
    {
        var shell = new CanaryShell();
        shell.SetNavigation(
            new NavItem(Glyph.Home, "見張りの状態", Selected: true),
            new NavItem(Glyph.Folder, "場所を足す"),
            new NavItem(Glyph.Gear, "詳細設定"));
        shell.Header = Kit.Headline(Glyph.ShieldCheck, "見張り中", facts: (Glyph.Calendar, "最後に確かめた時刻 12:40"));

        var counts = Kit.Line(14,
            Kit.Chip(Glyph.ShieldCheck, Keys.Good, "見張れている 6"),
            Kit.Chip(Glyph.Warning, Keys.Caution, "一部欠け 0"),
            Kit.Chip(Glyph.Error, Keys.Danger, "見張れていない 0"));
        counts.HorizontalAlignment = HorizontalAlignment.Left;
        counts.Margin = new Thickness(0, 0, 0, Metrics.Gap);

        (string Name, string Path)[] places =
        [
            ("Projects", @"C:\Projects"), ("Data", @"D:\Data"), ("Reports", @"D:\Work\Reports"),
            ("Photos", @"D:\Photos"), ("Backup", @"E:\Backup"), ("Shared", @"F:\Shared"),
        ];
        var table = Kit.Table(
            [new(3, GridUnitType.Star), new(2.4, GridUnitType.Star), new(2.4, GridUnitType.Star), new(2.2, GridUnitType.Star), new(2.2, GridUnitType.Star)],
            ["場所", "状態", "使える囮", "最後に確かめた時刻", "操作"],
            places.Select(p => new UIElement?[]
            {
                Kit.Line(22, Kit.Icon(Glyph.Folder, 44), Kit.Column(0, Kit.Text(p.Name, Metrics.Text, bold: true), Kit.Text(p.Path, Metrics.SmallText - 1))),
                Kit.Line(14, Kit.Icon(Glyph.ShieldCheck, 36, Keys.Good), Kit.Text("見張れている", Metrics.SmallText + 2)),
                Kit.Line(16, Kit.Ring(1, 52), Kit.Text("256／256", Metrics.SmallText + 2)),
                Kit.Text("12:40", Metrics.SmallText + 3),
                Kit.SmallButton("フォルダを開く"),
            }));
        var body = new DockPanel();
        DockPanel.SetDock(counts, Dock.Top);
        body.Children.Add(counts);
        body.Children.Add(table);
        shell.Body = body;
        shell.Footer = Kit.Line(Metrics.ButtonGap,
            Kit.SecondaryButton("履歴・設定", Glyph.History),
            Kit.PrimaryButton("場所を足す", Glyph.Plus));
        return shell;
    }

    public static CanaryShell Detected()
    {
        var shell = new CanaryShell(CanaryTone.Alert);
        shell.SetNavigation(
            new NavItem(Glyph.Home, "検知", Selected: true),
            new NavItem(Glyph.Folder, "場所を足す"),
            new NavItem(Glyph.Gear, "詳細設定"));
        shell.Header = Kit.Headline(Glyph.Octagon, "検知・フリーズ", facts: [(Glyph.Calendar, "検知時刻 12:41"), (Glyph.Gear, "プロセス：フリーズ（3 件）")]);
        shell.Corner = Kit.Canary(CanaryPose.Halt);
        shell.Body = Kit.Column(Metrics.Gap,
            Kit.Card(Kit.Column(14,
                Kit.IconLine(Glyph.Document, "カナリアの削除を検知しました。対象プロセスはフリーズしております（3 件の全部。12:41 に確認）"),
                Kit.IconLine(Glyph.Swap, "囮のほかに 3,412 件の削除・移動・書き換えを記録（12:41 まで）"))),
            Kit.Card(Kit.IconLine(Glyph.ShieldCheck, "プロセスの終了を推奨します", Metrics.TitleText - 1)));
        shell.Footer = Kit.Line(Metrics.ButtonGap,
            Kit.SecondaryButton("詳細", Glyph.Document),
            Kit.PrimaryButton("人の確認へ進む", Glyph.Person));
        return shell;
    }

    /// <summary>The other parts on one sheet: steps, sections, fields, checks, bubble, warning canary, the four tray faces.</summary>
    public static CanaryShell Parts()
    {
        var shell = new CanaryShell(CanaryTone.Alert) { ShowBand = true };
        shell.SetNavigation(new NavItem(Glyph.Home, "部品", Selected: true));
        shell.Header = Kit.Steps(1, (Glyph.Person, "ようこそ"), (Glyph.Lock, "パスワード"), (Glyph.Folder, "場所"), (Glyph.ShieldCheck, "できあがり"));

        var secret = Kit.SecretField();
        secret.Password = "xxxxxxxx";
        var fields = Kit.Section(Glyph.Lock, "パスワードを決める", Kit.Column(10, secret, Kit.TextField("z1000c000")));
        var checks = Kit.Card(Kit.Column(16, Kit.Check("残る危険を承知で進める"), Kit.Check("証拠なしで進める")));
        var off = Kit.PrimaryButton("実行");
        off.IsEnabled = false;
        var left = Kit.Column(Metrics.Gap, fields, checks, Kit.Line(Metrics.ButtonGap, off, Kit.SecondaryButton("やめる", Glyph.ArrowLeft)));
        left.Width = 700;

        var said = new Grid();
        said.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        said.ColumnDefinitions.Add(new ColumnDefinition());
        said.Children.Add(Kit.WarningCanary(CanaryPose.Stand, 220));
        var bubble = Kit.Bubble("相手ごとに項目を選びます");
        Grid.SetColumn(bubble, 1);
        said.Children.Add(bubble);
        var faces = Kit.Line(18, [.. new[] { TrayIcon.Watching, TrayIcon.Caution, TrayIcon.Alert, TrayIcon.Stopped }.Select(s => (UIElement)Kit.Picture(Art.TrayFace(s), 96))]);
        var right = Kit.Column(Metrics.Gap, said, Kit.Card(faces));
        right.Margin = new Thickness(Metrics.Gap, 0, 0, 0);

        var body = new DockPanel();
        DockPanel.SetDock(left, Dock.Left);
        body.Children.Add(left);
        body.Children.Add(right);
        shell.Body = body;
        return shell;
    }
}
