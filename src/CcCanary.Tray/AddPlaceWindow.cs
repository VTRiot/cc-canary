using System.IO;
using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Confirm;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Places;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray;

/// <summary>What the tray can see of a chosen folder without any privilege. Null values: the folder could not be listed.</summary>
public sealed record FolderLook(IReadOnlyList<string>? Folders, int? Alike)
{
    public const int Shown = 6;
    private const int LookedAt = 2000;
    /// <summary>The decoy names begin with this; something else that does is worth saying before decoys are put beside it.</summary>
    public static readonly string Prefix = DecoyPlan.HeadName(0)[..5];

    public static FolderLook Read(string path)
    {
        try
        {
            // looked at up to a limit, so that a folder with very many entries does not hold the window
            var folders = new DirectoryInfo(path).EnumerateFileSystemInfos().Take(LookedAt).OfType<DirectoryInfo>().Select(d => d.Name)
                .Where(n => !n.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).Take(Shown).ToList();
            int alike = Directory.EnumerateFileSystemEntries(path, Prefix + "*").Count();   // Windows does the choosing
            return new(folders, alike);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(null, null);
        }
    }
}

// Scene 04: pick a folder here, see what will be put there, then "囮を置く" hands it to CcCanary.Window.exe (elevated, with the password).
// The service decides whether the folder is acceptable; this window says nothing about that.
public sealed class AddPlaceWindow : PageView
{
    public static string PickButton => Words.T("フォルダを選ぶ");
    public static string PlaceButton => Words.T("囮を置く");
    public static string NothingPicked => Words.T("まだ選んでいません");
    public static string Launched => Words.T("確認ウィンドウを開きました。続きは、そのウィンドウで進めてください。");
    public static string Started => Words.T("見張りを始めました");
    public static string StartedWithGaps => Words.T("見張りを始めました（一部欠けています）");
    public static string NotPlaced => Words.T("囮を置けていません");
    public static string Checking => Words.T("場所は一覧に入りました。点検の結果を待っています。");
    public static string HomeButton => Words.T("ホームへ戻る");
    public static string MoreButton => Words.T("続けて足す");
    public static string HeadlinePick => Words.T("守る場所を選ぶ");
    public static string Recommended => Words.T("いちばんのおすすめ");
    public static string RecommendedButton => Words.T("選ぶ");

    // What one place gets. The names and the number come from the plan.
    public static string PlacedFolders => Words.T("フォルダ 2 つ　{0} と {1}", DecoyPlan.HeadName(0), DecoyPlan.TailName);
    public static string PlacedFile => Words.T("ファイル 1 つ　{0}", DecoyPlan.HeadTopFileName);
    public static string PlacedInside => Words.T("{0} の中に囮のファイル {1} 個", DecoyPlan.HeadName(0), DecoyPlan.HeadCount);

    // Made by Build (again after a change of language).
    private UIElement _form = null!;
    private IReadOnlyList<PlaceStatus> _listed = [];
    private string? _waiting;   // the folder handed to the exe, until the service says what became of it

    /// <summary>True while the result of an addition is shown.</summary>
    public bool ShowsResult { get; private set; }
    private (PlaceState State, string Path) _result;   // what the result screen says

    // Wrapped, never cut: the person has to see which folder "囮を置く" is about.
    private TextBlock _path = null!;
    private StackPanel _folders = null!;
    private Border _alike = null!;
    private TextBlock _message = null!;
    private System.Windows.Controls.Button _place = null!;
    private System.Windows.Controls.Button _pick = null!;
    private TextBlock _placedFile = null!;
    private Said _said;   // the sentence under the card, as a kind: the language may change meanwhile

    private enum Said { Nothing, Launched, Problem, Checking }

    /// <summary>The chosen folder (null until one is picked).</summary>
    public string? Folder { get; private set; }
    /// <summary>Asks for a folder; null when the person gave up (a test puts its own here).</summary>
    public Func<string?> PickFolder { get; set; }
    /// <summary>Starts CcCanary.Window.exe with these arguments (a test puts its own here); returns why it could not, or null.</summary>
    public Func<string?, string?> Launch { get; set; } = ConfirmLauncher.Start;

    /// <summary>Lists what is in the chosen folder (a test puts its own here, so that no drive root is read).</summary>
    public Func<string, FolderLook> Look { get; set; } = FolderLook.Read;

    /// <param name="systemRoot">The drive root offered first (null: the drive Windows is on; a test names a drive that is not there).</param>
    public AddPlaceWindow(string? systemRoot = null) : base(NavPage.AddPlace)
    {
        _root = systemRoot ?? StatusViewModel.SystemDriveRoot();
        PickFolder = Ask;
        Build();
    }

    private readonly string _root;

    private void Build()
    {
        var root = _root;
        Title = Words.T("CC Canary　場所を足す");
        _path = Kit.Text(NothingPicked, Metrics.TitleText);
        _folders = new();
        _alike = new();
        _message = Kit.Text("", Metrics.SmallText + 2);
        _placedFile = Kit.Text(PlacedFile, Metrics.SmallText + 2);
        _said = Said.Nothing;
        Shell.Header = Kit.Headline(Glyph.ShieldCheck, HeadlinePick);

        _pick = Kit.PrimaryButton(PickButton, null, () => { if (PickFolder() is { Length: > 0 } f) Choose(f); });
        var chosen = new DockPanel();
        DockPanel.SetDock(_pick, Dock.Right);
        chosen.Children.Add(_pick);
        var mark = Kit.Icon(Glyph.Folder, 46);
        mark.Margin = new Thickness(0, 0, 22, 0);
        DockPanel.SetDock(mark, Dock.Left);
        chosen.Children.Add(mark);
        _path.VerticalAlignment = VerticalAlignment.Center;
        _path.Margin = new Thickness(0, 0, 16, 0);
        chosen.Children.Add(_path);

        var what = Kit.Line(24,
            Kit.Canary(CanaryPose.Decoy, 138),   // small enough that, with the offered drive root above, "囮を置く" and the message under it stay whole
            Kit.Column(14,
                Kit.Text(PlacedFolders, Metrics.SmallText + 2),
                _placedFile,
                Kit.Text(PlacedInside, Metrics.SmallText + 2)));
        var middle = new Grid();
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8, GridUnitType.Star) });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Metrics.Gap) });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
        middle.Children.Add(Kit.Card(Kit.Column(14, Kit.Text(Words.T("置かれる物"), Metrics.TitleText, bold: true), what)));
        var under = Kit.Card(Kit.Column(12, Kit.Text(Words.T("直下の主なフォルダ"), Metrics.TitleText, bold: true), _folders));
        Grid.SetColumn(under, 2);
        middle.Children.Add(under);

        _place = Kit.PrimaryButton(PlaceButton, null, Place);
        _place.Padding = new Thickness(110, 0, 110, 0);
        _place.IsEnabled = false;
        var last = new DockPanel();
        DockPanel.SetDock(_place, Dock.Right);
        last.Children.Add(_place);
        var note = Kit.Text(StatusViewModel.RenameNote, Metrics.SmallText - 3);
        note.Margin = new Thickness(0, 0, 16, 0);
        last.Children.Add(Kit.Column(2, _alike, note));

        // The drive root is offered above the other ways of choosing; choosing it places nothing yet.
        var take = Kit.SmallButton(RecommendedButton, () => Choose(root));
        System.Windows.Automation.AutomationProperties.SetName(take, Words.T("{0}を選ぶ", StatusViewModel.PlaceName(root)));
        take.MinWidth = 150;
        take.VerticalAlignment = VerticalAlignment.Center;
        take.Margin = new Thickness(16, 0, 0, 0);
        var offer = new DockPanel();
        DockPanel.SetDock(take, Dock.Right);
        offer.Children.Add(take);
        offer.Children.Add(Kit.Column(4,
            Kit.Text(Words.T("いちばんのおすすめ：{0}（{1}）", StatusViewModel.PlaceName(root), root), Metrics.SmallText + 2, bold: true),
            Kit.Text(StatusViewModel.DriveRootReason(root), Metrics.SmallText - 3)));
        var recommended = Kit.Card(offer, new Thickness(30, 10, 18, 10));
        recommended.SetResourceReference(Border.BorderBrushProperty, Keys.Accent);

        _message.Visibility = Visibility.Collapsed;
        _form = Kit.Column(Metrics.Gap, Kit.Card(chosen, new Thickness(30, 9, 18, 9)), recommended, middle, Kit.Card(last, new Thickness(30, 8, 18, 8)), _message);
        Shell.Body = _form;
        Shell.Footer = null;
    }

    // The screen is made again; the chosen folder, the wait and a shown result are kept.
    // A reason why nothing started is dropped: it was made in the other language (the button can be pressed again).
    protected override void OnRelabel()
    {
        var (folder, waiting, said) = (Folder, _waiting, _said);
        Build();
        if (ShowsResult) ShowResult(_result.State, _result.Path);
        else if (folder is not null)
        {
            Choose(folder);
            _waiting = waiting;
            if (said is Said.Launched or Said.Checking) Say(said);
        }
    }

    private void Say(Said said, string? problem = null)
    {
        _said = said;
        _message.Text = said == Said.Launched ? Launched : said == Said.Checking ? Checking : problem;
        _message.SetResourceReference(TextBlock.ForegroundProperty, said == Said.Problem ? Keys.Caution : Keys.Text);
        _message.Visibility = Visibility.Visible;
    }

    /// <summary>Shows what can be seen of this folder and lets "囮を置く" be pressed.</summary>
    public void Choose(string folder)
    {
        _waiting = null;
        Folder = folder;
        _path.Text = folder;
        _said = Said.Nothing;
        _message.Visibility = Visibility.Collapsed;
        // a drive root gets the two folders only
        _placedFile.Visibility = StatusViewModel.IsDriveRoot(folder) ? Visibility.Collapsed : Visibility.Visible;
        var look = Look(folder);
        _folders.Children.Clear();
        if (look.Folders is null) _folders.Children.Add(Kit.Text(Words.T("中を読めませんでした"), Metrics.SmallText + 2, Keys.Muted));
        else if (look.Folders.Count == 0) _folders.Children.Add(Kit.Text(Words.T("フォルダはありません"), Metrics.SmallText + 2, Keys.Muted));
        else
            foreach (var name in look.Folders)
            {
                var line = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var icon = Kit.Icon(Glyph.Folder, 28);
                icon.Margin = new Thickness(0, 0, 14, 0);
                DockPanel.SetDock(icon, Dock.Left);
                line.Children.Add(icon);
                line.Children.Add(UiKit.OneLine(name, Metrics.SmallText + 2));
                _folders.Children.Add(line);
            }
        _alike.Child = look.Alike is not int n ? null : Kit.IconLine(
            n == 0 ? Glyph.ShieldCheck : Glyph.Warning,
            n == 0 ? Words.T("{0} で始まる別の物　なし", FolderLook.Prefix) : Words.T("{0} で始まる別の物　{1} 個あります", FolderLook.Prefix, n),
            Metrics.TitleText, n == 0 ? Keys.Good : Keys.Caution);
        _place.IsEnabled = true;
    }

    private void Place()
    {
        if (Folder is null) return;
        // A folder that is listed already was not started by this press: nothing is waited for.
        bool already = Find(Folder) is not null;
        var problem = Launch(ConfirmArgs.ForPlace(ConfirmMode.AddPlace, Folder));
        _waiting = problem is null && !already ? Folder : null;
        Say(problem is null ? Said.Launched : Said.Problem, problem);
    }

    /// <summary>The places of the service's last answer (null: it did not answer; nothing is concluded from that).</summary>
    public void Update(IReadOnlyList<PlaceStatus>? places)
    {
        if (places is null) return;
        _listed = places;
        if (_waiting is null || Find(_waiting) is not { } place) return;
        // The service lists a folder before it has placed anything: only what it says the state is, is said here.
        if (place.State is PlaceState.P2Watching or PlaceState.P3PartialGap or PlaceState.P4CannotPlace) ShowResult(place.State, place.Path);
        else Say(Said.Checking);
    }

    /// <summary>Back to picking a folder.</summary>
    public void Reset()
    {
        ShowsResult = false;
        _waiting = null;
        Folder = null;
        _path.Text = NothingPicked;
        _folders.Children.Clear();
        _alike.Child = null;
        _placedFile.Visibility = Visibility.Visible;
        _said = Said.Nothing;
        _message.Visibility = Visibility.Collapsed;
        _place.IsEnabled = false;
        Shell.Header = Kit.Headline(Glyph.ShieldCheck, HeadlinePick);
        Shell.Body = _form;
        Shell.Footer = null;
    }

    // A result the person has seen is not shown again on the next visit; a wait goes on.
    public override void OnLeft()
    {
        if (ShowsResult) Reset();
    }

    private PlaceStatus? Find(string folder)
    {
        static string Key(string path)
        {
            try { return PlaceStore.NormalizeKey(path); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        }
        var key = Key(folder);
        return _listed.FirstOrDefault(p => string.Equals(Key(p.Path), key, StringComparison.OrdinalIgnoreCase));
    }

    private void ShowResult(PlaceState state, string path)
    {
        var (icon, headline, colour, more) = state switch
        {
            PlaceState.P2Watching => (Glyph.ShieldCheck, Started, Keys.Accent, (string?)null),
            PlaceState.P3PartialGap => (Glyph.Warning, StartedWithGaps, Keys.Caution, Words.T("欠けている所は「{0}」で確かめてください。", PageNav.Home)),
            _ => (Glyph.Warning, NotPlaced, Keys.Caution, Words.T("場所は一覧に入りました。理由は「{0}」で確かめてください。", PageNav.Home)),
        };
        _result = (state, path);
        _waiting = null;
        ShowsResult = true;
        Shell.Header = Kit.Headline(icon, headline, colour);
        var card = Kit.Card(Kit.Column(12,
            Kit.IconLine(Glyph.Folder, StatusViewModel.PlaceName(path), Metrics.TitleText),
            Kit.Text(path, Metrics.SmallText + 2, Keys.Muted),
            more is null ? null : Kit.Text(more, Metrics.SmallText + 2)));
        card.VerticalAlignment = VerticalAlignment.Top;
        Shell.Body = card;
        var home = Kit.PrimaryButton(HomeButton, Glyph.Home, () => PageRequested?.Invoke(NavPage.Home));
        home.Padding = new Thickness(90, 0, 90, 0);
        Shell.Footer = Kit.Line(Metrics.ButtonGap, home, Kit.SecondaryButton(MoreButton, Glyph.Plus, Reset));
    }

    private string? Ask()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = Words.T("守るフォルダを選んでください") };
        // the answer is taken by this screen also when another one was put into the window while the dialog was up
        return (Owner is { } owner ? dlg.ShowDialog(owner) : dlg.ShowDialog()) == true ? dlg.FolderName : null;
    }
}
