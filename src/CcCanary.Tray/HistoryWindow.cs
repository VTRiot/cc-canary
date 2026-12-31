using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray;

// 1.4: what happened before. All words come from HistoryViewModel; here they are only laid out.
// The history is read when the screen is opened and on "読み直す", never by the 3 second update (which only brings the places for the notice).
public sealed class HistoryWindow : PageView
{
    public static string ReloadButton => Words.T("読み直す");
    public static string FailedLine => Words.T("読み直せませんでした（前の内容です）");
    public static string NewerDaysButton => Words.T("新しい 14 日");
    public static string OlderDaysButton => Words.T("前の 14 日");
    public static string NewerRowsButton => Words.T("新しい 50 件");
    public static string OlderRowsButton => Words.T("古い 50 件");

    private readonly TimeZoneInfo _zone;
    private readonly Func<Task<StatusReadResult>> _askStatus;
    private readonly Func<string?, Task<HistoryReadResult>> _askHistory;
    private readonly ScrollViewer _scroll;
    private HistoryScreenState _state = HistoryScreenState.Start;
    private IReadOnlyList<PlaceStatus>? _places;
    private bool _unreachable;   // no status answer comes now: what was last heard is kept, and this is said with it
    private Task? _reading;
    private int _dayPage, _rowPage;
    private string? _shown, _footerShown;

    public HistoryWindow(Func<Task<StatusReadResult>> askStatus, Func<string?, Task<HistoryReadResult>> askHistory, TimeZoneInfo zone) : base(NavPage.History)
    {
        _askStatus = askStatus;
        _askHistory = askHistory;
        _zone = zone;
        _scroll = Kit.Scroll(new Grid());
        // the page has its own, low header: the chart and the list need the room
        Shell.Header = null;
        Shell.Corner = null;
        Shell.Body = _scroll;
        Draw();
    }

    protected override void OnRelabel() => Draw();   // what it draws is keyed by the language too

    /// <summary>The body as it scrolls (the tests draw the lower part with it).</summary>
    public ScrollViewer Scroller => _scroll;

    /// <summary>
    /// Reads again. The asking is another job (not on the screen's thread), so the status updates and a detection go on meanwhile.
    /// While one is under way a second one is not started.
    /// </summary>
    public Task ReadAsync()
    {
        if (_reading is { IsCompleted: false }) return _reading;
        return _reading = Read();
    }

    private async Task Read()
    {
        _state = _state.Reading();
        Draw();
        HistoryReadResult result;
        bool places = false;
        try
        {
            var status = await Task.Run(_askStatus);
            // taken in here, in the order the answers come, the same way as the 3 second update: what comes later is what is spoken of
            places = true;
            Update(status.Kind == StatusReadKind.Ok ? status.Response!.Places : null);
            // the history is asked only of a service that answers; ReadHistoryAsync looks at its version and at the owner of the pipe again
            result = status.Kind switch
            {
                StatusReadKind.Ok => await Task.Run(() => _askHistory(status.Response!.ServiceVersion)),
                StatusReadKind.NotConnected => new HistoryReadResult(HistoryReadKind.NotConnected, null, status.Detail),
                _ => new HistoryReadResult(HistoryReadKind.BadReply, null, status.Detail),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            result = new(HistoryReadKind.BadReply, null, e.Message);
            if (!places) Update(null);   // the status itself could not be asked
        }
        _state = _state.After(result);
        if (_state.Outcome == HistoryOutcomeKind.Ok) _rowPage = 0;
        Draw();
    }

    /// <summary>The places of a status answer. Null: it did not come, so the places heard before are kept and it is said that the service is not reached.</summary>
    public void Update(IReadOnlyList<PlaceStatus>? places)
    {
        bool back = _unreachable && places is not null;
        _unreachable = places is null;
        if (places is not null) _places = places;
        Draw();
        // The service answers again after a reading that could not reach it: read once more, or "it cannot be reached" would go on standing beside its new answer.
        if (back && _state.Outcome == HistoryOutcomeKind.NotConnected) _ = ReadAsync();
    }

    // Built again only when something changed: a button replaced between press and release loses the click, and the reader loses the place in the list.
    private void Draw()
    {
        var vm = HistoryViewModel.From(_state, _places, _zone, _dayPage, _unreachable);
        bool reading = _state.Outcome == HistoryOutcomeKind.Reading;
        string key = System.Text.Json.JsonSerializer.Serialize(new { vm, reading, _dayPage, _rowPage, Words.Current });
        if (key == _shown) return;
        _shown = key;

        var title = Kit.Line(18, Kit.Icon(Glyph.History, 56, Keys.Accent), Kit.Text(Words.T("履歴"), 46, bold: true));
        var head = new DockPanel();
        var bird = Kit.Canary(CanaryPose.Stand, 92);
        DockPanel.SetDock(bird, Dock.Right);
        head.Children.Add(bird);
        var words = Kit.Line(36, title, vm.LastDetection is null ? null : Kit.IconLine(Glyph.Signal, vm.LastDetection, Metrics.Text));
        words.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(words);

        var page = Kit.Column(Metrics.Gap - 6, head);
        page.Margin = new Thickness(0, 10, 10, 0);
        if (vm.Status != null) Add(page, Kit.Card(Kit.IconLine(reading ? Glyph.Clock : Glyph.Warning, vm.Status, Metrics.TitleText, reading ? Keys.Muted : Keys.Caution)));
        foreach (var notice in new[] { vm.UnreachableLine, vm.UnwrittenLine, vm.UnreadableLine, vm.GapLine })
            if (notice != null) Add(page, Kit.Card(Kit.IconLine(Glyph.Warning, notice, Metrics.SmallText, Keys.Caution, 30), new Thickness(20, 8, 16, 8)));
        if (vm.HasData)
        {
            Add(page, DaysCard(vm));
            Add(page, ListCard(vm));
        }
        double offset = _scroll.VerticalOffset;
        _scroll.Content = page;
        _scroll.ScrollToVerticalOffset(offset);

        // the bottom row is built again only when it changes itself: a notice that comes or goes must not replace the button under the pointer
        bool saysFailed = vm.HasData && vm.Status != null;
        string footer = Words.Current + "|" + reading + "|" + vm.ReadAt + "|" + saysFailed;
        if (footer == _footerShown) return;
        _footerShown = footer;
        var reload = Kit.SecondaryButton(ReloadButton, Glyph.Refresh, () => _ = ReadAsync());
        reload.IsEnabled = !reading;
        var at = vm.ReadAt is null ? null : Kit.Text(vm.ReadAt, Metrics.SmallText, Keys.Muted);
        // the list may be scrolled down: that the last reading failed is said here too, where it is always seen
        var failed = saysFailed ? Kit.IconLine(Glyph.Warning, FailedLine, Metrics.SmallText, Keys.Caution, 30) : null;
        Shell.Footer = Kit.Line(Metrics.ButtonGap, reload, at, failed);
    }

    private static void Add(StackPanel page, FrameworkElement card)
    {
        card.Margin = new Thickness(0, Metrics.Gap - 6, 0, 0);
        page.Children.Add(card);
    }

    private Border DaysCard(HistoryViewModel vm)
    {
        var top = new DockPanel();
        var move = Kit.Line(10,
            Small(OlderDaysButton, _dayPage < HistoryViewModel.DayPages.Count - 1, () => _dayPage++),
            Small(NewerDaysButton, _dayPage > 0, () => _dayPage--));
        DockPanel.SetDock(move, Dock.Right);
        top.Children.Add(move);
        top.Children.Add(Kit.Line(16, Kit.Text(Words.T("日ごと"), Metrics.TitleText, bold: true), Kit.Text(vm.Range ?? "", Metrics.SmallText, Keys.Muted)));
        return Kit.Card(Kit.Column(8,
            top,
            vm.WatchedProblem is null ? null : Kit.IconLine(Glyph.Warning, vm.WatchedProblem, Metrics.SmallText, Keys.Caution, 30),
            DayBars.Make(vm.Days),
            Kit.Text(HistoryViewModel.Explanation, Metrics.SmallText - 5, Keys.Muted)), new Thickness(18, 12, 18, 12));
    }

    private Border ListCard(HistoryViewModel vm)
    {
        var inside = Kit.Column(8, Kit.Text(Words.T("過去の検知"), Metrics.TitleText, bold: true));
        if (vm.Empty != null) inside.Children.Add(Kit.Text(vm.Empty, Metrics.Text));
        else
        {
            inside.Children.Add(Line([Words.T("日時"), Words.T("場所"), Words.T("見立て"), Words.T("どう終わったか")], null, head: true));
            foreach (var row in vm.Rows.Skip(_rowPage * HistoryViewModel.RowsShown).Take(HistoryViewModel.RowsShown))
                inside.Children.Add(Line([row.When, row.Place, row.Verdict, row.End], row.Resumed, head: false));
        }
        if (vm.Rows.Count > HistoryViewModel.RowsShown)
        {
            int pages = (vm.Rows.Count + HistoryViewModel.RowsShown - 1) / HistoryViewModel.RowsShown;
            inside.Children.Add(Kit.Line(10,
                Small(NewerRowsButton, _rowPage > 0, () => _rowPage--),
                Small(OlderRowsButton, _rowPage < pages - 1, () => _rowPage++),
                Kit.Text((_rowPage + 1) + " / " + pages, Metrics.SmallText, Keys.Muted)));
        }
        // under the list
        if (vm.NotShownLine != null) inside.Children.Add(Kit.Text(vm.NotShownLine, Metrics.SmallText, Keys.Caution));
        return Kit.Card(inside, new Thickness(18, 12, 18, 12));
    }

    private static Border Line(string[] cells, string? under, bool head)
    {
        double[] widths = [1.7, 3.2, 3.0, 3.6];
        var grid = new Grid();
        for (int i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[i], GridUnitType.Star) });
            // wraps (also a long path without a space), so nothing is cut off
            var text = Kit.Text(cells[i], head ? Metrics.SmallText - 2 : Metrics.SmallText - 3, head ? Keys.Muted : Keys.Text, bold: head);
            if (!head && i == 1) text.ToolTip = cells[i];
            FrameworkElement cell = i == 0 && under != null ? Kit.Column(2, text, Kit.Text(under, Metrics.SmallText - 6, Keys.Muted)) : text;
            cell.Margin = new Thickness(0, 0, 14, 0);
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        var line = new Border { BorderThickness = new Thickness(0, 0, 0, Metrics.Line), Padding = new Thickness(0, 6, 0, 6), Child = grid };
        line.SetResourceReference(Border.BorderBrushProperty, Keys.CardLine);
        return line;
    }

    private System.Windows.Controls.Button Small(string name, bool enabled, Action move)
    {
        var button = Kit.SmallButton(name, () => { move(); Draw(); });
        button.IsEnabled = enabled;
        button.Padding = new Thickness(14, 0, 14, 0);
        return button;
    }
}
