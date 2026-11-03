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

    private int _topmostCycle = 0;



    // Filtro anti-parpadeo (debounce e histéresis) para cambios de estado

    private int _fsDebounceCounter = 0;

    private bool _isFsStable = false;

    private int _tbHiddenDebounceCounter = 0;

    private bool _isTbHiddenStable = false;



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

    private const uint WS_CAPTION = 0x00C00000;

    private const uint GA_ROOT = 2;



    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    private const uint SWP_NOMOVE = 0x0002;

    private const uint SWP_NOSIZE = 0x0001;

    private const uint SWP_NOACTIVATE = 0x0010;

    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;



    [DllImport("user32.dll", SetLastError = true)]

    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);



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



    [DllImport("user32.dll")]

    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);



    [DllImport("user32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);



    public TaskbarWidgetWindow(MediaManager mediaManager, Action<double> openFlyoutAction, FlyoutWindow? flyoutWindow = null)

    {

        InitializeComponent();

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



        // Monitor de posición periódico para seguir la barra y reaccionar a cambios

        _positionTimer = new DispatcherTimer

        {

            Interval = TimeSpan.FromMilliseconds(250)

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

        Width = targetWidth;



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



            PositionWidget();

        }

        catch (Exception ex)

        {

            System.Diagnostics.Debug.WriteLine($"[TaskbarWidget] OnSourceInitialized error: {ex.Message}");

        }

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

            try

            {

                using var proc = System.Diagnostics.Process.GetProcessById((int)fgPid);

                string procName = proc.ProcessName;

                if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||

                    procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||

                    procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||

                    procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||

                    procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||

                    procName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))

                {

                    return false;

                }

            }

            catch { }



            if (IsIconic(rootWnd) || !IsWindowVisible(rootWnd))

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

                className == "Shell_InputSwitchTopLevel")

            {

                return false;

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



            // Si existe la barra de tareas, verificar si la ventana activa realmente la cubre

            if (hTaskbar != IntPtr.Zero && GetWindowRect(hTaskbar, out RECT tbRect))

            {

                if (winRect.Bottom < tbRect.Bottom - 5)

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

                _fsDebounceCounter = Math.Min(3, _fsDebounceCounter + 1);

                if (_fsDebounceCounter >= 2)

                {

                    _isFsStable = true;

                }

            }

            else

            {

                _fsDebounceCounter = Math.Max(0, _fsDebounceCounter - 1);

                if (_fsDebounceCounter == 0)

                {

                    _isFsStable = false;

                }

            }



            bool isTbHiddenRaw = IsTaskbarHidden(hwnd);

            if (isTbHiddenRaw)

            {

                _tbHiddenDebounceCounter = Math.Min(3, _tbHiddenDebounceCounter + 1);

                if (_tbHiddenDebounceCounter >= 2)

                {

                    _isTbHiddenStable = true;

                }

            }

            else

            {

                _tbHiddenDebounceCounter = Math.Max(0, _tbHiddenDebounceCounter - 1);

                if (_tbHiddenDebounceCounter == 0)

                {

                    _isTbHiddenStable = false;

                }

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



            double targetLeft = AppSettings.Current.WidgetLeftOffset;

            double targetTop;



            if (taskbarHeight > 10)

            {

                targetTop = workArea.Bottom + ((taskbarHeight - widgetHeight) / 2.0);

            }

            else

            {

                // Barra de tareas con auto-ocultar que está visible/desplegada actualmente

                IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);

                if (hTaskbar != IntPtr.Zero && GetWindowRect(hTaskbar, out RECT tbRect))

                {

                    var dpi = VisualTreeHelper.GetDpi(this);

                    double dpiScaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                    double tbTopDip = tbRect.Top / dpiScaleY;

                    double tbHeightDip = (tbRect.Bottom - tbRect.Top) / dpiScaleY;

                    targetTop = tbTopDip + ((tbHeightDip - widgetHeight) / 2.0);

                }

                else

                {

                    targetTop = screenHeight - 48 + ((48 - widgetHeight) / 2.0);

                }

            }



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



            _topmostCycle = (_topmostCycle + 1) % 10;

            if (hwnd != IntPtr.Zero)

            {

                if (wasCollapsed)

                {

                    // Al des-colapsar, mostrar explícitamente y colocar topmost

                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

                }

                else if (posChanged || _topmostCycle == 0)

                {

                    // Si ya está visible, reafirmar Z-order SIN SWP_SHOWWINDOW para evitar parpadeos de composición en DWM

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



        // Si el cursor está sobre los controles de reproducción, ajustar el volumen

        if (ControlsPanel.IsMouseOver)

        {

            _volumeDeltaAccumulator += e.Delta;



            if (_volumeDeltaAccumulator >= 120)

            {

                _volumeDeltaAccumulator = 0;

                TrayMouseWheelHook.AdjustVolume(0xAF); // VK_VOLUME_UP

            }

            else if (_volumeDeltaAccumulator <= -120)

            {

                _volumeDeltaAccumulator = 0;

                TrayMouseWheelHook.AdjustVolume(0xAE); // VK_VOLUME_DOWN

            }

            return;

        }



        // Fuera de los botones de reproducción, scroll intercambia fuentes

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

