using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfToolTip = System.Windows.Controls.ToolTip;

namespace AudioTray;

/// <summary>
/// Helper para mostrar el ToolTip nativo de Windows organizado en 3 filas:
/// 1. App fuente de audio (con icono ▶ o ⏸)
/// 2. Nombre completo de la canción
/// 3. Nombre completo del artista
/// Idéntico en contenido, estructura y estilo al tooltip del icono de la bandeja del sistema (tray).
/// </summary>
public static class TruncatedToolTipHelper
{
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>
    /// Adjunta al elemento especificado el ToolTip nativo de 3 filas con el estilo por defecto de Windows.
    /// Se muestra siempre al hacer hover si hay una pista activa.
    /// </summary>
    public static void Attach(
        FrameworkElement targetElement,
        Func<(string Title, string Artist, string? DisplayName, bool IsPlaying, TextBlock TxtTitle, TextBlock TxtArtist)> infoProvider)
    {
        var toolTip = new WpfToolTip
        {
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            HorizontalOffset = 0,
            Background = MediaBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HasDropShadow = true,
            IsHitTestVisible = false
        };

        // Estilo exacto del ToolTip por defecto de Windows (Shell Dark ToolTip)
        var border = new Border
        {
            Background = new SolidColorBrush(MediaColor.FromRgb(43, 43, 43)), // #2B2B2B - Fondo nativo Windows
            BorderBrush = new SolidColorBrush(MediaColor.FromRgb(68, 68, 68)), // #444444 - Borde nativo Windows
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4, 8, 5),
            MaxWidth = 480,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 8,
                ShadowDepth = 2,
                Opacity = 0.45,
                Direction = 270,
                Color = Colors.Black
            }
        };

        // Un único TextBlock con Segoe UI estándar idéntico al tooltip del tray
        var textBlock = new TextBlock
        {
            Foreground = MediaBrushes.White,
            FontFamily = new MediaFontFamily("Segoe UI, Segoe UI Symbol"),
            FontSize = 12,
            FontWeight = FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            MaxWidth = 460,
            IsHitTestVisible = false
        };

        border.Child = textBlock;
        toolTip.Content = border;

        // Garantizar que la ventanita esté SIEMPRE por encima (HWND_TOPMOST)
        toolTip.Opened += (s, e) =>
        {
            try
            {
                var source = (HwndSource?)PresentationSource.FromVisual(border) ??
                             (HwndSource?)PresentationSource.FromVisual(toolTip);

                if (source != null && source.Handle != IntPtr.Zero)
                {
                    SetWindowPos(source.Handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
            }
            catch { }
        };

        // Configuración de ToolTipService en el elemento objetivo
        ToolTipService.SetToolTip(targetElement, toolTip);
        ToolTipService.SetInitialShowDelay(targetElement, 150);
        ToolTipService.SetBetweenShowDelay(targetElement, 0);
        ToolTipService.SetShowDuration(targetElement, 25000);
        ToolTipService.SetPlacement(targetElement, PlacementMode.Top);

        targetElement.ToolTipOpening += (s, e) =>
        {
            var info = infoProvider();
            string title = info.Title?.Trim() ?? string.Empty;
            string artist = info.Artist?.Trim() ?? string.Empty;
            string displayName = info.DisplayName?.Trim() ?? string.Empty;

            // Si no hay reproducción o es texto genérico vacío, cancelar
            if (string.IsNullOrWhiteSpace(title) ||
                title.Equals("Sin reproducción", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Sin título", StringComparison.OrdinalIgnoreCase))
            {
                e.Handled = true;
                return;
            }

            // Exactamente el mismo formato de 3 líneas que el tray:
            // 1. ▶/⏸ App
            // 2. Nombre de la canción
            // 3. Nombre del artista
            string icon = info.IsPlaying ? "▶" : "⏸";
            string appName = !string.IsNullOrWhiteSpace(displayName) ? displayName : "Audio";

            bool hasArtist = !string.IsNullOrWhiteSpace(artist) &&
                             !artist.Equals("Ninguna fuente activa", StringComparison.OrdinalIgnoreCase);

            string fullText;
            if (hasArtist)
            {
                fullText = $"{icon} {appName}\n{title}\n{artist}";
            }
            else
            {
                fullText = $"{icon} {appName}\n{title}";
            }

            textBlock.Text = fullText;
        };
    }
}
