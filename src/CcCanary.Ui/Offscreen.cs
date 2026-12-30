using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace CcCanary.Ui;

/// <summary>Draws a window's inside to a PNG without showing anything. Call on an STA thread.</summary>
public static class Offscreen
{
    /// <summary>Lays the element out at this size (WPF units) and writes width × height × pixelsPerUnit pixels.</summary>
    public static void SavePng(FrameworkElement element, double width, double height, string path, double pixelsPerUnit = 1)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(
            (int)Math.Round(width * pixelsPerUnit), (int)Math.Round(height * pixelsPerUnit), 96 * pixelsPerUnit, 96 * pixelsPerUnit, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        png.Save(file);
    }

    /// <summary>A shell at the size of the decided pictures (1518×1002 pixels: the window without the margin around it).</summary>
    public static void SaveShell(CanaryShell shell, string path) => SavePng(
        shell, Metrics.DesignWidth * shell.ContentScale, Metrics.DesignHeight * shell.ContentScale, path, 1 / shell.ContentScale);
}
