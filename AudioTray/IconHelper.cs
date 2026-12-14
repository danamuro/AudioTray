using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingIcon = System.Drawing.Icon;
using MediaBrushes = System.Windows.Media.Brushes;

namespace AudioTray;

public static class IconHelper
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    // Phosphor Icons "music-notes" (256x256 viewBox)
    public const string PhosphorMusicNotesPathData = 
        "M212.92,17.71a7.89,7.89,0,0,0-6.86-1.46l-128,32A8,8,0,0,0,72,56V166.1A36,36,0,1,0,88,196V102.25l112-28V134.1A36,36,0,1,0,216,164V24A8,8,0,0,0,212.92,17.71Z";

    /// <summary>
    /// Checks whether Windows taskbar / system is set to Light Theme.
    /// </summary>
    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null)
            {
                object? val = key.GetValue("SystemUsesLightTheme");
                if (val is int intVal)
                {
                    return intVal == 1;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Generates a crisp vector Tray Icon with zero GDI handle leaks.
    /// Automatically detects system light/dark theme or accepts manual override.
    /// </summary>
    public static DrawingIcon CreateUniversalMediaIcon(int size = 32, bool? forceDark = null)
    {
        bool useDarkIcon = forceDark ?? IsSystemLightTheme();
        var brush = useDarkIcon 
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 24, 27)) // #18181B for light mode
            : MediaBrushes.White;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double scale = size / 256.0;
            dc.PushTransform(new ScaleTransform(scale, scale));

            var geometry = Geometry.Parse(PhosphorMusicNotesPathData);
            geometry.Freeze();

            dc.DrawGeometry(brush, null, geometry);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;

        using var bmp = new DrawingBitmap(ms);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = DrawingIcon.FromHandle(hIcon);
            return (DrawingIcon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    /// <summary>
    /// Generates an ImageSource for Window.Icon (readable on both light and dark backgrounds).
    /// </summary>
    public static ImageSource CreateAppIconImage(int size = 64)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double margin = size * 0.04;
            double contentSize = size - (margin * 2);
            double scale = contentSize / 256.0;

            dc.PushTransform(new TranslateTransform(margin, margin));
            dc.PushTransform(new ScaleTransform(scale, scale));

            var geometry = Geometry.Parse(PhosphorMusicNotesPathData);
            geometry.Freeze();

            var darkBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 24, 27));
            darkBrush.Freeze();
            var haloPen = new System.Windows.Media.Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 255, 255, 255)), 8);
            haloPen.Freeze();

            dc.DrawGeometry(null, haloPen, geometry);
            dc.DrawGeometry(darkBrush, null, geometry);

            dc.Pop();
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// Generates a modern gradient album art placeholder with a musical note.
    /// </summary>
    public static ImageSource CreateDefaultAlbumArt(int size = 120)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Windows 11 Modern smooth gradient background
            var gradient = new LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(40, 42, 60),
                System.Windows.Media.Color.FromRgb(20, 22, 35),
                new System.Windows.Point(0, 0),
                new System.Windows.Point(1, 1));
            // Fondo completo: el recorte redondeado y borde lo aplica el XAML (RadiusX/Y)
            dc.DrawRectangle(gradient, null, new System.Windows.Rect(0, 0, size, size));

            // Centered musical note icon
            double noteSize = size * 0.44;
            double offset = (size - noteSize) / 2.0;
            double scale = noteSize / 256.0;

            dc.PushTransform(new TranslateTransform(offset, offset));
            dc.PushTransform(new ScaleTransform(scale, scale));

            var geometry = Geometry.Parse(PhosphorMusicNotesPathData);
            geometry.Freeze();

            var noteBrush = new LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(165, 180, 252),
                System.Windows.Media.Color.FromRgb(129, 140, 248),
                new System.Windows.Point(0, 0),
                new System.Windows.Point(1, 1));
            dc.DrawGeometry(noteBrush, null, geometry);

            dc.Pop();
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
