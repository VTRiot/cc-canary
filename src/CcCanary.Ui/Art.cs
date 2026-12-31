using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CcCanary.Core.Language;
using CcCanary.Core.State;

namespace CcCanary.Ui;

/// <summary>Stand: front, at rest. Halt: one wing raised (a stop sign). Lantern: the night watch. Decoy: putting a decoy back.</summary>
public enum CanaryPose { Stand, Halt, Lantern, Decoy }

/// <summary>The embedded pictures. All are read from the assembly, so they work without an Application (tests).</summary>
public static class Art
{
    private static readonly Dictionary<string, BitmapSource> Cache = [];

    public static ImageSource Canary(CanaryPose pose) =>   // the card the canary puts down has a word on it: "おとり" or "DECOY"
        Load("canary_" + pose.ToString().ToLowerInvariant() + (pose == CanaryPose.Decoy && Words.Current == UiLanguage.English ? "_en" : "") + ".png");
    /// <summary>1.4.1: the canary has just frozen a small purple monster in a block of ice. Only for "everybody was confirmed frozen".</summary>
    public static ImageSource Freeze => Load("canary_freeze.png");
    public static ImageSource Smoke(CanaryTone tone) => Load(tone == CanaryTone.Alert ? "smoke_alert.png" : "smoke_rainbow.png");
    public static ImageSource Wisps => Load("wisps.png");
    /// <summary>The application icon (title bar of the taskbar, Alt+Tab).</summary>
    public static ImageSource AppIcon => Load("cccanary.ico");
    /// <summary>The tray face of a state, as a picture for a window ("this face is CC Canary").</summary>
    public static ImageSource TrayFace(TrayIcon state) => Load(TrayFile(state));

    /// <summary>The .ico of a state: <c>new System.Drawing.Icon(stream, size)</c> for the tray.</summary>
    public static Stream TrayIconStream(TrayIcon state) => Open(TrayFile(state));

    private static string TrayFile(TrayIcon state) => state switch
    {
        TrayIcon.Watching => "tray_watching.ico",
        TrayIcon.Caution => "tray_caution.ico",
        TrayIcon.Alert => "tray_alert.ico",
        _ => "tray_stopped.ico",
    };

    private static Stream Open(string name) =>
        typeof(Art).Assembly.GetManifestResourceStream("Art." + name) ?? throw new InvalidOperationException("missing picture: " + name);

    private static BitmapSource Load(string name)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var hit)) return hit;
            using var s = Open(name);
            var decoder = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            // an .ico holds several sizes: take the largest
            BitmapSource picture = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            picture.Freeze();
            return Cache[name] = picture;
        }
    }
}
