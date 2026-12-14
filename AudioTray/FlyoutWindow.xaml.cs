using System;

using System.Collections.Generic;

using System.Diagnostics;

using System.Linq;

using System.Runtime.InteropServices;

using System.Threading;

using System.Threading.Tasks;

using System.Windows;

using System.Windows.Automation;

using System.Windows.Input;

using System.Windows.Media;
using System.Windows.Media.Imaging;


using System.Windows.Shapes;

using System.Windows.Threading;

using MediaColor = System.Windows.Media.Color;

using WpfApplication = System.Windows.Application;

using WpfButton = System.Windows.Controls.Button;

using WpfOrientation = System.Windows.Controls.Orientation;

using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;

using WpfVerticalAlignment = System.Windows.VerticalAlignment;



namespace AudioTray;



public partial class FlyoutWindow : Window

{

    private readonly MediaManager _mediaManager;

    private static readonly Geometry PlayGeometry = Geometry.Parse("M 7,5 V 19 L 19,12 Z");

    private static readonly Geometry PauseGeometry = Geometry.Parse("M 5.5,5 H 9.5 V 19 H 5.5 Z M 14.5,5 H 18.5 V 19 H 14.5 Z");



    // Windows 11 Fluent Acrylic Palette

    private static readonly SolidColorBrush ActivePillBg = new(MediaColor.FromArgb(90, 255, 255, 255));

    private static readonly SolidColorBrush InactivePillBg = new(MediaColor.FromArgb(25, 255, 255, 255));

    private static readonly SolidColorBrush ActivePillBorder = new(MediaColor.FromArgb(160, 255, 255, 255));

    private static readonly SolidColorBrush InactivePillBorder = new(MediaColor.FromArgb(40, 255, 255, 255));

    private static readonly SolidColorBrush ActivePillFg = new(MediaColor.FromRgb(255, 255, 255));

    private static readonly SolidColorBrush InactivePillFg = new(MediaColor.FromRgb(203, 213, 225));

    private static readonly SolidColorBrush PlayingDotGreen = new(MediaColor.FromRgb(34, 197, 94)); // Vibrant playing dot

    private static readonly SolidColorBrush SpotifyGreenBrush = new(MediaColor.FromRgb(30, 215, 96)); // #1ED760

    private static readonly SolidColorBrush HeartOutlineBrush = new(MediaColor.FromRgb(203, 213, 225)); // #CBD5E1



    private readonly DispatcherTimer _hoverCheckTimer;
    private readonly DispatcherTimer _volumeAutoHideTimer = new();
    private readonly DispatcherTimer _progressTimer = new();
    private MediaSessionItem? _currentTrackSession;
    private bool _isSeekingProgress = false;
    private double _progressDurationSeconds = 0;
    private double _progressCurrentSeconds = 0;
    private DateTime _seekGraceUntilUtc = DateTime.MinValue;
    private bool _openedFromVolume = false;

    public DateTime LastHideTime { get; private set; } = DateTime.MinValue;

    private DateTime _openedTime = DateTime.MinValue;

    private bool _hasEnteredWindow = false;

    private int _outsideCount = 0;

    private bool _isPinned = false;

    private double _defaultLeft;

    private double _defaultTop;

    private string? _lastRenderedSelectedSessionId;



    private int _wheelDeltaAccumulator = 0;

    private bool _isCurrentTrackLiked = false;

    private string _currentTrackKey = string.Empty;

    private string _currentArtist = string.Empty;

    private string _currentTitle = string.Empty;

    private string? _currentSpotifyTrackId = null;

    private CancellationTokenSource? _spotifyCheckCts;

    public event Action<bool, bool>? SpotifyMatchStateChanged;
    public bool HasSpotifyMatch => BtnSpotifyHeart != null && BtnSpotifyHeart.IsEnabled;
    public bool IsCurrentTrackLiked => _isCurrentTrackLiked;

    public void ToggleSpotifyLiked()
    {
        if (BtnSpotifyHeart == null || !BtnSpotifyHeart.IsEnabled) return;
        BtnSpotifyHeart_Click(this, new RoutedEventArgs());
    }

    private void NotifySpotifyMatchState()
    {
        bool hasMatch = (BtnSpotifyHeart != null && BtnSpotifyHeart.IsEnabled);
        SpotifyMatchStateChanged?.Invoke(hasMatch, _isCurrentTrackLiked);
    }

    private void SetSpotifyHeartDisabled(string? tooltip = null)
    {
        if (BtnSpotifyHeart == null) return;
        BtnSpotifyHeart.Visibility = Visibility.Visible;
        BtnSpotifyHeart.IsEnabled = false;
        _isCurrentTrackLiked = false;
        PathHeart.Fill = System.Windows.Media.Brushes.Transparent;
        PathHeart.Stroke = HeartOutlineBrush;
        PathHeart.StrokeThickness = 1.8;
        BtnSpotifyHeart.ToolTip = tooltip ?? "No disponible para esta pista (sin coincidencia o conexión con Spotify)";
        NotifySpotifyMatchState();
    }



    // Win32 APIs to find and send shortcuts to Spotify

    [DllImport("user32.dll", SetLastError = true)]

    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);



    [DllImport("user32.dll", SetLastError = true)]

    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool SetForegroundWindow(IntPtr hWnd);



    [DllImport("user32.dll")]

    private static extern IntPtr GetForegroundWindow();



    [DllImport("user32.dll")]

    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);



    [DllImport("user32.dll")]

    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);



    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]

    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);



    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]

    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool IsWindowVisible(IntPtr hWnd);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool IsIconic(IntPtr hWnd);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool BringWindowToTop(IntPtr hWnd);



    private const int SW_RESTORE = 9;

    private const int SW_SHOW = 5;



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);



    [StructLayout(LayoutKind.Sequential)]

    private struct RECT

    {

        public int Left;

        public int Top;

        public int Right;

        public int Bottom;

    }



    private const byte VK_SHIFT = 0x10;

    private const byte VK_MENU = 0x12; // Alt

    private const byte VK_B = 0x42;

    private const uint KEYEVENTF_KEYUP = 0x0002;



    public static void BringWindowToForeground(IntPtr hWnd)

    {

        if (hWnd == IntPtr.Zero) return;



        if (IsIconic(hWnd))

        {

            ShowWindow(hWnd, SW_RESTORE);

        }

        else

        {

            ShowWindow(hWnd, SW_SHOW);

        }



        keybd_event(VK_MENU, 0, 0, 0);

        BringWindowToTop(hWnd);

        SetForegroundWindow(hWnd);

        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, 0);

    }



    public FlyoutWindow(MediaManager mediaManager)

    {

        InitializeComponent();

        Icon = IconHelper.CreateAppIconImage(64);

        _mediaManager = mediaManager;

        _mediaManager.SessionsUpdated += MediaManager_SessionsUpdated;

        TruncatedToolTipHelper.Attach(TrackInfoPanel, () =>
        {
            var session = _mediaManager.GetCurrentSelectedSession();
            return (
                TxtTitle.Text,
                TxtArtist.Text,
                session?.DisplayName,
                session?.IsPlaying ?? false,
                TxtTitle,
                TxtArtist
            );
        });



        SpotifyService.Instance.ConnectionChanged += (connected) =>

        {

            Dispatcher.Invoke(() =>

            {

                if (connected && !string.IsNullOrEmpty(_currentTrackKey))

                {

                    _currentSpotifyTrackId = null;

                    TriggerLiveSpotifyLikedCheck(_currentTrackKey);

                }

            });

        };



        ApplyBackdropSettings();

        AppSettings.SettingsChanged += () =>

        {

            Dispatcher.Invoke(ApplyBackdropSettings);

        };



        // Timer that tracks whether mouse has left the flyout window and tray area

        _hoverCheckTimer = new DispatcherTimer

        {

            Interval = TimeSpan.FromMilliseconds(150)

        };

        _hoverCheckTimer.Tick += HoverCheckTimer_Tick;
        _volumeAutoHideTimer.Tick += VolumeAutoHideTimer_Tick;
        _progressTimer.Interval = TimeSpan.FromMilliseconds(500);
        _progressTimer.Tick += ProgressTimer_Tick;

    }



    private void ApplyBackdropSettings()

    {

        // La ventana completa siempre se mantiene al 100% de opacidad

        this.Opacity = 1.0;



        double opacity = AppSettings.Current.BackdropOpacity;

        if (opacity < 0.1) opacity = 0.1;

        if (opacity > 1.0) opacity = 1.0;

        BackdropBlurImage.Opacity = opacity;



        int blur = AppSettings.Current.BackdropBlur;

        if (blur < 2) blur = 2;

        if (blur > 60) blur = 60;

        if (BackdropBlurEffect != null)

        {

            BackdropBlurEffect.Radius = blur;

        }

    }



    private void HoverCheckTimer_Tick(object? sender, EventArgs e)

    {

        if (!IsVisible)

        {

            _hoverCheckTimer.Stop();

            _outsideCount = 0;

            _hasEnteredWindow = false;

            return;

        }



        // Si la ventana está fijada (Pinned), NUNCA se cierra automáticamente por ratón

        if (_isPinned)

        {

            return;

        }



        // Si el usuario ya tiene el cursor dentro de la ventana del reproductor, NO se cierra

        if (IsMouseOver)

        {

            _hasEnteredWindow = true;
        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;

            _outsideCount = 0;

            return;

        }



        // Si recién se abrió y el usuario todavía no ha interactuado dentro de ella,

        // otorgar margen generoso de 2.5 segundos para mover el mouse con calma

        if (!_hasEnteredWindow && (DateTime.UtcNow - _openedTime).TotalMilliseconds < 2500)

        {

            return;

        }



        if (IconHelper.GetCursorPos(out var pt))

        {

            // 1. Si el cursor está en el área de la ventana (con margen de tolerancia)

            double w = ActualWidth > 0 ? ActualWidth : Width;

            double h = ActualHeight > 0 ? ActualHeight : Height;

            var winRect = new Rect(Left, Top, w, h);

            winRect.Inflate(20, 20);

            if (_openedFromVolume && _volumeAutoHideTimer.IsEnabled)
            {
                if (winRect.Contains(pt.X, pt.Y))
                {
                    _hasEnteredWindow = true;
        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;
                    _outsideCount = 0;
                    _volumeAutoHideTimer.Stop();
                    _openedFromVolume = false;
                }
                return;
            }



            if (winRect.Contains(pt.X, pt.Y))

            {

                _hasEnteredWindow = true;
        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;

                _outsideCount = 0;

                return;

            }



            // 2. Si todavía no ha entrado pero el cursor está en la bandeja o en el camino hacia la ventana

            if (!_hasEnteredWindow)

            {

                if (TrayMouseWheelHook.IsCursorOverTray(pt.X, pt.Y))

                {

                    _outsideCount = 0;

                    return;

                }



                var bridgeRect = new Rect(Left - 40, Top, w + 80, SystemParameters.PrimaryScreenHeight - Top + 10);

                if (bridgeRect.Contains(pt.X, pt.Y))

                {

                    _outsideCount = 0;

                    return;

                }

            }



            // Cursor genuinamente fuera de la ventana

            _outsideCount++;

            if (_outsideCount >= 3)

            {

                HideFlyout();

            }

        }

    }



    private void MediaManager_SessionsUpdated(IReadOnlyList<MediaSessionItem> sessions, MediaSessionItem? selected)

    {

        Dispatcher.Invoke(() =>

        {

            UpdateSourcesList(sessions, selected);

            UpdateMainPlayer(selected);

            if (selected != null && _currentTrackSession != null &&
                selected.Id == _currentTrackSession.Id &&
                DateTime.UtcNow < _seekGraceUntilUtc)
            {
                var diff = Math.Abs((selected.Position - _currentTrackSession.Position).TotalSeconds);
                if (diff > 2.0)
                {
                    selected.Position = _currentTrackSession.Position;
                    selected.TimelineUpdatedUtc = _currentTrackSession.TimelineUpdatedUtc;
                }
            }

            _currentTrackSession = selected;
            if (!_isSeekingProgress)
            {
                UpdateProgressDisplay(selected);
            }
            if (selected != null && selected.IsPlaying && selected.Duration > TimeSpan.Zero)
            {
                if (!_progressTimer.IsEnabled) _progressTimer.Start();
            }
            else
            {
                _progressTimer.Stop();
            }

        });

    }

    private void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isSeekingProgress)
        {
            UpdateProgressDisplay(_currentTrackSession);
        }
    }

    private void UpdateProgressDisplay(MediaSessionItem? session)
    {
        if (session == null || session.Duration <= TimeSpan.Zero)
        {
            ProgressRow.Visibility = Visibility.Hidden;
            _progressDurationSeconds = 0;
            _progressCurrentSeconds = 0;
            return;
        }

        ProgressRow.Visibility = Visibility.Visible;
        var pos = session.Position;
        if (session.IsPlaying)
        {
            var elapsed = DateTime.UtcNow - session.TimelineUpdatedUtc;
            if (elapsed > TimeSpan.Zero)
            {
                pos += elapsed;
            }
        }
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        if (pos > session.Duration) pos = session.Duration;

        _progressDurationSeconds = session.Duration.TotalSeconds;
        _progressCurrentSeconds = pos.TotalSeconds;
        RenderProgressBarVisuals();

        TxtPosition.Text = FormatTimeSpan(pos);
        TxtDuration.Text = FormatTimeSpan(session.Duration);
    }

    private void RenderProgressBarVisuals()
    {
        double width = ProgressBarHitArea.ActualWidth;
        if (width <= 0 || _progressDurationSeconds <= 0)
        {
            ProgressTrackFill.Width = 0;
            ProgressThumbTransform.X = -ProgressThumb.Width / 2.0;
            return;
        }

        double ratio = Math.Clamp(_progressCurrentSeconds / _progressDurationSeconds, 0.0, 1.0);
        double fillWidth = ratio * width;
        ProgressTrackFill.Width = fillWidth;
        double thumbHalf = ProgressThumb.Width / 2.0;
        ProgressThumbTransform.X = Math.Clamp(fillWidth - thumbHalf, 0, Math.Max(0, width - ProgressThumb.Width));
    }

    private static string FormatTimeSpan(TimeSpan ts)
    {
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");
    }

    private void UpdateProgressFromPoint(double x)
    {
        double width = ProgressBarHitArea.ActualWidth;
        if (width <= 0 || _progressDurationSeconds <= 0) return;

        double ratio = Math.Clamp(x / width, 0.0, 1.0);
        _progressCurrentSeconds = ratio * _progressDurationSeconds;
        RenderProgressBarVisuals();
        TxtPosition.Text = FormatTimeSpan(TimeSpan.FromSeconds(_progressCurrentSeconds));
    }

    private void ProgressBarHitArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderProgressBarVisuals();
    }

    private void ProgressBarHitArea_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        ProgressThumb.Width = 12;
        ProgressThumb.Height = 12;
        RenderProgressBarVisuals();
    }

    private void ProgressBarHitArea_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isSeekingProgress)
        {
            ProgressThumb.Width = 10;
            ProgressThumb.Height = 10;
            RenderProgressBarVisuals();
        }
    }

    private void ProgressBarHitArea_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ProgressRow.Visibility != Visibility.Visible || _progressDurationSeconds <= 0) return;
        _isSeekingProgress = true;
        _seekGraceUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
        ProgressBarHitArea.CaptureMouse();
        UpdateProgressFromPoint(e.GetPosition(ProgressBarHitArea).X);
        e.Handled = true;
    }

    private void ProgressBarHitArea_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isSeekingProgress && e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            UpdateProgressFromPoint(e.GetPosition(ProgressBarHitArea).X);
        }
    }

    private async void ProgressBarHitArea_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_isSeekingProgress) return;
        UpdateProgressFromPoint(e.GetPosition(ProgressBarHitArea).X);
        _isSeekingProgress = false;

        if (ProgressBarHitArea.IsMouseCaptured)
        {
            ProgressBarHitArea.ReleaseMouseCapture();
        }
        if (!ProgressBarHitArea.IsMouseOver)
        {
            ProgressThumb.Width = 10;
            ProgressThumb.Height = 10;
            RenderProgressBarVisuals();
        }

        var targetPos = TimeSpan.FromSeconds(_progressCurrentSeconds);
        if (_currentTrackSession != null)
        {
            _currentTrackSession.Position = targetPos;
            _currentTrackSession.TimelineUpdatedUtc = DateTime.UtcNow;
        }
        TxtPosition.Text = FormatTimeSpan(targetPos);
        _seekGraceUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
        e.Handled = true;

        await _mediaManager.SeekAsync(targetPos);
    }



    private static FrameworkElement CreateGlowingPlayingDot()
    {
        return new System.Windows.Controls.Border
        {
            Tag = "Dot",
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = PlayingDotGreen,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = WpfVerticalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 4,
                ShadowDepth = 0,
                Color = MediaColor.FromRgb(34, 197, 94),
                Opacity = 0.9
            }
        };
    }

    private void UpdateSourcesList(IReadOnlyList<MediaSessionItem> sessions, MediaSessionItem? selected)
    {
        if (sessions.Count == 0)
        {
            _lastRenderedSelectedSessionId = null;
            SourcesContainer.Children.Clear();
            var emptyLabel = new System.Windows.Controls.TextBlock
            {
                Text = "📻 Ninguna app multimedia activa",
                FontSize = 11,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(140, 140, 160)),
                VerticalAlignment = WpfVerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };
            SourcesContainer.Children.Add(emptyLabel);

            if (BtnOpenApp != null)
            {
                BtnOpenApp.IsEnabled = false;
                BtnOpenApp.ToolTip = "Ninguna fuente activa";
            }
            UpdateSourcesScrollViewerMask();
            return;
        }

        if (BtnOpenApp != null)
        {
            if (selected != null)
            {
                BtnOpenApp.IsEnabled = true;
                BtnOpenApp.ToolTip = $"Ir a {selected.DisplayName} (abrir o enfocar ventana)";
            }
            else
            {
                BtnOpenApp.IsEnabled = false;
                BtnOpenApp.ToolTip = "Ninguna fuente activa";
            }
        }

        double currentScroll = SourcesScrollViewer?.HorizontalOffset ?? 0;
        bool selectionChanged = _lastRenderedSelectedSessionId != selected?.Id;
        _lastRenderedSelectedSessionId = selected?.Id;

        // Comprobar si los botones ya existen para reutilizarlos y no parpadear ni reiniciar el scroll
        var existingButtons = SourcesContainer.Children.OfType<WpfButton>().ToList();
        bool sameSources = existingButtons.Count == sessions.Count &&
                           existingButtons.All(b => b.Tag is string id && sessions.Any(s => s.Id == id));

        if (sameSources)
        {
            foreach (var btn in existingButtons)
            {
                if (btn.Tag is string sid)
                {
                    var session = sessions.FirstOrDefault(s => s.Id == sid);
                    if (session != null)
                    {
                        bool isSel = selected != null && session.Id == selected.Id;
                        btn.Style = (Style)FindResource(isSel ? "ActiveSourcePillStyle" : "InactiveSourcePillStyle");

                        if (btn.Content is System.Windows.Controls.StackPanel sp)
                        {
                            var dot = sp.Children.OfType<FrameworkElement>().FirstOrDefault(c => (string?)c.Tag == "Dot");
                            if (session.IsPlaying && dot == null)
                            {
                                sp.Children.Insert(0, CreateGlowingPlayingDot());
                            }
                            else if (!session.IsPlaying && dot != null)
                            {
                                sp.Children.Remove(dot);
                            }

                            var tb = sp.Children.OfType<System.Windows.Controls.TextBlock>().FirstOrDefault(c => (string?)c.Tag == "Title");
                            if (tb != null)
                            {
                                tb.FontWeight = isSel ? FontWeights.SemiBold : FontWeights.Normal;
                            }
                        }

                        // Desplazar para que el botón de la fuente seleccionada siempre esté visible
                        if (isSel && selectionChanged)
                        {
                            btn.BringIntoView();
                        }
                    }
                }
            }
            UpdateSourcesScrollViewerMask();
            return;
        }

        // Reconstrucción completa si cambia la lista de apps activas
        SourcesContainer.Children.Clear();

        foreach (var session in sessions)
        {
            bool isSelected = selected != null && session.Id == selected.Id;

            var pillButton = new WpfButton
            {
                Tag = session.Id,
                Style = (Style)FindResource(isSelected ? "ActiveSourcePillStyle" : "InactiveSourcePillStyle")
            };

            var pillContent = new System.Windows.Controls.StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = WpfVerticalAlignment.Center
            };

            // Dot status indicator (Glowing green when audio is playing)
            if (session.IsPlaying)
            {
                pillContent.Children.Add(CreateGlowingPlayingDot());
            }

            var textBlock = new System.Windows.Controls.TextBlock
            {
                Tag = "Title",
                Text = session.DisplayName,
                FontSize = 11,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = WpfVerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 160
            };
            pillContent.Children.Add(textBlock);

            pillButton.Content = pillContent;
            pillButton.ToolTip = $"{session.DisplayName}: {session.Title} - {session.Artist} (clic para seleccionar o ir a la app)";

            var sessionId = session.Id;
            pillButton.Click += (s, e) =>
            {
                var curSelected = _mediaManager.GetCurrentSelectedSession();
                if (curSelected != null && string.Equals(curSelected.Id, sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    ActivateSessionApp(curSelected);
                }
                else
                {
                    _mediaManager.SelectSession(sessionId);
                    pillButton.BringIntoView();
                }
            };

            SourcesContainer.Children.Add(pillButton);
        }

        // Restaurar posición de desplazamiento anterior
        if (currentScroll > 0 && SourcesScrollViewer != null)
        {
            SourcesScrollViewer.ScrollToHorizontalOffset(currentScroll);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateSourcesScrollViewerMask);
    }

    private void SourcesScrollViewer_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)

    {

        UpdateSourcesScrollViewerMask();

    }



    private void SourcesScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)

    {

        // Gestionado en Window_PreviewMouseWheel para evitar conflictos de túnel/burbuja

    }



    private void UpdateSourcesScrollViewerMask()

    {

        if (SourcesScrollViewer == null) return;



        double offset = SourcesScrollViewer.HorizontalOffset;

        double extent = SourcesScrollViewer.ExtentWidth;

        double viewport = SourcesScrollViewer.ViewportWidth;



        // Si aún no se mide o el contenido entra completamente en el visor sin desbordar

        if (viewport <= 0 || extent <= viewport + 2)

        {

            SourcesScrollViewer.OpacityMask = null;

            return;

        }



        bool canScrollLeft = offset > 4;

        bool canScrollRight = offset < (extent - viewport - 4);



        if (!canScrollLeft && !canScrollRight)

        {

            SourcesScrollViewer.OpacityMask = null;

            return;

        }



        var brush = new LinearGradientBrush

        {

            StartPoint = new System.Windows.Point(0, 0),

            EndPoint = new System.Windows.Point(1, 0)

        };



        if (canScrollLeft && canScrollRight)

        {

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(0, 255, 255, 255), 0.0));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 0.10));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 0.85));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(0, 255, 255, 255), 1.0));

        }

        else if (canScrollLeft)

        {

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(0, 255, 255, 255), 0.0));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 0.12));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 1.0));

        }

        else

        {

            // Solo desborde a la derecha: difuminado suave antes del botón de ajustes

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 0.0));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(255, 255, 255, 255), 0.82));

            brush.GradientStops.Add(new GradientStop(MediaColor.FromArgb(0, 255, 255, 255), 1.0));

        }



        SourcesScrollViewer.OpacityMask = brush;

    }



    private void UpdateMainPlayer(MediaSessionItem? session)

    {

        if (session == null)

        {

            TxtTitle.Text = "Sin reproducción";

            TxtArtist.Text = "Ninguna fuente activa";

            

            var defaultArt = IconHelper.CreateDefaultAlbumArt(120);

            AlbumArtBrush.ImageSource = defaultArt;

            BackdropBlurImage.Source = null;

            SetSpotifyHeartDisabled("Sin reproducción activa");

            _currentTrackKey = string.Empty;

            _isCurrentTrackLiked = false;

            _spotifyCheckCts?.Cancel();

            BtnStop.IsEnabled = false;

            if (BtnOpenApp != null)

            {

                BtnOpenApp.IsEnabled = false;

                BtnOpenApp.ToolTip = "Ninguna fuente activa";

            }

            SetPlayState(false);

            return;

        }



        BtnStop.IsEnabled = true;

        if (BtnOpenApp != null)

        {

            BtnOpenApp.IsEnabled = true;

            BtnOpenApp.ToolTip = $"Ir a {session.DisplayName} (abrir o enfocar ventana)";

        }



        TxtTitle.Text = string.IsNullOrWhiteSpace(session.Title) ? "Sin título" : session.Title;

        TxtArtist.Text = string.IsNullOrWhiteSpace(session.Artist) ? session.DisplayName : session.Artist;



        // Album artwork + Backdrop blur

        if (session.Thumbnail != null)

        {

            AlbumArtBrush.ImageSource = session.Thumbnail;

            BackdropBlurImage.Source = session.Thumbnail;

        }

        else

        {

            var defaultArt = IconHelper.CreateDefaultAlbumArt(120);

            AlbumArtBrush.ImageSource = defaultArt;

            BackdropBlurImage.Source = null;

        }



        bool isSpotifyApp = session.DisplayName.Equals("Spotify", StringComparison.OrdinalIgnoreCase)

                            || session.AppId.ToLowerInvariant().Contains("spotify");



        _currentArtist = session.Artist ?? string.Empty;

        _currentTitle = session.Title ?? string.Empty;

        string newTrackKey = GetTrackKey(session.Artist, session.Title);



        bool trackChanged = !string.Equals(_currentTrackKey, newTrackKey, StringComparison.OrdinalIgnoreCase);

        if (trackChanged)

        {

            _currentTrackKey = newTrackKey;

            _currentSpotifyTrackId = null;

            _isCurrentTrackLiked = false;

        }



        // Si es la app de Spotify de escritorio, habilitar el corazón inmediatamente
        if (isSpotifyApp)
        {
            BtnSpotifyHeart.Visibility = Visibility.Visible;
            BtnSpotifyHeart.IsEnabled = true;
            bool isLikedLocally = !string.IsNullOrEmpty(_currentTrackKey) && 
                                  AppSettings.Current.SpotifyLikedTracks.Contains(_currentTrackKey);
            _isCurrentTrackLiked = isLikedLocally;
            UpdateSpotifyHeartUI(_isCurrentTrackLiked);
        }
        else
        {
            // Para cualquier otra app (YouTube, navegador, VLC, etc.):
            // Mantener visible pero deshabilitado mientras busca en Spotify; se habilitará al confirmar coincidencia
            if (string.IsNullOrEmpty(_currentSpotifyTrackId))
            {
                SetSpotifyHeartDisabled("Buscando coincidencia en Spotify...");
            }
        }



        if (SpotifyService.Instance.CanRecognizeTracks || isSpotifyApp)

        {

            TriggerLiveSpotifyLikedCheck(newTrackKey, session);

        }

        else

        {

            _spotifyCheckCts?.Cancel();

        }



        SetPlayState(session.IsPlaying);

    }



    private void SetPlayState(bool isPlaying)

    {

        if (isPlaying)

        {

            PathPlayPause.Data = PauseGeometry;

            VbPlayPause.Margin = new Thickness(0, 0, 0, 0);

        }

        else

        {

            PathPlayPause.Data = PlayGeometry;

            VbPlayPause.Margin = new Thickness(2, 0, 0, 0);

        }

    }



    public void ToggleFlyout()

    {

        if (IsVisible)

        {

            HideFlyout();

            return;

        }



        if ((DateTime.UtcNow - LastHideTime).TotalMilliseconds < 350)

        {

            return;

        }



        ShowFlyout();

    }



    public void ToggleFlyoutAtLeft(double targetLeft)

    {

        if (IsVisible)

        {

            HideFlyout();

            return;

        }



        if ((DateTime.UtcNow - LastHideTime).TotalMilliseconds < 350)

        {

            return;

        }



        ShowFlyoutAtLeft(targetLeft);

    }



    public void ShowFlyoutAtLeft(double targetLeft)
    {
        if (!_isPinned)
        {
            var workingArea = SystemParameters.WorkArea;
            const double cardPadding = 10.0;
            const double dockMargin = 6.0;

            Left = Math.Max(dockMargin - cardPadding, targetLeft - cardPadding);
            Top = workingArea.Bottom - Height + (cardPadding - dockMargin);
            _defaultLeft = Left;
            _defaultTop = Top;
        }

        _openedTime = DateTime.UtcNow;
        _outsideCount = 0;
        _hasEnteredWindow = false;
        _lastRenderedSelectedSessionId = null;
        Show();
        _ = _mediaManager.RefreshAllSessionsAsync();
        _hoverCheckTimer.Start();

        RefreshSpotifyStateOnOpen();
    }

    public void ShowFlyout()
    {
        // Only reposition to default corner if not pinned (user may have dragged it)
        if (!_isPinned)
        {
            var workingArea = SystemParameters.WorkArea;
            const double cardPadding = 10.0;
            const double dockMargin = 6.0;

            Left = workingArea.Right - Width + (cardPadding - dockMargin);
            Top = workingArea.Bottom - Height + (cardPadding - dockMargin);
            _defaultLeft = Left;
            _defaultTop = Top;
        }

        _openedTime = DateTime.UtcNow;

        _outsideCount = 0;

        _hasEnteredWindow = false;

        _lastRenderedSelectedSessionId = null;

        Show();

        _ = _mediaManager.RefreshAllSessionsAsync();

        _hoverCheckTimer.Start();

        RefreshSpotifyStateOnOpen();

    }

    private void RefreshSpotifyStateOnOpen()
    {
        if (string.IsNullOrEmpty(_currentTrackKey)) return;

        // Si ya tenemos el trackId resuelto y el estado liked en caché vigente (o la API está en cooldown),
        // evitar llamadas redundantes a la API de Spotify al simplemente abrir el flyout.
        if (!string.IsNullOrEmpty(_currentSpotifyTrackId))
        {
            var cachedLiked = SpotifyService.Instance.TryGetCachedLikedStatus(_currentSpotifyTrackId);
            if (cachedLiked.HasValue)
            {
                _isCurrentTrackLiked = cachedLiked.Value;
                UpdateSpotifyHeartUI(_isCurrentTrackLiked);
                return;
            }

            if (SpotifyService.Instance.IsApiRateLimited)
            {
                return;
            }
        }

        var sel = _mediaManager.GetCurrentSelectedSession();
        TriggerLiveSpotifyLikedCheck(_currentTrackKey, sel);
    }



    public void HideFlyout()

    {

        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;
        LastHideTime = DateTime.UtcNow;

        _outsideCount = 0;

        _hasEnteredWindow = false;

        _hoverCheckTimer.Stop();

        Hide();

    }



    public void ShowFlyoutForVolumeAtLeft(double targetLeft, int durationMs = 2500)
    {
        _openedFromVolume = true;
        _hasEnteredWindow = false;
        _outsideCount = 0;

        if (!IsVisible)
        {
            ShowFlyoutAtLeft(targetLeft);
            _openedFromVolume = true;
        }
        else
        {
            if (!_isPinned)
            {
                var workingArea = SystemParameters.WorkArea;
                const double cardPadding = 10.0;
                const double dockMargin = 6.0;

                Left = Math.Max(dockMargin - cardPadding, targetLeft - cardPadding);
                Top = workingArea.Bottom - Height + (cardPadding - dockMargin);
                _defaultLeft = Left;
                _defaultTop = Top;
            }
            _ = _mediaManager.RefreshAllSessionsAsync();
        }

        _volumeAutoHideTimer.Stop();
        _volumeAutoHideTimer.Interval = TimeSpan.FromMilliseconds(durationMs > 0 ? durationMs : 2500);
        _volumeAutoHideTimer.Start();
    }

    public void ShowFlyoutForVolumeAtTray(int durationMs = 2500)
    {
        _openedFromVolume = true;
        _hasEnteredWindow = false;
        _outsideCount = 0;

        if (!IsVisible)
        {
            ShowFlyout();
            _openedFromVolume = true;
        }
        else
        {
            if (!_isPinned)
            {
                var workingArea = SystemParameters.WorkArea;
                const double cardPadding = 10.0;
                const double dockMargin = 6.0;

                Left = workingArea.Right - Width + (cardPadding - dockMargin);
                Top = workingArea.Bottom - Height + (cardPadding - dockMargin);
                _defaultLeft = Left;
                _defaultTop = Top;
            }
            _ = _mediaManager.RefreshAllSessionsAsync();
        }

        _volumeAutoHideTimer.Stop();
        _volumeAutoHideTimer.Interval = TimeSpan.FromMilliseconds(durationMs > 0 ? durationMs : 2500);
        _volumeAutoHideTimer.Start();
    }

    public void KeepFlyoutOpenForVolume(int durationMs = 2500)
    {
        _openedFromVolume = true;
        _outsideCount = 0;
        _ = _mediaManager.RefreshAllSessionsAsync();
        _volumeAutoHideTimer.Stop();
        _volumeAutoHideTimer.Interval = TimeSpan.FromMilliseconds(durationMs > 0 ? durationMs : 2500);
        _volumeAutoHideTimer.Start();
    }

    public void ShowFlyoutForVolume(int durationMs = 2500)
    {
        ShowFlyoutForVolumeAtTray(durationMs);
    }

    private void VolumeAutoHideTimer_Tick(object? sender, EventArgs e)
    {
        _volumeAutoHideTimer.Stop();

        if (_isPinned)
        {
            _openedFromVolume = false;
            return;
        }

        if (IconHelper.GetCursorPos(out var pt))
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double h = ActualHeight > 0 ? ActualHeight : Height;
            var winRect = new Rect(Left, Top, w, h);
            winRect.Inflate(15, 15);
            if (winRect.Contains(pt.X, pt.Y))
            {
                _hasEnteredWindow = true;
        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;
                _openedFromVolume = false;
                return;
            }
        }

        _openedFromVolume = false;
        HideFlyout();
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)

    {

        _hasEnteredWindow = true;
        _volumeAutoHideTimer.Stop();
        _openedFromVolume = false;

        _outsideCount = 0;

    }



    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)

    {

        // Handled smoothly by HoverCheckTimer without immediate abrupt closing

    }



    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)

    {

        // En el reproductor flotante, la rueda del ratón navega entre las fuentes de audio activas

        // para inspeccionar y controlar lo que reproduce cada aplicación

        e.Handled = true;



        _wheelDeltaAccumulator += e.Delta;



        if (_wheelDeltaAccumulator >= 120)

        {

            _wheelDeltaAccumulator = 0;

            _mediaManager.SelectPreviousSession();

        }

        else if (_wheelDeltaAccumulator <= -120)

        {

            _wheelDeltaAccumulator = 0;

            _mediaManager.SelectNextSession();

        }

    }



    private async void BtnStop_Click(object sender, RoutedEventArgs e)

    {

        await _mediaManager.StopCurrentSessionAsync();

    }



    private async void BtnPrev_Click(object sender, RoutedEventArgs e)

    {

        await _mediaManager.SkipPreviousAsync();

    }



    private async void BtnPlayPause_Click(object sender, RoutedEventArgs e)

    {

        await _mediaManager.TogglePlayPauseAsync();

    }



    private async void BtnNext_Click(object sender, RoutedEventArgs e)

    {

        await _mediaManager.SkipNextAsync();

    }



    private async void BtnSpotifyHeart_Click(object sender, RoutedEventArgs e)

    {

        try
        {
            var session = _mediaManager.GetCurrentSelectedSession();
            bool isSpotifyApp = session != null && 
                (session.DisplayName.Equals("Spotify", StringComparison.OrdinalIgnoreCase)
                 || session.AppId.ToLowerInvariant().Contains("spotify"));

            // 1. Si la API oficial de Spotify está conectada:
            if (SpotifyService.Instance.IsConnected)
            {
                string? trackId = _currentSpotifyTrackId;
                if (string.IsNullOrEmpty(trackId))
                {
                    if (isSpotifyApp)
                    {
                        var cur = await SpotifyService.Instance.GetCurrentlyPlayingTrackAsync();
                        trackId = cur?.Id;
                    }
                    else
                    {
                        trackId = await SpotifyService.Instance.ResolveTrackIdAsync(_currentArtist, _currentTitle, false);
                    }
                    _currentSpotifyTrackId = trackId;
                }

                if (!string.IsNullOrEmpty(trackId))
                {
                    bool targetState = !_isCurrentTrackLiked;
                    _isCurrentTrackLiked = targetState;
                    UpdateSpotifyHeartUI(_isCurrentTrackLiked);

                    var apiResult = await SpotifyService.Instance.ToggleTrackLikedAsync(trackId, !targetState);
                    if (apiResult.HasValue)
                    {
                        _isCurrentTrackLiked = apiResult.Value;
                        UpdateSpotifyHeartUI(_isCurrentTrackLiked);

                        if (!string.IsNullOrEmpty(_currentTrackKey))
                        {
                            if (_isCurrentTrackLiked)
                                AppSettings.Current.SpotifyLikedTracks.Add(_currentTrackKey);
                            else
                                AppSettings.Current.SpotifyLikedTracks.Remove(_currentTrackKey);
                            AppSettings.Current.Save();
                        }
                        return;
                    }
                }
            }



            // Fallback (UIA + Shift+Alt+B si la API no está configurada o falló)

            bool invokedViaUia = false;

            IntPtr spotifyHwnd = FindSpotifyWindow();



            if (spotifyHwnd != IntPtr.Zero)

            {

                try

                {

                    var root = AutomationElement.FromHandle(spotifyHwnd);

                    if (root != null)

                    {

                        var cond = new OrCondition(

                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),

                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)

                        );

                        var elements = root.FindAll(TreeScope.Descendants, cond);

                        foreach (AutomationElement el in elements)

                        {

                            string name = (el.Current.Name ?? string.Empty).Trim();

                            string autoId = (el.Current.AutomationId ?? string.Empty).Trim();

                            if (IsSidebarOrNavigationButton(name, autoId)) continue;

                            if (IsTrackLikeButtonCandidate(name, "", autoId))

                            {

                                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? inv) && inv is InvokePattern invoke)

                                {

                                    invoke.Invoke();

                                    invokedViaUia = true;

                                    LogSpotifyDebug($"BtnSpotifyHeart_Click: invoked directly via UIA button '{name}'");

                                    break;

                                }

                            }

                        }

                    }

                }

                catch { }

            }



            if (!invokedViaUia)

            {

                var origHwnd = GetForegroundWindow();

                if (spotifyHwnd != IntPtr.Zero)

                {

                    SetForegroundWindow(spotifyHwnd);

                    await Task.Delay(40);

                }



                // Enviar Shift + Alt + B

                keybd_event(VK_SHIFT, 0, 0, 0);

                keybd_event(VK_MENU, 0, 0, 0);

                keybd_event(VK_B, 0, 0, 0);

                keybd_event(VK_B, 0, KEYEVENTF_KEYUP, 0);

                keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, 0);

                keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP, 0);



                if (origHwnd != IntPtr.Zero)

                {

                    await Task.Delay(40);

                    SetForegroundWindow(origHwnd);

                }

            }



            // Alternar estado visual de favoritos inmediatamente

            _isCurrentTrackLiked = !_isCurrentTrackLiked;

            UpdateSpotifyHeartUI(_isCurrentTrackLiked);



            if (!string.IsNullOrEmpty(_currentTrackKey))

            {

                if (_isCurrentTrackLiked)

                {

                    AppSettings.Current.SpotifyLikedTracks.Add(_currentTrackKey);

                }

                else

                {

                    AppSettings.Current.SpotifyLikedTracks.Remove(_currentTrackKey);

                }

                AppSettings.Current.Save();



                // Re-verificar tras 500ms para asegurar sincronización con la app de Spotify

                _ = Task.Run(async () =>

                {

                    await Task.Delay(500);

                    Dispatcher.Invoke(() => TriggerLiveSpotifyLikedCheck(_currentTrackKey));

                });

            }

        }

        catch (Exception ex)

        {

            System.Diagnostics.Debug.WriteLine($"[SpotifyHeart] Error: {ex.Message}");

        }

    }



    private void TriggerLiveSpotifyLikedCheck(string trackKey, MediaSessionItem? session = null)

    {

        _spotifyCheckCts?.Cancel();

        _spotifyCheckCts = new CancellationTokenSource();

        var token = _spotifyCheckCts.Token;



        _ = Task.Run(async () =>

        {

            try

            {

                await Task.Delay(250, token);

                if (token.IsCancellationRequested) return;



                session ??= _mediaManager.GetCurrentSelectedSession();

                bool isSpotifyApp = session != null && 
                    (session.DisplayName.Equals("Spotify", StringComparison.OrdinalIgnoreCase)
                     || session.AppId.ToLowerInvariant().Contains("spotify"));

                LogSpotifyDebug($"[TriggerLive] app='{session?.DisplayName}' isSpotifyApp={isSpotifyApp} artist='{_currentArtist}' title='{_currentTitle}'");

                if (!isSpotifyApp)
                {
                    IntPtr spotifyHwnd = FindSpotifyWindow();
                    if (spotifyHwnd != IntPtr.Zero && (_currentTrackKey?.ToLowerInvariant().Contains("spotify") == true || session?.DisplayName?.ToLowerInvariant().Contains("spotify") == true))
                    {
                        isSpotifyApp = true;
                    }
                }

                // ================================================================
                // ENFOQUE DEDICADO PARA CUANDO EL AUDIO PROVIENE DE SPOTIFY
                // ================================================================
                if (isSpotifyApp)
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                        {
                            BtnSpotifyHeart.Visibility = Visibility.Visible;
                            BtnSpotifyHeart.IsEnabled = true;
                        }
                    });

                    bool? liveLiked = null;

                    // A. Si la API oficial está conectada, usar caché si existe o obtener la pista EXACTA en reproducción
                    if (SpotifyService.Instance.IsConnected)
                    {
                        if (!string.IsNullOrEmpty(_currentSpotifyTrackId))
                        {
                            liveLiked = SpotifyService.Instance.TryGetCachedLikedStatus(_currentSpotifyTrackId);
                        }

                        if (!liveLiked.HasValue && !SpotifyService.Instance.IsApiRateLimited)
                        {
                            var playing = !string.IsNullOrEmpty(_currentSpotifyTrackId)
                                ? null
                                : await SpotifyService.Instance.GetCurrentlyPlayingTrackAsync();

                            string? resolvedId = !string.IsNullOrEmpty(_currentSpotifyTrackId)
                                ? _currentSpotifyTrackId
                                : playing?.Id;

                            if (!string.IsNullOrEmpty(resolvedId) && !token.IsCancellationRequested)
                            {
                                _currentSpotifyTrackId = resolvedId;
                                liveLiked = await SpotifyService.Instance.CheckIsLikedAsync(resolvedId);
                                LogSpotifyDebug($"[SpotifyApp] Exact track {resolvedId} CheckIsLiked -> {liveLiked}");

                                if (playing != null && !string.IsNullOrEmpty(playing.ArtworkUrl))
                                {
                                    Dispatcher.Invoke(() =>
                                    {
                                        if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                                        {
                                            ApplyResolvedArtwork(playing.ArtworkUrl, session);
                                        }
                                    });
                                }
                            }
                        }
                    }

                    // B. Si la API no devolvió estado 'liked' o no está conectada, consultar directamente la app de Spotify mediante UI Automation
                    if (!liveLiked.HasValue && !token.IsCancellationRequested)
                    {
                        liveLiked = CheckSpotifyLiveLikedStatus();
                        LogSpotifyDebug($"[SpotifyApp] UI Automation live liked status -> {liveLiked}");
                    }

                    // C. Aplicar el estado a la interfaz
                    if (!token.IsCancellationRequested)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                            {
                                BtnSpotifyHeart.Visibility = Visibility.Visible;
                                BtnSpotifyHeart.IsEnabled = true;
                                bool isLocallyLiked = !string.IsNullOrEmpty(_currentTrackKey) && AppSettings.Current.SpotifyLikedTracks.Contains(_currentTrackKey);
                                _isCurrentTrackLiked = liveLiked ?? isLocallyLiked;
                                UpdateSpotifyHeartUI(_isCurrentTrackLiked);

                                if (!string.IsNullOrEmpty(_currentTrackKey))
                                {
                                    if (_isCurrentTrackLiked)
                                    {
                                        if (AppSettings.Current.SpotifyLikedTracks.Add(_currentTrackKey))
                                            AppSettings.Current.Save();
                                    }
                                    else if (liveLiked.HasValue && !liveLiked.Value)
                                    {
                                        if (AppSettings.Current.SpotifyLikedTracks.Remove(_currentTrackKey))
                                            AppSettings.Current.Save();
                                    }
                                }
                            }
                        });
                    }

                    return;
                }

                // ================================================================
                // ENFOQUE PARA FUENTES EXTERNAS (YouTube, Edge, Chrome, VLC, Radio, etc.)
                // ================================================================
                bool? externalLiveLiked = null;
                var details = await SpotifyService.Instance.ResolveTrackDetailsAsync(_currentArtist, _currentTitle, false);
                if (details != null && !string.IsNullOrEmpty(details.Id) && !token.IsCancellationRequested)
                {
                    _currentSpotifyTrackId = details.Id;

                    // Si la sesión no tenía carátula (o solo tenía la genérica predeterminada), aplicar la carátula oficial de Spotify
                    if (!string.IsNullOrEmpty(details.ArtworkUrl))
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                            {
                                ApplyResolvedArtwork(details.ArtworkUrl, session);
                            }
                        });
                    }

                    if (SpotifyService.Instance.IsConnected)
                    {
                        externalLiveLiked = await SpotifyService.Instance.CheckIsLikedAsync(details.Id);
                    }

                    // Coincidencia confirmada en Spotify: mostrar botón de corazón
                    Dispatcher.Invoke(() =>
                    {
                        if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                        {
                            BtnSpotifyHeart.Visibility = Visibility.Visible;
                            BtnSpotifyHeart.IsEnabled = true;
                            bool isLocallyLiked = !string.IsNullOrEmpty(_currentTrackKey) && AppSettings.Current.SpotifyLikedTracks.Contains(_currentTrackKey);
                            _isCurrentTrackLiked = externalLiveLiked ?? isLocallyLiked;
                            UpdateSpotifyHeartUI(_isCurrentTrackLiked);

                            if (!string.IsNullOrEmpty(_currentTrackKey))
                            {
                                if (_isCurrentTrackLiked)
                                {
                                    if (AppSettings.Current.SpotifyLikedTracks.Add(_currentTrackKey))
                                        AppSettings.Current.Save();
                                }
                                else if (externalLiveLiked.HasValue && !externalLiveLiked.Value)
                                {
                                    if (AppSettings.Current.SpotifyLikedTracks.Remove(_currentTrackKey))
                                        AppSettings.Current.Save();
                                }
                            }
                        }
                    });
                    return;
                }
                else
                {
                    // No se encontró coincidencia en Spotify
                    Dispatcher.Invoke(() =>
                    {
                        if (string.Equals(_currentTrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                        {
                            _currentSpotifyTrackId = null;
                            if (!isSpotifyApp)
                            {
                                SetSpotifyHeartDisabled("No se encontró coincidencia en Spotify o no hay conexión");
                            }
                        }
                    });
                }

            }

            catch (OperationCanceledException) { }

            catch (Exception ex)

            {

                LogSpotifyDebug($"TriggerLiveSpotifyLikedCheck exception: {ex.Message}");

            }

        }, token);

    }



    private void ApplyResolvedArtwork(string artworkUrl, MediaSessionItem? session)
    {
        try
        {
            if (session != null && session.Thumbnail != null) return;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(artworkUrl, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();

            if (session != null)
            {
                session.Thumbnail = bitmap;
            }

            AlbumArtBrush.ImageSource = bitmap;
            BackdropBlurImage.Source = bitmap;
            NotifySpotifyMatchState();
        }
        catch (Exception ex)
        {
            LogSpotifyDebug($"ApplyResolvedArtwork error: {ex.Message}");
        }
    }
    private static string GetTrackKey(string? artist, string? title)

    {

        string a = string.IsNullOrWhiteSpace(artist) ? "" : artist.Trim();

        string t = string.IsNullOrWhiteSpace(title) ? "" : title.Trim();

        return $"{a} - {t}";

    }



    private void UpdateSpotifyHeartUI(bool isLiked)

    {

        if (isLiked)

        {

            PathHeart.Fill = SpotifyGreenBrush;

            PathHeart.Stroke = SpotifyGreenBrush;

            PathHeart.StrokeThickness = 1.0;

            BtnSpotifyHeart.ToolTip = "En tus canciones favoritas de Spotify (clic para quitar)";

        }

        else

        {

            PathHeart.Fill = System.Windows.Media.Brushes.Transparent;

            PathHeart.Stroke = HeartOutlineBrush;

            PathHeart.StrokeThickness = 1.8;

            BtnSpotifyHeart.ToolTip = "Coincidencia en Spotify: clic para guardar en tus canciones favoritas";

        }

        NotifySpotifyMatchState();

    }



    private void BtnSpotifyHeart_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!BtnSpotifyHeart.IsEnabled) return;
        if (!_isCurrentTrackLiked)
        {
            PathHeart.Stroke = SpotifyGreenBrush;
        }
    }

    private void BtnSpotifyHeart_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!BtnSpotifyHeart.IsEnabled) return;
        if (!_isCurrentTrackLiked)
        {
            PathHeart.Stroke = HeartOutlineBrush;
        }
    }



    private static IntPtr FindSpotifyWindow()

    {

        IntPtr bestHwnd = IntPtr.Zero;

        int bestScore = -1;



        try

        {

            var spotifyProcs = System.Diagnostics.Process.GetProcesses()

                .Where(p => p.ProcessName.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase))

                .ToList();



            var pids = new HashSet<int>(spotifyProcs.Select(p => p.Id));

            LogSpotifyDebug($"FindSpotifyWindow: found {spotifyProcs.Count} Spotify processes (PIDs: {string.Join(",", pids)})");



            EnumWindows((hWnd, lParam) =>

            {

                GetWindowThreadProcessId(hWnd, out uint pid);

                bool isOurPid = pids.Contains((int)pid);

                if (!isOurPid) return true;



                var sbClass = new System.Text.StringBuilder(256);

                GetClassName(hWnd, sbClass, 256);

                string className = sbClass.ToString();



                var sbTitle = new System.Text.StringBuilder(256);

                GetWindowText(hWnd, sbTitle, 256);

                string title = sbTitle.ToString();



                bool hasSpotifyTitle = title.Contains("Spotify", StringComparison.OrdinalIgnoreCase);



                if (isOurPid)

                {

                    GetWindowRect(hWnd, out RECT rect);

                    int width = rect.Right - rect.Left;

                    int height = rect.Bottom - rect.Top;

                    bool isVisible = IsWindowVisible(hWnd);

                    bool isIconic = IsIconic(hWnd);



                    LogSpotifyDebug($"EnumWin candidate: hWnd={hWnd}, pid={pid}, isOurPid={isOurPid}, class='{className}', title='{title}', vis={isVisible}, iconic={isIconic}, size={width}x{height}");



                    int score = 0;



                    if (className.Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))

                    {

                        score += 100;

                    }

                    else if (className.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase))

                    {

                        score += 50;

                    }



                    if (!string.IsNullOrWhiteSpace(title))

                    {

                        score += 50;

                    }



                    if (isVisible || isIconic)

                    {

                        score += 30;

                    }



                    if (width >= 300 && height >= 200)

                    {

                        score += 50;

                    }



                    if (score > bestScore)

                    {

                        bestScore = score;

                        bestHwnd = hWnd;

                    }

                }

                return true;

            }, IntPtr.Zero);

        }

        catch (Exception ex)

        {

            LogSpotifyDebug($"FindSpotifyWindow exception: {ex.Message}");

        }



        LogSpotifyDebug($"FindSpotifyWindow: selected bestHwnd={bestHwnd} with score={bestScore}");

        return bestHwnd;

    }



    private static bool? CheckSpotifyLiveLikedStatus()

    {

        try

        {

            IntPtr spotifyHwnd = FindSpotifyWindow();

            AutomationElement? root = null;



            if (spotifyHwnd != IntPtr.Zero)

            {

                try { root = AutomationElement.FromHandle(spotifyHwnd); } catch { }

            }



            // Fallback: buscar a través de los hijos del escritorio en caso de que Win32 EnumWindows no alcance la sesión

            if (root == null)

            {

                try

                {

                    var pids = new HashSet<int>(System.Diagnostics.Process.GetProcessesByName("Spotify").Select(p => p.Id));

                    var desktopChildren = AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);

                    foreach (AutomationElement child in desktopChildren)

                    {

                        try

                        {

                            if (pids.Contains(child.Current.ProcessId))

                            {

                                root = child;

                                spotifyHwnd = new IntPtr(child.Current.NativeWindowHandle);

                                LogSpotifyDebug($"Found Spotify via RootElement desktop search: hwnd={spotifyHwnd}, Name='{child.Current.Name}'");

                                break;

                            }

                        }

                        catch { }

                    }

                }

                catch { }

            }



            if (root == null)

            {

                LogSpotifyDebug("CheckSpotifyLiveLikedStatus: could not obtain Spotify root element.");

                return null;

            }



            // Chromium exposes interactive elements as Button, CheckBox, or Custom

            var cond = new OrCondition(

                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),

                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),

                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Custom)

            );



            var elements = root.FindAll(TreeScope.Descendants, cond);
            LogSpotifyDebug($"CheckSpotifyLiveLikedStatus: scanned {elements.Count} elements in Spotify (hwnd: {spotifyHwnd}).");

            RECT winRect = default;
            bool hasWinRect = spotifyHwnd != IntPtr.Zero && GetWindowRect(spotifyHwnd, out winRect);
            double bottomBarThreshold = hasWinRect ? (winRect.Bottom - 160) : 0;

            bool? lastCandidateStatus = null;

            foreach (AutomationElement el in elements)
            {
                try
                {
                    string name = (el.Current.Name ?? string.Empty).Trim();
                    string help = (el.Current.HelpText ?? string.Empty).Trim();
                    string itemStatus = (el.Current.ItemStatus ?? string.Empty).Trim();
                    string autoId = (el.Current.AutomationId ?? string.Empty).Trim();
                    string ctype = el.Current.ControlType.ProgrammaticName;

                    if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(help) || !string.IsNullOrEmpty(autoId))
                    {
                        LogSpotifyDebug($"[UIA] {ctype} Name='{name}' Help='{help}' AutoId='{autoId}' Status='{itemStatus}'");
                    }

                    if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(help) && string.IsNullOrEmpty(autoId))
                        continue;

                    // 1. Skip sidebar / navigation / playlist items that aren't the current track's button
                    if (IsSidebarOrNavigationButton(name, autoId))
                        continue;

                    // 2. Is this control a candidate for saving/liking the track?
                    if (!IsTrackLikeButtonCandidate(name, help, autoId))
                        continue;

                    LogSpotifyDebug($"Track like candidate found: Name='{name}', Help='{help}', AutoId='{autoId}', Status='{itemStatus}'");

                    bool isPlayerBar = false;
                    try
                    {
                        if (hasWinRect)
                        {
                            var r = el.Current.BoundingRectangle;
                            if (r.Top >= bottomBarThreshold && r.Left <= (winRect.Left + 600))
                            {
                                isPlayerBar = true;
                            }
                        }
                    }
                    catch { }

                    // 3. Check TogglePattern if available
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? pat) && pat is TogglePattern toggle)
                    {
                        if (toggle.Current.ToggleState == ToggleState.On)
                        {
                            LogSpotifyDebug($"ToggleState is ON -> LIKED (PlayerBar: {isPlayerBar})");
                            return true;
                        }

                        if (toggle.Current.ToggleState == ToggleState.Off)
                        {
                            LogSpotifyDebug($"ToggleState is OFF -> NOT LIKED (PlayerBar: {isPlayerBar})");
                            if (isPlayerBar) return false;
                            lastCandidateStatus = false;
                            continue;
                        }
                    }

                    string combined = $"{name} {help}".Trim();

                    // Check for Liked indicators first (priority)
                    if (MatchesLikedText(combined, itemStatus))
                    {
                        LogSpotifyDebug($"MatchesLikedText matched for '{combined}' -> LIKED (PlayerBar: {isPlayerBar})");
                        return true;
                    }

                    // Check for Unliked indicators
                    if (MatchesUnlikedText(combined, itemStatus))
                    {
                        LogSpotifyDebug($"MatchesUnlikedText matched for '{combined}' -> NOT LIKED candidate (PlayerBar: {isPlayerBar})");
                        if (isPlayerBar) return false;
                        lastCandidateStatus = false;
                    }
                }
                catch { }
            }



            if (lastCandidateStatus.HasValue)

            {

                LogSpotifyDebug($"CheckSpotifyLiveLikedStatus resolved to: {lastCandidateStatus.Value}");

                return lastCandidateStatus.Value;

            }

        }

        catch (Exception ex)

        {

            LogSpotifyDebug($"CheckSpotifyLiveLikedStatus error: {ex.Message}");

        }



        return null;

    }



    private static bool IsSidebarOrNavigationButton(string name, string autoId)

    {

        string n = name.ToLowerInvariant();

        string id = autoId.ToLowerInvariant();



        if (n.Equals("tu biblioteca") || n.Equals("your library"))

            return true;



        if (n.StartsWith("contraer") || n.StartsWith("colapsar") || n.StartsWith("expandir") ||

            n.StartsWith("collapse") || n.StartsWith("expand") ||

            n.StartsWith("buscar en") || n.StartsWith("search in") ||

            n.StartsWith("crear lista") || n.StartsWith("create playlist") ||

            n.StartsWith("filtros") || n.StartsWith("filters") ||

            n.StartsWith("reproducir ") || n.StartsWith("play ") ||

            n.StartsWith("pausar ") || n.StartsWith("pause ") ||

            n.StartsWith("más opciones para") || n.StartsWith("more options for") ||

            n.StartsWith("habilitar el modo") || n.StartsWith("enable smart") ||

            n.StartsWith("deshabilitar el modo") ||

            n.Contains("fijado") || n.Contains("descargados") || n.Contains("creada para") ||

            n.Contains("tus episodios") || n.Contains("your episodes"))

            return true;



        if (id.Contains("nav-bar") || id.Contains("your-library-header") || id.Contains("context-menu"))

            return true;



        return false;

    }



    private static bool IsTrackLikeButtonCandidate(string name, string help, string autoId)

    {

        string text = $"{name} {help}".ToLowerInvariant();



        if (autoId.Contains("like", StringComparison.OrdinalIgnoreCase) ||

            autoId.Contains("save", StringComparison.OrdinalIgnoreCase) ||

            autoId.Contains("heart", StringComparison.OrdinalIgnoreCase))

            return true;



        // Modern Spotify CEF: "Agregar a playlist", "Agregado a playlist", "Añadir a playlist", "En Tus me gusta", etc.

        if (text.Contains("playlist") && (text.Contains("agreg") || text.Contains("añad") || text.Contains("guard") ||

                                         text.Contains("quit") || text.Contains("elim") || text.Contains("add") ||

                                         text.Contains("remov") || text.Contains("sav")))

            return true;



        if (text.Contains("biblioteca") && (text.Contains("añad") || text.Contains("guard") ||

                                           text.Contains("quitar") || text.Contains("eliminar")))

            return true;



        if (text.Contains("me gusta") || text.Contains("favorit") || text.Contains("canciones que te gustan"))

            return true;



        if (text.Contains("library") && (text.Contains("add") || text.Contains("save") || text.Contains("remove")))

            return true;



        if (text.Contains("liked songs") || text.Equals("like") || text.Equals("liked"))

            return true;



        return false;

    }



    private static bool MatchesLikedText(string text, string itemStatus)

    {

        string t = text.ToLowerInvariant();

        string s = itemStatus.ToLowerInvariant();



        if (s.Contains("checked") || s.Contains("true") || s.Contains("pressed") || s.Contains("active"))

            return true;



        // Spanish:
        // "Agregado a playlist", "Agregada a playlist", "Añadida a...", "Guardada en...",
        // "En Tus me gusta", "Quitar de Tus me gusta", "Eliminar de...", "Ya no me gusta", "En tu biblioteca", etc.
        if (t.Contains("agregad") || t.Contains("añadid") ||
            t.Contains("guardad") || t.Contains("eliminar") || t.Contains("quitar") ||
            t.Contains("ya no me gusta") ||
            t.Contains("en tus me gusta") ||
            t.Contains("en canciones que te gustan") ||
            t.Contains("en tus canciones favoritas") ||
            t.Contains("en tu biblioteca") ||
            t.Contains("en tu biblioteca musical"))
            return true;

        // English:
        // "Added to playlist", "Added to Your Library", "Saved to Your Library", "Remove from Your Library", "Liked", "In your library"
        if (t.Contains("added") || t.Contains("saved") || t.Contains("remove") ||
            t.Contains("in your library") ||
            t.Contains("liked") || t.Equals("liked"))
            return true;



        return false;

    }



    private static bool MatchesUnlikedText(string text, string itemStatus)

    {

        string t = text.ToLowerInvariant();

        string s = itemStatus.ToLowerInvariant();



        if (s.Contains("unchecked") || s.Contains("false"))

            return true;



        // Spanish:

        // "Agregar a playlist", "Añadir a playlist", "Añadir a tu biblioteca", "Guardar en tu biblioteca", "Me gusta"

        if (t.Contains("agregar a") || t.Contains("añadir a") || t.Contains("guardar en") ||

            t.Contains("marcar como favorita") ||

            t.Equals("me gusta") || t.Equals("añadir") || t.Equals("agregar"))

            return true;



        // English:

        // "Add to playlist", "Add to Your Library", "Save to Your Library", "Save to Liked Songs", "Like"

        if (t.Contains("add to") || t.Contains("save to") ||

            t.Equals("like") || t.Equals("save"))

            return true;



        return false;

    }



    internal static void LogSpotifyDebug(string message)

    {

        try

        {

            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioTray");

            System.IO.Directory.CreateDirectory(dir);

            string logPath = System.IO.Path.Combine(dir, "spotify_debug.log");

            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");

        }

        catch { }

    }



    private void BtnCloseApp_Click(object sender, RoutedEventArgs e)

    {

        HideFlyout();

    }



    private void BtnOpenApp_Click(object sender, RoutedEventArgs e)

    {

        var selected = _mediaManager.GetCurrentSelectedSession();

        if (selected != null)

        {

            ActivateSessionApp(selected);

        }

    }



    private void ActivateSessionApp(MediaSessionItem? session)

    {

        if (session == null) return;



        try

        {

            string appId = session.AppId ?? "";

            string displayName = session.DisplayName ?? "";



            // 1. Si es Spotify, usar el localizador especializado

            if (displayName.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||

                appId.Contains("spotify", StringComparison.OrdinalIgnoreCase))

            {

                IntPtr spotifyHwnd = FindSpotifyWindow();

                if (spotifyHwnd != IntPtr.Zero)

                {

                    BringWindowToForeground(spotifyHwnd);

                    return;

                }

            }



            // 2. Mapeo de procesos según AppId o DisplayName

            string targetProcName = "";

            string lowerApp = appId.ToLowerInvariant();

            string lowerName = displayName.ToLowerInvariant();



            if (lowerApp.Contains("chrome") || lowerName.Contains("chrome")) targetProcName = "chrome";

            else if (lowerApp.Contains("msedge") || lowerName.Contains("edge")) targetProcName = "msedge";

            else if (lowerApp.Contains("firefox") || lowerName.Contains("firefox")) targetProcName = "firefox";

            else if (lowerApp.Contains("brave") || lowerName.Contains("brave")) targetProcName = "brave";

            else if (lowerApp.Contains("opera") || lowerName.Contains("opera")) targetProcName = "opera";

            else if (lowerApp.Contains("vivaldi") || lowerName.Contains("vivaldi")) targetProcName = "vivaldi";

            else if (lowerApp.Contains("vlc") || lowerName.Contains("vlc")) targetProcName = "vlc";

            else if (lowerApp.Contains("trdo") || lowerApp.Contains("traydio") || lowerName.Contains("traydio")) targetProcName = "traydio";

            else if (lowerApp.Contains("aimp") || lowerName.Contains("aimp")) targetProcName = "aimp";

            else if (lowerApp.Contains("foobar") || lowerName.Contains("foobar")) targetProcName = "foobar2000";

            else if (lowerApp.EndsWith(".exe"))

            {

                targetProcName = System.IO.Path.GetFileNameWithoutExtension(lowerApp);

            }



            // 3. Buscar ventana visible del proceso candidato

            if (!string.IsNullOrEmpty(targetProcName))

            {

                var procs = Process.GetProcessesByName(targetProcName);

                if (procs.Length > 0)

                {

                    var pids = new HashSet<int>(procs.Select(p => p.Id));

                    IntPtr foundHwnd = IntPtr.Zero;



                    EnumWindows((hWnd, lParam) =>

                    {

                        GetWindowThreadProcessId(hWnd, out uint pid);

                        if (pids.Contains((int)pid))

                        {

                            var sbTitle = new System.Text.StringBuilder(256);

                            GetWindowText(hWnd, sbTitle, 256);

                            string title = sbTitle.ToString();



                            GetWindowRect(hWnd, out RECT rect);

                            int w = rect.Right - rect.Left;

                            int h = rect.Bottom - rect.Top;



                            if ((IsWindowVisible(hWnd) || IsIconic(hWnd)) && w > 120 && h > 120)

                            {

                                foundHwnd = hWnd;

                                return false; // Detener búsqueda al hallar la ventana

                            }

                        }

                        return true;

                    }, IntPtr.Zero);



                    if (foundHwnd != IntPtr.Zero)

                    {

                        BringWindowToForeground(foundHwnd);

                        return;

                    }

                }

            }



            // 4. Si es una aplicación empaquetada UWP / Store con AUMID

            if (appId.Contains("!") || appId.Contains("_"))

            {

                try

                {

                    Process.Start(new ProcessStartInfo

                    {

                        FileName = "explorer.exe",

                        Arguments = $"shell:AppsFolder\\{appId}",

                        UseShellExecute = true

                    });

                    return;

                }

                catch { }

            }



            // 5. Fallback: buscar ventana por el DisplayName en el título

            if (!string.IsNullOrWhiteSpace(displayName))

            {

                IntPtr titleHwnd = IntPtr.Zero;

                EnumWindows((hWnd, lParam) =>

                {

                    var sbTitle = new System.Text.StringBuilder(256);

                    GetWindowText(hWnd, sbTitle, 256);

                    string title = sbTitle.ToString();



                    if (!string.IsNullOrWhiteSpace(title) && title.Contains(displayName, StringComparison.OrdinalIgnoreCase))

                    {

                        GetWindowRect(hWnd, out RECT rect);

                        if (rect.Right - rect.Left > 120 && rect.Bottom - rect.Top > 120)

                        {

                            titleHwnd = hWnd;

                            return false;

                        }

                    }

                    return true;

                }, IntPtr.Zero);



                if (titleHwnd != IntPtr.Zero)

                {

                    BringWindowToForeground(titleHwnd);

                }

            }

        }

        catch (Exception ex)

        {

            LogSpotifyDebug($"ActivateSessionApp error: {ex.Message}");

        }

    }



    private SettingsWindow? _settingsWindow;



    private void BtnSettings_Click(object sender, RoutedEventArgs e)

    {

        if (_settingsWindow == null || !_settingsWindow.IsLoaded)

        {

            _settingsWindow = new SettingsWindow();

            _settingsWindow.Closed += (s, ev) => _settingsWindow = null;

            _settingsWindow.Show();

        }

        else

        {

            _settingsWindow.Activate();

        }

    }

}

