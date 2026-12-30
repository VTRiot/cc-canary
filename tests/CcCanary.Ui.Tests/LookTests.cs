using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using CcCanary.Core.State;
using Button = System.Windows.Controls.Button;

namespace CcCanary.Ui.Tests;

// Nothing is ever shown: no Show(), no window on the screen.
// Set CCC_UI_SHOTS to a folder to keep the pictures; otherwise they go to a folder of their own under %TEMP%.
public class LookTests
{
    private static void OnSta(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failed = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) ExceptionDispatchInfo.Capture(failed).Throw();
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T hit) yield return hit;
            foreach (var deeper in All<T>(child)) yield return deeper;
        }
    }

    private static string Shots => Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir
        ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots");

    [Theory]
    [InlineData("01_watching")]
    [InlineData("06_detected")]
    [InlineData("parts")]
    public void The_sample_windows_are_drawn_to_pictures(string name)
    {
        OnSta(() =>
        {
            var shell = name switch { "01_watching" => SampleWindows.Watching(), "06_detected" => SampleWindows.Detected(), _ => SampleWindows.Parts() };
            string path = Path.Combine(Shots, name + ".png");
            Offscreen.SaveShell(shell, path);
            using var file = File.OpenRead(path);
            var picture = BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.Equal((int)Metrics.DesignWidth, picture.PixelWidth);
            Assert.Equal((int)Metrics.DesignHeight, picture.PixelHeight);
        });
    }

    [Fact]
    public void Every_icon_picture_and_tray_icon_can_be_loaded()
    {
        OnSta(() =>
        {
            foreach (var g in Enum.GetValues<Glyph>()) Assert.NotNull(Kit.Icon(g));
            foreach (var p in Enum.GetValues<CanaryPose>()) Assert.True(Art.Canary(p).Width > 0);
            foreach (var t in Enum.GetValues<CanaryTone>()) Assert.True(Art.Smoke(t).Width > 0);
            Assert.True(Art.Wisps.Width > 0);
            Assert.True(Art.AppIcon.Width > 0);
        });
    }

    [Fact]
    public void Each_tray_state_has_its_own_icon_file()
    {
        var bytes = Enum.GetValues<TrayIcon>().Select(state =>
        {
            using var s = Art.TrayIconStream(state);
            var copy = new MemoryStream();
            s.CopyTo(copy);
            return Convert.ToBase64String(copy.ToArray());
        }).ToList();
        Assert.Equal(bytes.Count, bytes.Distinct().Count());
    }

    [Fact]
    public void Both_colour_sets_have_every_name()
    {
        var names = typeof(Keys).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        foreach (var tone in Enum.GetValues<CanaryTone>())
            foreach (var name in names) Assert.NotNull(Theme.BrushOf(name, tone));
        Assert.NotEqual(Theme.BrushOf(Keys.Ground, CanaryTone.Normal).ToString(), Theme.BrushOf(Keys.Ground, CanaryTone.Alert).ToString());
    }

    [Fact]
    public void Changing_the_tone_recolours_the_parts_already_placed()
    {
        OnSta(() =>
        {
            var shell = new CanaryShell();
            var card = Kit.Card(Kit.Text("x"));
            shell.Body = card;
            var before = card.Background.ToString();
            shell.Tone = CanaryTone.Alert;
            Assert.NotEqual(before, card.Background.ToString());
        });
    }

    [Fact]
    public void The_frame_passes_on_its_buttons_and_its_left_column_entries()
    {
        OnSta(() =>
        {
            var pressed = new List<string>();
            var shell = new CanaryShell();
            shell.MinimizeRequested += () => pressed.Add("min");
            shell.MaximizeRequested += () => pressed.Add("max");
            shell.CloseRequested += () => pressed.Add("close");
            shell.SetNavigation(new NavItem(Glyph.Home, "a", () => pressed.Add("a")));
            foreach (var b in shell.CaptionButtons) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var entry = All<Button>(shell).Single(b => (b.ToolTip as string) == "a");
            entry.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(["min", "max", "close", "a"], pressed);
            shell.SetNavigation();
            Assert.DoesNotContain(All<Button>(shell), b => (b.ToolTip as string) == "a");
        });
    }

    // Built only: never shown, so moving, resizing, maximizing and the rounded corners are not covered here.
    [Fact]
    public void The_window_can_be_built_with_the_shell_inside()
    {
        OnSta(() =>
        {
            var w = new CanaryWindow();
            Assert.Same(w.Shell, w.Content);
            Assert.Equal(Metrics.DesignWidth * w.Shell.ContentScale, w.Width);
            var before = w.Background.ToString();
            w.Tone = CanaryTone.Alert;
            Assert.NotEqual(before, w.Background.ToString());
        });
    }

    // B98: the version of the build stands beside the name, in quieter letters.
    [Fact]
    public void The_title_bar_shows_the_version_of_the_build_beside_the_name()
    {
        OnSta(() =>
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            var built = System.Xml.Linq.XDocument.Load(Path.Combine(dir!.FullName, "Directory.Build.props")).Descendants("Version").Single().Value;
            var shell = new CanaryShell();
            var mark = shell.VersionMark;
            Assert.Equal(built, mark.Text);
            var line = Assert.IsAssignableFrom<Panel>(mark.Parent);
            var name = Assert.IsType<TextBlock>(line.Children[line.Children.IndexOf(mark) - 1]);
            Assert.Equal("CC Canary", name.Text);
            Assert.True(mark.FontSize < name.FontSize, "smaller than the name");
            Assert.Equal(Theme.BrushOf(Keys.Muted, CanaryTone.Normal).ToString(), mark.Foreground.ToString());
            Assert.Equal("CC Canary", new CanaryWindow().Title);   // the taskbar's words stay
        });
    }

    [Fact]
    public void A_part_with_nothing_to_show_leaves_no_gap()
    {
        OnSta(() =>
        {
            var column = Kit.Column(10, Kit.Text("a"), null, Kit.Text("b"));
            Assert.Equal(2, column.Children.Count);
            Assert.Equal(10, ((FrameworkElement)column.Children[1]).Margin.Top);
        });
    }

    [Fact]
    public void A_password_field_shows_nothing_of_what_was_typed_and_can_be_emptied()
    {
        OnSta(() =>
        {
            var shell = new CanaryShell();
            var box = Kit.SecretField();
            box.Password = "not-a-real-one";
            shell.Body = box;
            Offscreen.SaveShell(shell, Path.Combine(Shots, "secret.png"));
            Assert.DoesNotContain(All<TextBlock>(shell), t => t.Text.Contains("not-a-real-one", StringComparison.Ordinal));
            Assert.Null(box.ToolTip);
            box.Clear();
            Assert.Equal(0, box.SecurePassword.Length);
        });
    }
}
