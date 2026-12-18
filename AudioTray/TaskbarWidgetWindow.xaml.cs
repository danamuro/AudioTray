using System;

using System.IO;

using System.Linq;

using System.Runtime.InteropServices;

using System.Windows;

using System.Windows.Input;

using System.Windows.Interop;

using System.Windows.Media;

using System.Windows.Media.Imaging;

using System.Windows.Threading;

using Forms = System.Windows.Forms;

using MediaColor = System.Windows.Media.Color;



namespace AudioTray;



public partial class TaskbarWidgetWindow : Window

{

    private readonly MediaManager _mediaManager;

    private readonly Action<double> _openFlyoutAction;

    private readonly FlyoutWindow? _flyoutWindow;

    public event Action<double>? VolumeAdjusted;



    private bool _hasSpotifyMatch = false;

    private bool _isSpotifyLiked = false;

    private static readonly SolidColorBrush SpotifyGreenBrush = new(MediaColor.FromRgb(30, 215, 96)); // #1ED760

    private static readonly SolidColorBrush HeartOutlineBrush = new(MediaColor.FromRgb(203, 213, 225)); // #CBD5E1

    private static readonly Geometry PlayGeometry = Geometry.Parse("M 7,5 V 19 L 19,12 Z");

    private static readonly Geometry PauseGeometry = Geometry.Parse("M 5.5,5 H 9.5 V 19 H 5.5 Z M 14.5,5 H 18.5 V 19 H 14.5 Z");



    private static readonly SolidColorBrush NormalBg = new(MediaColor.FromArgb(200, 26, 26, 36));

    private static readonly SolidColorBrush HoverBg = new(MediaColor.FromArgb(240, 38, 38, 52));

    private static readonly SolidColorBrush NormalBorder = new(MediaColor.FromArgb(40, 255, 255, 255));

    private static readonly SolidColorBrush HoverBorder = new(MediaColor.FromArgb(70, 255, 255, 255));



    private readonly DispatcherTimer _positionTimer;

    // Hook de eventos de ventana de Windows para reaccionar al instante cuando la barra de tareas toma el frente
    private IntPtr _fgWinEventHook = IntPtr.Zero;
    private IntPtr _captureWinEventHook = IntPtr.Zero;
    private WinEventDelegate? _winEventProc;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // Win32 constants and functions to make the window not take focus and integrate cleanly
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint GW_HWNDPREV = 3;

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_CAPTURESTART = 0x0008;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);



    public TaskbarWidgetWindow(MediaManager mediaManager, Action<double> openFlyoutAction, FlyoutWindow? flyoutWindow = null)

    {

        InitializeComponent();

        Icon = IconHelper.CreateAppIconImage(64);

        _mediaManager = mediaManager;

        _openFlyoutAction = openFlyoutAction;

        _flyoutWindow = flyoutWindow;



        if (_flyoutWindow != null)

        {

            _flyoutWindow.SpotifyMatchStateChanged += (hasMatch, isLiked) =>

            {

                Dispatcher.Invoke(() =>

                {

                    UpdateSpotifyHeartWidget(hasMatch, isLiked);

                });

            };

            UpdateSpotifyHeartWidget(_flyoutWindow.HasSpotifyMatch, _flyoutWindow.IsCurrentTrackLiked);

        }



        TruncatedToolTipHelper.Attach(SongInfoGrid, () =>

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



        ApplySettings();

        PositionWidget();



        AppSettings.SettingsChanged += () =>

        {

            Dispatcher.Invoke(() =>

            {

                ApplySettings();

                PositionWidget();

            });

        };



        _mediaManager.SessionsUpdated += MediaManager_SessionsUpdated;



        try

        {

            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) =>

            {

                Dispatcher.Invoke(PositionWidget);

            };

        }

        catch { }



        // Monitor de posición periódico rápido para seguir la barra y reaccionar a cambios sin demora
        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _positionTimer.Tick += (s, e) => PositionWidget();
        _positionTimer.Start();
    }

    private void ApplySettings()
    {
        if (!AppSettings.Current.EnableTaskbarWidget)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        // El widget debe permanecer siempre visible mientras esté habilitado.
        Visibility = Visibility.Visible;

        double targetWidth = AppSettings.Current.WidgetWidth;
        if (Math.Abs(Width - targetWidth) > 0.5)
        {
            Width = targetWidth;
        }

        // Si el ancho es <= 140 (modo mini), ocultar la columna de texto para que quepa perfectamente
        if (targetWidth <= 140)
        {
            ColText.Width = new GridLength(0);
        }
        else
        {
            ColText.Width = new GridLength(1, GridUnitType.Star);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        try
        {
            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;

            // Make it a toolwindow (doesn't show in Alt-Tab) and no-activate
            int exStyle = (int)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)exStyle);

            // Escuchar cambios de ventana activa y clic/captura (p. ej. al tocar la barra de tareas)
            // para asegurar que la barra de tareas nunca tape el widget ni un instante
            _winEventProc = OnWinEvent;
            _fgWinEventHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

            _captureWinEventHook = SetWinEventHook(
                EVENT_SYSTEM_CAPTURESTART,
                EVENT_SYSTEM_CAPTURESTART,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

            PositionWidget();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TaskbarWidget] OnSourceInitialized error: {ex.Message}");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _positionTimer.Stop();
        if (_fgWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_fgWinEventHook);
            _fgWinEventHook = IntPtr.Zero;
        }
        if (_captureWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_captureWinEventHook);
            _captureWinEventHook = IntPtr.Zero;
        }
        base.OnClosed(e);
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!AppSettings.Current.EnableTaskbarWidget || Visibility != Visibility.Visible)
        {
            return;
        }

        // Si el evento proviene de la barra de tareas o el shell, reafirmar inmediatamente Z-order sobre la barra
        EnsureWidgetAlwaysOnTop(hwnd);
    }

    private void EnsureWidgetAlwaysOnTop(IntPtr foregroundHwnd = default)
    {
        try
        {
            IntPtr widgetHwnd = new WindowInteropHelper(this).Handle;
            if (widgetHwnd == IntPtr.Zero) return;

            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
            bool taskbarCoversWidget = hTaskbar != IntPtr.Zero && IsWindowAboveInZOrder(hTaskbar, widgetHwnd);

            bool foregroundCoversWidget = false;
            if (foregroundHwnd != IntPtr.Zero && foregroundHwnd != widgetHwnd && foregroundHwnd != hTaskbar)
            {
                GetWindowThreadProcessId(foregroundHwnd, out uint foregroundPid);
                foregroundCoversWidget = foregroundPid != (uint)Environment.ProcessId &&
                                         IsWindowAboveInZOrder(foregroundHwnd, widgetHwnd);
            }

            if (taskbarCoversWidget || foregroundCoversWidget)
            {
                SetWindowPos(widgetHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    /// <summary>
    /// Devuelve true si <paramref name="candidateAbove"/> se encuentra por encima (delante)
    /// de <paramref name="referenceBelow"/> en el Z-order de Windows.
    /// </summary>
    private static bool IsWindowAboveInZOrder(IntPtr candidateAbove, IntPtr referenceBelow)
    {
        if (candidateAbove == IntPtr.Zero || referenceBelow == IntPtr.Zero || candidateAbove == referenceBelow)
        {
            return false;
        }

        IntPtr curr = GetWindow(referenceBelow, GW_HWNDPREV);
        int safety = 0;
        while (curr != IntPtr.Zero && safety < 500)
        {
            if (curr == candidateAbove)
            {
                return true;
            }
            curr = GetWindow(curr, GW_HWNDPREV);
            safety++;
        }

        return false;
    }

    public void PositionWidget()
    {
        if (!AppSettings.Current.EnableTaskbarWidget)
        {
            if (Visibility != Visibility.Collapsed)
            {
                Visibility = Visibility.Collapsed;
            }
            return;
        }

        try
        {
            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;

            // Nunca ocultar el widget por pantalla completa ni porque la barra de tareas
            // esté retraída: si está habilitado, debe verse siempre y quedar fijo.
            bool wasCollapsed = (Visibility != Visibility.Visible);
            if (wasCollapsed)
            {
                Visibility = Visibility.Visible;
            }

            // Posicionamiento exacto sobre la barra de tareas de Windows 11
            var workArea = SystemParameters.WorkArea;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            double taskbarHeight = screenHeight - workArea.Height;
            double widgetHeight = 34;

            var dpi = VisualTreeHelper.GetDpi(this);
            double dpiScaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double dpiScaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double targetLeft = AppSettings.Current.WidgetLeftOffset;
            double targetTop = screenHeight - 48 + ((48 - widgetHeight) / 2.0);

            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);

            if (taskbarHeight > 10)
            {
                targetTop = workArea.Bottom + ((taskbarHeight - widgetHeight) / 2.0);
            }
            else
            {
                // Con auto-ocultar, seguir la barra solo si está desplegada. Si está
                // retraída, mantener el widget fijo en la franja inferior de la pantalla.
                bool taskbarDeployed = false;
                if (hTaskbar != IntPtr.Zero && GetWindowRect(hTaskbar, out RECT tbRect))
                {
                    double tbTopDip = tbRect.Top / dpiScaleY;
                    double tbBottomDip = tbRect.Bottom / dpiScaleY;
                    double tbHeightDip = tbBottomDip - tbTopDip;
                    if (tbHeightDip >= 30 && tbTopDip < screenHeight - 30 && tbBottomDip <= screenHeight + 1)
                    {
                        targetTop = tbTopDip + ((tbHeightDip - widgetHeight) / 2.0);
                        taskbarDeployed = true;
                    }
                }

                if (!taskbarDeployed)
                {
                    targetTop = screenHeight - 48 + ((48 - widgetHeight) / 2.0);
                }
            }

            // Alinear a píxeles físicos reales según el DPI para evitar oscilaciones por redondeo de Win32
            targetLeft = Math.Round(targetLeft * dpiScaleX) / dpiScaleX;
            targetTop = Math.Round(targetTop * dpiScaleY) / dpiScaleY;

            bool posChanged = false;
            if (Math.Abs(Left - targetLeft) > 0.5)
            {
                Left = targetLeft;
                posChanged = true;
            }
            if (Math.Abs(Top - targetTop) > 0.5)
            {
                Top = targetTop;
                posChanged = true;
            }

            if (hwnd != IntPtr.Zero)
            {
                if (wasCollapsed)
                {
                    // Al des-colapsar, mostrar explícitamente y colocar topmost
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
                else if (posChanged)
                {
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                else
                {
                    // Si la barra de tareas u otra ventana (incluida una en pantalla
                    // completa) se puso por delante, volver arriba sin mostrar/ocultar.
                    EnsureWidgetAlwaysOnTop(GetForegroundWindow());
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TaskbarWidget] Position error: {ex.Message}");
        }
    }



    private void MediaManager_SessionsUpdated(IReadOnlyList<MediaSessionItem> sessions, MediaSessionItem? selected)

    {

        Dispatcher.Invoke(() =>

        {

            UpdateUI(selected);

        });

    }



    private void UpdateUI(MediaSessionItem? session)

    {

        if (session == null || string.IsNullOrWhiteSpace(session.Title) || session.Title == "Sin reproducción")

        {

            TxtTitle.Text = "Sin reproducción";

            TxtArtist.Text = "Ninguna fuente activa";

            ArtBrush.ImageSource = null;

            PathPlayPause.Data = PlayGeometry;

            VbPlayPause.Margin = new Thickness(1.5, 0, 0, 0);

            return;

        }



        TxtTitle.Text = session.Title;

        TxtArtist.Text = string.IsNullOrWhiteSpace(session.Artist) ? session.DisplayName : session.Artist;



        // Thumbnail

        if (session.Thumbnail != null)

        {

            ArtBrush.ImageSource = session.Thumbnail;

        }

        else

        {

            ArtBrush.ImageSource = IconHelper.CreateDefaultAlbumArt(26);

        }



        // Play/Pause State

        if (session.IsPlaying)

        {

            PathPlayPause.Data = PauseGeometry;

            VbPlayPause.Margin = new Thickness(0);

        }

        else

        {

            PathPlayPause.Data = PlayGeometry;

            VbPlayPause.Margin = new Thickness(1.5, 0, 0, 0);

        }

    }



    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)

    {

        e.Handled = true;

        _openFlyoutAction?.Invoke(Left);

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



    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)

    {

        MainBorder.Background = HoverBg;

        MainBorder.BorderBrush = HoverBorder;

    }



    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)

    {

        MainBorder.Background = NormalBg;

        MainBorder.BorderBrush = NormalBorder;

    }



    private int _wheelDeltaAccumulator = 0;

    private int _volumeDeltaAccumulator = 0;



    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;

        // Si el cursor está sobre la portada (para añadir a Spotify), el scroll no debe hacer nada
        if (ArtGrid.IsMouseOver || BtnWidgetHeart.IsMouseOver)
        {
            return;
        }

        // Si el cursor está sobre los controles de reproducción, ajustar el volumen
        if (ControlsPanel.IsMouseOver)
        {
            _volumeDeltaAccumulator += e.Delta;

            if (_volumeDeltaAccumulator >= 120)
            {
                _volumeDeltaAccumulator = 0;
                TrayMouseWheelHook.AdjustVolume(0xAF); // VK_VOLUME_UP
                VolumeAdjusted?.Invoke(Left);
            }
            else if (_volumeDeltaAccumulator <= -120)
            {
                _volumeDeltaAccumulator = 0;
                TrayMouseWheelHook.AdjustVolume(0xAE); // VK_VOLUME_DOWN
                VolumeAdjusted?.Invoke(Left);
            }
            return;
        }

        // Fuera de los botones de reproducción y portada, scroll intercambia fuentes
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



    private void ArtGrid_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)

    {

        if (_hasSpotifyMatch)

        {

            BtnWidgetHeart.Visibility = Visibility.Visible;

        }

    }



    private void ArtGrid_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)

    {

        BtnWidgetHeart.Visibility = Visibility.Collapsed;

    }



    private void UpdateSpotifyHeartWidget(bool hasMatch, bool isLiked)

    {

        _hasSpotifyMatch = hasMatch;

        _isSpotifyLiked = isLiked;

        var curSession = _mediaManager.GetCurrentSelectedSession();
        if (curSession?.Thumbnail != null && ArtBrush.ImageSource != curSession.Thumbnail)
        {
            ArtBrush.ImageSource = curSession.Thumbnail;
        }



        if (isLiked)

        {

            WidgetHeartPath.Fill = SpotifyGreenBrush;

            WidgetHeartPath.Stroke = SpotifyGreenBrush;

            WidgetHeartPath.StrokeThickness = 1.0;

            BtnWidgetHeart.ToolTip = "En tus canciones favoritas de Spotify (clic para quitar)";

        }

        else

        {

            WidgetHeartPath.Fill = System.Windows.Media.Brushes.Transparent;

            WidgetHeartPath.Stroke = HeartOutlineBrush;

            WidgetHeartPath.StrokeThickness = 1.8;

            BtnWidgetHeart.ToolTip = "Guardar en favoritos de Spotify";

        }



        if (!_hasSpotifyMatch || !ArtGrid.IsMouseOver)

        {

            BtnWidgetHeart.Visibility = Visibility.Collapsed;

        }

        else

        {

            BtnWidgetHeart.Visibility = Visibility.Visible;

        }

    }



    private void BtnWidgetHeart_Click(object sender, RoutedEventArgs e)

    {

        e.Handled = true;

        _flyoutWindow?.ToggleSpotifyLiked();

    }

}

