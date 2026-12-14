using System;

using System.IO;

using System.Linq;

using System.Runtime.InteropServices;

using System.Text;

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

    // Filtro anti-parpadeo (debounce e histéresis) para cambios de estado
    private int _fsDebounceCounter = 0;
    private bool _isFsStable = false;
    private int _tbHiddenDebounceCounter = 0;
    private bool _isTbHiddenStable = false;

    // Caché ligera de PID para no abrir handles de proceso en cada tick del timer
    private uint _lastCheckedPid = 0;
    private bool _lastPidIsSystemShell = false;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // Win32 constants and functions to make the window not take focus and integrate cleanly
    private const int GWL_EXSTYLE = -20;
    private const int GWL_STYLE = -16;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_CAPTION = 0x00C00000;
    private const uint GA_ROOT = 2;
    private const uint GW_HWNDPREV = 3;

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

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

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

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
            _fsDebounceCounter = 0;
            _isFsStable = false;
            _tbHiddenDebounceCounter = 0;
            _isTbHiddenStable = false;
            return;
        }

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
        EnsureWidgetAboveTaskbarImmediate();
    }

    private void EnsureWidgetAboveTaskbarImmediate()
    {
        try
        {
            IntPtr widgetHwnd = new WindowInteropHelper(this).Handle;
            if (widgetHwnd == IntPtr.Zero) return;

            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
            if (hTaskbar != IntPtr.Zero && IsWindowAboveInZOrder(hTaskbar, widgetHwnd))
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

    private bool IsSystemShellProcess(uint pid)
    {
        if (pid == _lastCheckedPid)
        {
            return _lastPidIsSystemShell;
        }

        bool isShell = false;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            string procName = proc.ProcessName;
            isShell = procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("Widgets", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("LockApp", StringComparison.OrdinalIgnoreCase);
        }
        catch { }

        _lastCheckedPid = pid;
        _lastPidIsSystemShell = isShell;
        return isShell;
    }

    private bool IsForegroundWindowFullscreen(IntPtr widgetHwnd)
    {
        try
        {
            IntPtr fgWnd = GetForegroundWindow();
            if (fgWnd == IntPtr.Zero || fgWnd == widgetHwnd)
            {
                return false;
            }

            // Obtener siempre la ventana raíz del proceso para no evaluar popups, menús contextuales o controles hijos
            IntPtr rootWnd = GetAncestor(fgWnd, GA_ROOT);
            if (rootWnd == IntPtr.Zero)
            {
                rootWnd = fgWnd;
            }

            if (rootWnd == widgetHwnd)
            {
                return false;
            }

            // Excluir ventanas de nuestra propia aplicación (Flyout, Settings, etc.)
            GetWindowThreadProcessId(rootWnd, out uint fgPid);
            if (fgPid == 0 || fgPid == (uint)Environment.ProcessId)
            {
                return false;
            }

            // Excluir procesos del sistema y del shell de Windows (nunca son juegos/videos que tapen la barra)
            if (IsSystemShellProcess(fgPid))
            {
                return false;
            }

            if (IsIconic(rootWnd) || !IsWindowVisible(rootWnd))
            {
                return false;
            }

            // Excluir ventanas ocultas por DWM (p. ej. UWP suspendidas o en otro escritorio virtual)
            if (DwmGetWindowAttribute(rootWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return false;
            }

            // Excluir overlays transparentes a clics
            int exStyle = (int)GetWindowLongPtr(rootWnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TRANSPARENT) != 0)
            {
                return false;
            }

            // Excluir el shell del sistema (escritorio, barras de tareas y flyouts modernos de Windows 11)
            var sb = new StringBuilder(256);
            GetClassName(rootWnd, sb, sb.Capacity);
            string className = sb.ToString();
            if (className == "Progman" || className == "WorkerW" ||
                className == "Shell_TrayWnd" || className == "Shell_SecondaryTrayWnd" ||
                className == "MultitaskingViewFrame" || className == "Windows.UI.Core.CoreWindow" ||
                className == "XamlExplorerHostIslandWindow" || className == "Shell_LightDismissOverlay" ||
                className == "Shell_InputSwitchTopLevel" || className == "ApplicationFrameWindow")
            {
                // Nota: ApplicationFrameWindow solo es pantalla completa si realmente cubre y está sobre la barra
                if (className != "ApplicationFrameWindow")
                {
                    return false;
                }
            }

            // Si la ventana está maximizada y tiene barra de título estándar, respeta el área de trabajo y NO oculta la barra
            int style = (int)GetWindowLongPtr(rootWnd, GWL_STYLE);
            if (IsZoomed(rootWnd) && (style & (int)WS_CAPTION) == (int)WS_CAPTION)
            {
                return false;
            }

            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
            IntPtr targetMonitor = MonitorFromWindow(hTaskbar != IntPtr.Zero ? hTaskbar : (widgetHwnd != IntPtr.Zero ? widgetHwnd : rootWnd), MONITOR_DEFAULTTONEAREST);
            IntPtr fgMonitor = MonitorFromWindow(rootWnd, MONITOR_DEFAULTTONEAREST);

            // Si la ventana activa está en otro monitor, la barra de tareas de este monitor sigue visible
            if (targetMonitor != fgMonitor)
            {
                return false;
            }

            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(targetMonitor, ref mi))
            {
                return false;
            }

            // Obtener dimensiones reales visibles (sin bordes invisibles de DWM si es posible)
            RECT winRect;
            if (DwmGetWindowAttribute(rootWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out winRect, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(rootWnd, out winRect))
                {
                    return false;
                }
            }

            // Una ventana en pantalla completa cubre o supera el monitor (con pequeña tolerancia de 5px)
            bool coversMonitor = winRect.Left <= mi.rcMonitor.Left + 5 &&
                                 winRect.Top <= mi.rcMonitor.Top + 5 &&
                                 winRect.Right >= mi.rcMonitor.Right - 5 &&
                                 winRect.Bottom >= mi.rcMonitor.Bottom - 5;

            if (!coversMonitor)
            {
                return false;
            }

            // CRÍTICO: En Windows, una aplicación en pantalla completa oculta la barra de tareas
            // colocándose POR ENCIMA de Shell_TrayWnd en el Z-order.
            // Si Shell_TrayWnd sigue por encima de la ventana activa, la barra de tareas está visible en pantalla
            // y el widget NO debe ocultarse.
            if (hTaskbar != IntPtr.Zero && IsWindowVisible(hTaskbar))
            {
                if (GetWindowRect(hTaskbar, out RECT tbRect) && winRect.Bottom < tbRect.Bottom - 5)
                {
                    return false;
                }

                bool isAboveTaskbar = IsWindowAboveInZOrder(rootWnd, hTaskbar) ||
                                      (fgWnd != rootWnd && IsWindowAboveInZOrder(fgWnd, hTaskbar));
                if (!isAboveTaskbar)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool IsTaskbarHidden(IntPtr widgetHwnd)
    {
        try
        {
            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
            if (hTaskbar == IntPtr.Zero) return false;

            if (!IsWindowVisible(hTaskbar)) return true;

            if (GetWindowRect(hTaskbar, out RECT tbRect))
            {
                IntPtr hMonitor = MonitorFromWindow(hTaskbar != IntPtr.Zero ? hTaskbar : (widgetHwnd != IntPtr.Zero ? widgetHwnd : IntPtr.Zero), MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    // Si la barra de tareas NO tiene auto-ocultar (reserva espacio en rcWork), nunca está retraída
                    if (mi.rcMonitor.Bottom - mi.rcWork.Bottom > 10)
                    {
                        return false;
                    }

                    // Si la barra está configurada para ocultarse automáticamente y está retraída:
                    if (tbRect.Top >= mi.rcMonitor.Bottom - 4)
                    {
                        return true;
                    }
                }
            }
        }
        catch { }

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

            bool isFsRaw = IsForegroundWindowFullscreen(hwnd);
            if (isFsRaw)
            {
                _fsDebounceCounter = Math.Min(2, _fsDebounceCounter + 1);
                if (_fsDebounceCounter >= 2)
                {
                    _isFsStable = true;
                }
            }
            else
            {
                // Recuperación inmediata al salir de pantalla completa
                _fsDebounceCounter = 0;
                _isFsStable = false;
            }

            bool isTbHiddenRaw = IsTaskbarHidden(hwnd);
            if (isTbHiddenRaw)
            {
                _tbHiddenDebounceCounter = Math.Min(2, _tbHiddenDebounceCounter + 1);
                if (_tbHiddenDebounceCounter >= 2)
                {
                    _isTbHiddenStable = true;
                }
            }
            else
            {
                // Recuperación inmediata cuando la barra de tareas es visible
                _tbHiddenDebounceCounter = 0;
                _isTbHiddenStable = false;
            }

            // Si hay una aplicación en pantalla completa confirmada o la barra de tareas está oculta, ocultar el widget
            if (_isFsStable || _isTbHiddenStable)
            {
                if (Visibility != Visibility.Collapsed)
                {
                    Visibility = Visibility.Collapsed;
                }
                return;
            }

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
            double targetTop;

            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);

            if (taskbarHeight > 10)
            {
                targetTop = workArea.Bottom + ((taskbarHeight - widgetHeight) / 2.0);
            }
            else
            {
                // Barra de tareas con auto-ocultar que está visible/desplegada actualmente
                if (hTaskbar != IntPtr.Zero && GetWindowRect(hTaskbar, out RECT tbRect))
                {
                    double tbTopDip = tbRect.Top / dpiScaleY;
                    double tbHeightDip = (tbRect.Bottom - tbRect.Top) / dpiScaleY;
                    targetTop = tbTopDip + ((tbHeightDip - widgetHeight) / 2.0);
                }
                else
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
                else if (posChanged || (hTaskbar != IntPtr.Zero && IsWindowAboveInZOrder(hTaskbar, hwnd)))
                {
                    // Solo reafirmar Z-order cuando la barra de tareas se haya puesto por delante del widget
                    // o haya cambiado la posición (sin SWP_SHOWWINDOW ni ciclos innecesarios que causen parpadeo en DWM)
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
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

