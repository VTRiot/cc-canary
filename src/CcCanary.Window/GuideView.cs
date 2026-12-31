using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Core.Decoys;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Setup;

/// <summary>The four steps of the first-run guide, drawn into a <see cref="CanaryShell"/> from <see cref="GuideModel"/> each time it changes.</summary>
public sealed class GuideView
{
    private readonly CanaryShell _shell;
    private readonly GuideModel _model;
    private readonly Func<string?> _pickFolder;
    private readonly IReadOnlyList<(string Name, string Path)> _suggested;

    private readonly TimeSpan _armDelay;
    private GuideStep _drawn;
    private bool _armed = true;

    public PasswordBox? First { get; private set; }
    public PasswordBox? Second { get; private set; }
    public event Action? CloseRequested;

    /// <summary>The folders offered on the third step, the root of the system drive first. None is chosen for the person.</summary>
    public static IReadOnlyList<(string Name, string Path)> UsualFolders()
    {
        var root = StatusViewModel.SystemDriveRoot();
        (string Name, string Path) drive = (StatusViewModel.PlaceName(root), root);
        // elevated with another account: its folders are not the ones of the person at the screen (the drive is everyone's)
        if (!SessionUser.IsMe()) return [drive];
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (string Name, string Path)[] all =
        [
            (Words.T("ドキュメント"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            (Words.T("ピクチャ"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            (Words.T("デスクトップ"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            (Words.T("ダウンロード"), profile.Length == 0 ? "" : Path.Combine(profile, "Downloads")),
        ];
        return [drive, .. all.Where(f => f.Path.Length > 0)];
    }

    public GuideView(CanaryShell shell, GuideModel model, Func<string?> pickFolder, IReadOnlyList<(string Name, string Path)> suggested, TimeSpan? armDelay = null)
    {
        _shell = shell;
        _model = model;
        _pickFolder = pickFolder;
        _suggested = suggested;
        _armDelay = armDelay ?? ConfirmView.DefaultArmDelay;
        _drawn = model.Step;
        model.Changed += Draw;
        Draw();
    }

    /// <summary>The window closed: the fields are emptied and the password is dropped.</summary>
    public void Abandon()
    {
        ClearFields();
        _model.Forget();
    }

    private void ClearFields()
    {
        First?.Clear();
        Second?.Clear();
    }

    private void Draw()
    {
        // while something is being sent the fields are not rebuilt over what is being read
        ClearFields();
        First = Second = null;
        if (_drawn != _model.Step)
        {
            // the buttons of the next step appear where the last ones were: a double click must not press them too
            var step = _drawn = _model.Step;
            _armed = false;
            Parts.Arm(_armDelay, () =>
            {
                if (_drawn != step) return;
                _armed = true;
                if (_shell.Footer is { } shown) shown.IsEnabled = true;
            });
        }
        _shell.Header = Kit.Steps((int)_model.Step, (Glyph.Home, Words.T("ようこそ")), (Glyph.Lock, Words.T("パスワード")), (Glyph.Folder, Words.T("守る場所")), (Glyph.ShieldCheck, Words.T("できあがり")));
        _shell.Corner = Kit.Canary(_model.Step == GuideStep.Done ? CanaryPose.Lantern : CanaryPose.Stand);
        switch (_model.Step)
        {
            case GuideStep.Welcome: Welcome(); break;
            case GuideStep.Password: Password(); break;
            case GuideStep.Places: Places(); break;
            default: Done(); break;
        }
        if (_shell.Footer is { } footer) footer.IsEnabled = _armed;
    }

    // ---- 1 --------------------------------------------------------------------------------------------------

    private void Welcome()
    {
        var words = Kit.Column(26,
            Kit.Text(Words.T("CC Canary へようこそ"), 46, bold: true),
            Kit.Text(Words.T("大事なフォルダの先頭に、囮（おとり）を置いて見張ります。"), Metrics.TitleText),
            Kit.Text(Words.T("囮が消されたら、消している処理をフリーズして知らせます。"), Metrics.TitleText),
            Kit.Text(Words.T("これから、パスワードと守るフォルダを決めます。"), Metrics.TitleText));
        words.VerticalAlignment = VerticalAlignment.Center;
        _shell.Corner = null;
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var bird = Kit.Canary(CanaryPose.Stand, 440);
        bird.Margin = new Thickness(40, 0, 50, 0);
        var card = Kit.Card(words, new Thickness(46, 34, 46, 34));
        Grid.SetColumn(card, 1);
        row.Children.Add(bird);
        row.Children.Add(card);
        _shell.Body = WithMessage(row, Words.T("確かめています…"));
        _shell.Footer = Footer(Default(Button(Kit.PrimaryButton(Words.T("はじめる"), Glyph.ArrowRight), () => _ = _model.BeginAsync())));
    }

    // ---- 2 --------------------------------------------------------------------------------------------------

    private void Password()
    {
        bool current = _model.AskCurrent;
        var first = Field(current ? Words.T("今のパスワード") : Words.T("決めるパスワード"));
        var second = current ? null : Field(Words.T("決めるパスワード（もう一度）"));
        First = first;
        Second = second;

        var next = Button(Kit.PrimaryButton(Words.T("次へ"), Glyph.ArrowRight), () =>
        {
            string a = first.Password, b = second?.Password ?? "";
            ClearFields();
            _ = current ? _model.EnterPasswordAsync(a) : _model.SetPasswordAsync(a, b);
        });
        Default(next);
        var hint = Kit.Text("", Metrics.SmallText + 2, Keys.Muted);
        void Check()
        {
            var problem = current ? null : GuideModel.CheckNew(first.Password, second!.Password);
            hint.Text = current ? Words.T("守る場所を足すのに要ります。")
                : first.Password.Length == 0 ? Words.T("同じものを 2 回入れて決めます。")
                : problem ?? Words.T("一致しました。");
            hint.SetResourceReference(TextBlock.ForegroundProperty, !current && first.Password.Length > 0 ? (problem is null ? Keys.Good : Keys.Caution) : Keys.Muted);
            next.IsEnabled = !_model.Busy && (current ? first.Password.Length > 0 : problem is null);
        }
        first.PasswordChanged += (_, _) => Check();
        if (second is not null) second.PasswordChanged += (_, _) => Check();
        Check();

        var fields = Kit.Column(14,
            Kit.Text(Words.T("フリーズの対象を終わらせる・フリーズを解除する・守る場所を変える時に聞きます。")),
            current ? null : Kit.Text(Words.T("決めるパスワード"), Metrics.SmallText + 2), first,
            second is null ? null : Kit.Text(Words.T("もう一度"), Metrics.SmallText + 2), second,
            hint);
        var card = Kit.Section(Glyph.Lock, current ? Words.T("今のパスワード") : Words.T("パスワードを決める"), fields);
        card.MaxWidth = 1000;
        card.HorizontalAlignment = HorizontalAlignment.Left;
        card.VerticalAlignment = VerticalAlignment.Top;
        _shell.Body = WithMessage(card, Words.T("確かめています…"));
        _shell.Footer = Footer(Button(Kit.SecondaryButton(Words.T("戻る"), Glyph.ArrowLeft), _model.Back), next);
        first.Loaded += (_, _) => first.Focus();
    }

    private PasswordBox Field(string name)
    {
        var field = Kit.SecretField();
        field.Width = 700;
        field.HorizontalAlignment = HorizontalAlignment.Left;
        field.IsEnabled = !_model.Busy;
        AutomationProperties.SetName(field, name);
        return field;
    }

    // ---- 3 --------------------------------------------------------------------------------------------------

    // What one place gets. The names and the number come from the plan.
    public static string RootPlacedWords => Words.T("ドライブの直下には、フォルダ 2 つだけを置きます。");
    public static string Recommended => Words.T("いちばんのおすすめ");

    public static string PlacedWords => Words.T("選んだフォルダに、フォルダ 2 つ（{0} と {1}）とファイル 1 つ（{2}）を置きます。", DecoyPlan.HeadName(0), DecoyPlan.TailName, DecoyPlan.HeadTopFileName)
        + "\n" + Words.T("{0} の中に、囮のファイルが {1} 個入ります。", DecoyPlan.HeadName(0), DecoyPlan.HeadCount)
        + "\n" + RootPlacedWords;

    private void Places()
    {
        var added = Kit.Column(14, [.. _model.Places.Select(PlaceLine)]);
        if (_model.Places.Count == 0) added.Children.Add(Kit.Text(_model.PlacesKnown ? Words.T("まだありません") : Words.T("一覧を読めませんでした"), colour: Keys.Muted));
        var offers = Kit.Column(10, [.. _suggested.Select(Offer)]);
        if (_suggested.Count == 0) offers.Children.Add(Kit.Text(Words.T("「フォルダを足す」で選んでください"), colour: Keys.Muted));
        var pick = Button(Kit.SecondaryButton(Words.T("フォルダを足す"), Glyph.Plus), () =>
        {
            if (_pickFolder() is { Length: > 0 } folder) _ = _model.AddPlaceAsync(folder);
        });
        pick.HorizontalAlignment = HorizontalAlignment.Left;
        pick.Margin = new Thickness(0, 14, 0, 0);
        var mine = new DockPanel();
        DockPanel.SetDock(pick, Dock.Bottom);
        mine.Children.Add(pick);
        mine.Children.Add(Kit.Scroll(added));
        var left = Titled(Glyph.ShieldCheck, Words.T("守る場所"), mine);
        var right = Titled(Glyph.Folder, Words.T("よく使うフォルダ"), Kit.Scroll(offers));

        var lists = new Grid();
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(11, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Metrics.Gap) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9, GridUnitType.Star) });
        Grid.SetColumn(right, 2);
        lists.Children.Add(left);
        lists.Children.Add(right);

        var what = Kit.Card(Kit.Line(24, Parts.DecoyBag(72), Kit.Column(6, Kit.Text(PlacedWords, Metrics.SmallText + 2), Kit.Text(StatusViewModel.RenameNote, Metrics.SmallText - 3))), new Thickness(28, 8, 28, 8));
        what.Margin = new Thickness(0, Metrics.Gap, 0, 0);
        var body = new DockPanel();
        DockPanel.SetDock(what, Dock.Bottom);
        body.Children.Add(what);
        body.Children.Add(lists);
        _shell.Body = WithMessage(body, Words.T("囮を置いています。数秒かかります…"));

        var next = Button(Kit.PrimaryButton(Words.T("次へ"), Glyph.ArrowRight), () => _ = _model.FinishAsync());
        next.IsEnabled = !_model.Busy && _model.Places.Count > 0;
        _shell.Footer = Footer(next, _model.Places.Count > 0 ? null : Button(Kit.SecondaryButton(Words.T("あとで足す")), () => _ = _model.FinishAsync()));
    }

    private UIElement Offer((string Name, string Path) folder)
    {
        bool listed = _model.Places.Any(p => string.Equals(p.Path.TrimEnd('\\'), folder.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        var add = Button(Kit.SmallButton(listed ? Words.T("追加済み") : Words.T("足す")), () => _ = _model.AddPlaceAsync(folder.Path));
        AutomationProperties.SetName(add, Words.T("{0}を足す", folder.Name));
        add.MinWidth = 120;
        add.VerticalAlignment = VerticalAlignment.Center;
        if (listed) add.IsEnabled = false;
        var words = Kit.Column(0, Kit.Text(folder.Name, bold: true), Path_(folder.Path));
        if (StatusViewModel.IsDriveRoot(folder.Path))
        {
            words.Children.Insert(0, Kit.Text(Recommended, Metrics.SmallText - 3, Keys.Accent, bold: true));
            words.Children.Add(Kit.Text(StatusViewModel.DriveRootReason(folder.Path), Metrics.SmallText - 3));
        }
        var row = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        row.Children.Add(add);
        row.Children.Add(words);
        return row;
    }

    // ---- 4 --------------------------------------------------------------------------------------------------

    private void Done()
    {
        var list = Kit.Column(14, [.. _model.Places.Select(PlaceLine)]);
        if (!_model.PlacesKnown) list.Children.Insert(0, Kit.Text(Words.T("今の一覧を読めませんでした。右下のアイコンで確かめてください。"), colour: Keys.Caution));
        else if (_model.Places.Count == 0) list.Children.Add(Kit.Text(Words.T("まだ守る場所がありません。右下のアイコンの「チュートリアル」から、いつでも足せます。")));
        var places = Titled(Glyph.ShieldCheck, Words.T("守る場所"), Kit.Scroll(list));

        var face = Kit.Picture(Art.TrayFace(_model.PlacesKnown ? _model.Tray : TrayIcon.Watching), 104);
        var tray = new DockPanel();
        DockPanel.SetDock(face, Dock.Left);
        face.Margin = new Thickness(0, 0, 26, 0);
        tray.Children.Add(face);
        tray.Children.Add(Kit.Column(8,
            Kit.Text(_model.PlacesKnown ? Words.T("右下のこの顔が CC Canary です") : Words.T("右下の鳥の顔が CC Canary です"), Metrics.TitleText, bold: true),
            Kit.Text(Words.T("隠れている時は、時計の横の ^ の中です。")),
            _model.PlacesKnown && _model.Places.Count == 0 ? Kit.Text(Words.T("守る場所を足して見張りが始まると、顔が変わります。")) : null));
        var right = Kit.Column(Metrics.Gap,
            Kit.Card(tray),
            Kit.Card(Kit.IconLine(Glyph.Warning, Words.T("囮を消した相手が分からない時は、\n動いている AI を全部フリーズしようとします。"), iconColour: Keys.Caution)));

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Metrics.Gap) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 2);
        body.Children.Add(places);
        body.Children.Add(right);
        _shell.Body = WithMessage(body, Words.T("確かめています…"));
        _shell.Footer = Footer(Default(Button(Kit.PrimaryButton(Words.T("閉じる")), () => CloseRequested?.Invoke())));
    }

    // ---- shared ---------------------------------------------------------------------------------------------

    private static UIElement PlaceLine(Core.Ipc.PlaceStatus p)
    {
        var (glyph, colour) = p.State switch
        {
            PlaceState.P2Watching => (Glyph.ShieldCheck, Keys.Good),
            PlaceState.P3PartialGap => (Glyph.Warning, Keys.Caution),
            _ => (Glyph.Error, Keys.Danger),
        };
        var row = new DockPanel();
        var icon = Kit.Icon(glyph, 40, colour);
        icon.Margin = new Thickness(0, 0, 18, 0);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        // a drive root is named beside its path
        var shown = StatusViewModel.IsDriveRoot(p.Path) ? Words.T("{0}　{1}", StatusViewModel.PlaceName(p.Path), p.Path) : p.Path;
        row.Children.Add(Kit.Column(0, Path_(shown, Metrics.Text), Kit.Text(StatusViewModel.StateName(p.State), Metrics.SmallText, colour)));
        return row;
    }

    // a long path is cut with "…" and shown whole on hover
    private static TextBlock Path_(string path, double size = Metrics.SmallText)
    {
        var t = Kit.Text(path, size);
        t.TextWrapping = TextWrapping.NoWrap;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        t.ToolTip = path;
        return t;
    }

    private static Border Titled(Glyph icon, string title, UIElement content)
    {
        var head = Kit.Line(16, Kit.Icon(icon, 36), Kit.Text(title, Metrics.TitleText, bold: true));
        head.Margin = new Thickness(0, 0, 0, 14);
        var dock = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        dock.Children.Add(content);
        return Kit.Card(dock);
    }

    private UIElement WithMessage(UIElement content, string working)
    {
        FrameworkElement? line = _model.Busy ? Parts.Working(working)
            : _model.Message.Length == 0 ? null
            : Kit.IconLine(_model.Failed ? Glyph.Error : Glyph.Check, _model.Message, Metrics.SmallText + 2, _model.Failed ? Keys.Danger : Keys.Good, 32);
        var dock = new DockPanel();
        if (line is not null)
        {
            line.Margin = new Thickness(0, Metrics.Gap / 2, 0, 0);
            DockPanel.SetDock(line, Dock.Bottom);
            dock.Children.Add(line);
        }
        dock.Children.Add(content);
        return dock;
    }

    private Button Button(Button button, Action click)
    {
        button.IsEnabled = !_model.Busy;
        button.Click += (_, _) => click();
        return button;
    }

    private static Button Default(Button button)
    {
        button.IsDefault = true;
        return button;
    }

    private static StackPanel Footer(params Button?[] buttons)
    {
        foreach (var b in buttons)
            if (b is not null) b.MinWidth = 300;
        return Kit.Line(Metrics.ButtonGap, buttons);
    }
}
