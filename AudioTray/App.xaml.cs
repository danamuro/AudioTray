using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace AudioTray;

public partial class App : WpfApplication
{
    private static System.Threading.Mutex? _singleInstanceMutex;
    private static bool _ownsMutex;
    private static EventWaitHandle? _showFlyoutEvent;
    private static RegisteredWaitHandle? _registeredWaitHandle;
    private enum VolumeAdjustSource
    {
        None,
        Tray,
        Widget,
        System
    }

    private DateTime _lastVolumeAdjustTime = DateTime.MinValue;
    private VolumeAdjustSource _lastVolumeAdjustSource = VolumeAdjustSource.None;
    private Forms.NotifyIcon? _notifyIcon;
    private MediaManager? _mediaManager;
    private FlyoutWindow? _flyoutWindow;
    private TaskbarWidgetWindow? _taskbarWidgetWindow;
    private TrayMouseWheelHook? _mouseWheelHook;
    private SystemVolumeMonitor? _volumeMonitor;
    private CancellationTokenSource? _singleClickCts;
    private CancellationTokenSource? _hoverCts;
    private IconHelper.POINT _hoverAnchorPos;
    private const int HoverDelayMs = 450;

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        string logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_init.log");
        DispatcherUnhandledException += (s, e) =>
        {
            try { File.AppendAllText(logFile, $"[{DateTime.Now:HH:mm:ss.fff}] DispatcherUnhandledException: {e.Exception}\n"); } catch { }
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            try { File.AppendAllText(logFile, $"[{DateTime.Now:HH:mm:ss.fff}] AppDomain UnhandledException: {e.ExceptionObject}\n"); } catch { }
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        string logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_init.log");
        // Enforce single instance
        _singleInstanceMutex = new System.Threading.Mutex(true, "AudioTray_SingleInstance_Mutex", out bool createdNew);
        _ownsMutex = createdNew;
        try { File.AppendAllText(logFile, $"[{DateTime.Now:HH:mm:ss.fff}] OnStartup called, createdNew={createdNew}\n"); } catch { }
        if (!createdNew)
        {
            try { File.AppendAllText(logFile, $"[{DateTime.Now:HH:mm:ss.fff}] Another instance detected, signalling flyout to open.\n"); } catch { }
            try
            {
                using var signalEvent = EventWaitHandle.OpenExisting("AudioTray_ShowFlyout_Event");
                signalEvent.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        // Each Windows user/profile needs its own startup entry. Register this clone's actual executable path.
        StartupRegistration.EnsureRegistered();

        try
        {
            _showFlyoutEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "AudioTray_ShowFlyout_Event");
            _registeredWaitHandle = ThreadPool.RegisterWaitForSingleObject(_showFlyoutEvent, (state, timedOut) =>
            {
                Dispatcher.Invoke(() =>
                {
                    _flyoutWindow?.ShowFlyout();
                });
            }, null, -1, false);
        }
        catch { }

        base.OnStartup(e);

        _mediaManager = new MediaManager();
        _flyoutWindow = new FlyoutWindow(_mediaManager);

        // Configure Tray Icon
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = IconHelper.CreateUniversalMediaIcon(32),
            Text = TruncateTooltip("AudioTray (Hover/Clic: Abrir | 2x Clic: Sig | Scroll: Vol)"),
            Visible = true
        };

        _notifyIcon.MouseMove += NotifyIcon_MouseMove;
        _notifyIcon.MouseClick += NotifyIcon_MouseClick;
        _notifyIcon.MouseDoubleClick += NotifyIcon_MouseDoubleClick;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;

        // Start low-level mouse wheel hook for tray volume control (strictly over this tray icon)
        try
        {
            _mouseWheelHook = new TrayMouseWheelHook(_notifyIcon);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[App] Hook error: {ex.Message}");
        }

        // Start system volume monitor (shows flyout on volume changes from keys, sliders, knobs, etc.)
        try
        {
            _volumeMonitor = new SystemVolumeMonitor();
            _volumeMonitor.VolumeChanged += () =>
            {
                Dispatcher.Invoke(() =>
                {
                    if (!AppSettings.Current.ShowFlyoutOnVolumeChange) return;

                    // Si el volumen se acaba de ajustar desde el Tray o desde el Widget mediante la rueda del ratón,
                    // no interferir con la posición dinámica ya establecida
                    if ((DateTime.UtcNow - _lastVolumeAdjustTime).TotalMilliseconds < 600)
                    {
                        return;
                    }

                    // Ajuste de volumen externo/sistema (teclas del teclado, control deslizante de Windows, etc.)
                    // 1. Si el reproductor flotante ya está visible, conservarlo en su posición actual y refrescar temporizador
                    if (_flyoutWindow != null && _flyoutWindow.IsVisible)
                    {
                        _flyoutWindow.KeepFlyoutOpenForVolume(AppSettings.Current.VolumeFlyoutDurationMs);
                        return;
                    }

                    // 2. Si no está visible, determinar la posición dinámica según el cursor del ratón
                    if (IconHelper.GetCursorPos(out var cursorPos))
                    {
                        if (_taskbarWidgetWindow != null && _taskbarWidgetWindow.IsVisible)
                        {
                            // Cursor sobre el widget
                            if (_taskbarWidgetWindow.IsMouseOver ||
                                (cursorPos.X >= _taskbarWidgetWindow.Left &&
                                 cursorPos.X <= _taskbarWidgetWindow.Left + _taskbarWidgetWindow.ActualWidth &&
                                 cursorPos.Y >= _taskbarWidgetWindow.Top &&
                                 cursorPos.Y <= _taskbarWidgetWindow.Top + _taskbarWidgetWindow.ActualHeight))
                            {
                                _flyoutWindow?.ShowFlyoutForVolumeAtLeft(_taskbarWidgetWindow.Left, AppSettings.Current.VolumeFlyoutDurationMs);
                                return;
                            }

                            // Cursor sobre el área de la bandeja del sistema (esquina inferior derecha)
                            if (TrayMouseWheelHook.IsCursorOverTray(cursorPos.X, cursorPos.Y))
                            {
                                _flyoutWindow?.ShowFlyoutForVolumeAtTray(AppSettings.Current.VolumeFlyoutDurationMs);
                                return;
                            }

                            // Cursor en la mitad izquierda de la pantalla
                            var workingArea = SystemParameters.WorkArea;
                            if (cursorPos.X < (workingArea.Left + workingArea.Width / 2))
                            {
                                _flyoutWindow?.ShowFlyoutForVolumeAtLeft(_taskbarWidgetWindow.Left, AppSettings.Current.VolumeFlyoutDurationMs);
                                return;
                            }
                        }
                    }

                    // Si la última interacción de volumen fue en el widget y está activo
                    if (_lastVolumeAdjustSource == VolumeAdjustSource.Widget && _taskbarWidgetWindow != null && _taskbarWidgetWindow.IsVisible)
                    {
                        _flyoutWindow?.ShowFlyoutForVolumeAtLeft(_taskbarWidgetWindow.Left, AppSettings.Current.VolumeFlyoutDurationMs);
                        return;
                    }

                    // Por defecto en la bandeja (esquina inferior derecha)
                    _flyoutWindow?.ShowFlyoutForVolumeAtTray(AppSettings.Current.VolumeFlyoutDurationMs);
                });
            };

            if (_mouseWheelHook != null)
            {
                _mouseWheelHook.VolumeAdjusted += () =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        _lastVolumeAdjustTime = DateTime.UtcNow;
                        _lastVolumeAdjustSource = VolumeAdjustSource.Tray;
                        if (!AppSettings.Current.ShowFlyoutOnVolumeChange) return;

                        _flyoutWindow?.ShowFlyoutForVolumeAtTray(AppSettings.Current.VolumeFlyoutDurationMs);
                    });
                };
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[App] Volume monitor error: {ex.Message}");
        }

        _mediaManager.SessionsUpdated += (sessions, selected) =>
        {
            Dispatcher.Invoke(() =>
            {
                if (_notifyIcon == null) return;

                string tooltipText;
                if (selected != null && !string.IsNullOrWhiteSpace(selected.Title) && selected.Title != "Sin reproducción")
                {
                    string icon = selected.IsPlaying ? "▶" : "⏸";
                    string app = !string.IsNullOrWhiteSpace(selected.DisplayName) ? selected.DisplayName.Trim() : "Audio";
                    string title = selected.Title.Trim();
                    string artist = (string.IsNullOrWhiteSpace(selected.Artist) || selected.Artist == "Ninguna fuente activa") ? string.Empty : selected.Artist.Trim();

                    if (!string.IsNullOrEmpty(artist))
                    {
                        tooltipText = $"{icon} {app}\n{title}\n{artist}";
                    }
                    else
                    {
                        tooltipText = $"{icon} {app}\n{title}";
                    }
                }
                else
                {
                    tooltipText = "AudioTray (Hover/Clic: Abrir | Clic Der: Play/Pausa | 2x Clic: Sig)";
                }

                _notifyIcon.Text = TruncateTooltip(tooltipText);
            });
        };

        _ = _mediaManager.InitializeAsync();

        // Always-visible taskbar media widget at bottom-left
        try
        {
            string initLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_init.log");
            try { File.AppendAllText(initLog, "Initializing TaskbarWidgetWindow...\n"); } catch { }
            _taskbarWidgetWindow = new TaskbarWidgetWindow(_mediaManager, (widgetLeft) =>
            {
                Dispatcher.Invoke(() =>
                {
                    _flyoutWindow?.ToggleFlyoutAtLeft(widgetLeft);
                });
            }, _flyoutWindow);

            _taskbarWidgetWindow.VolumeAdjusted += (widgetLeft) =>
            {
                Dispatcher.Invoke(() =>
                {
                    _lastVolumeAdjustTime = DateTime.UtcNow;
                    _lastVolumeAdjustSource = VolumeAdjustSource.Widget;
                    if (!AppSettings.Current.ShowFlyoutOnVolumeChange) return;

                    _flyoutWindow?.ShowFlyoutForVolumeAtLeft(widgetLeft, AppSettings.Current.VolumeFlyoutDurationMs);
                });
            };

            _taskbarWidgetWindow.Show();
            try { File.AppendAllText(initLog, $"TaskbarWidgetWindow shown! Left={_taskbarWidgetWindow.Left}, Top={_taskbarWidgetWindow.Top}, IsLoaded={_taskbarWidgetWindow.IsLoaded}\n"); } catch { }
        }
        catch (Exception ex)
        {
            string initLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_init.log");
            try { File.AppendAllText(initLog, $"[App] TaskbarWidgetWindow error: {ex}\n"); } catch { }
        }
    }

    private static string TruncateTooltip(string text)
    {
        if (text.Length > 120)
        {
            return text.Substring(0, 117) + "...";
        }
        return text;
    }

    private void NotifyIcon_MouseMove(object? sender, Forms.MouseEventArgs e)
    {
        if (IconHelper.GetCursorPos(out var currentPos))
        {
            _mouseWheelHook?.OnNotifyIconMouseMove(currentPos.X, currentPos.Y);
        }

        if (!AppSettings.Current.OpenFlyoutOnHover)
        {
            return;
        }

        if (_flyoutWindow == null || _flyoutWindow.IsVisible)
        {
            return;
        }

        // Avoid immediate reopening right after closing
        if ((DateTime.UtcNow - _flyoutWindow.LastHideTime).TotalMilliseconds < 450)
        {
            return;
        }

        if (!IconHelper.GetCursorPos(out currentPos))
        {
            return;
        }

        // If hover verification is already running and cursor barely moved (jitter tolerance <= 4px),
        // let the timer keep ticking instead of resetting it continuously.
        if (_hoverCts != null && !_hoverCts.IsCancellationRequested)
        {
            int jitterX = Math.Abs(currentPos.X - _hoverAnchorPos.X);
            int jitterY = Math.Abs(currentPos.Y - _hoverAnchorPos.Y);
            if (jitterX <= 4 && jitterY <= 4)
            {
                return;
            }
        }

        // Start intentional hover countdown with delay to avoid accidental triggers when passing mouse
        _hoverCts?.Cancel();
        _hoverCts = new CancellationTokenSource();
        _hoverAnchorPos = currentPos;
        var token = _hoverCts.Token;

        Task.Delay(HoverDelayMs, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;

            Dispatcher.Invoke(() =>
            {
                if (_flyoutWindow == null || _flyoutWindow.IsVisible) return;

                if ((DateTime.UtcNow - _flyoutWindow.LastHideTime).TotalMilliseconds < 450) return;

                // 1. Get current cursor position when delay finishes
                if (!IconHelper.GetCursorPos(out var checkPos)) return;

                // 2. Ensure cursor is still over the tray area
                if (!TrayMouseWheelHook.IsCursorOverTray(checkPos.X, checkPos.Y)) return;

                // 3. Confirm cursor is still over this tray icon (within ~24px tolerance)
                int deltaX = Math.Abs(checkPos.X - _hoverAnchorPos.X);
                int deltaY = Math.Abs(checkPos.Y - _hoverAnchorPos.Y);
                if (deltaX > 24 || deltaY > 24) return;

                _flyoutWindow.ShowFlyout();
            });
        }, TaskScheduler.Default);
    }

    private void NotifyIcon_MouseClick(object? sender, Forms.MouseEventArgs e)
    {
        _hoverCts?.Cancel();

        if (e.Button == Forms.MouseButtons.Right)
        {
            // Clic derecho: Reproducir / Pausar inmediatamente la fuente activa
            _singleClickCts?.Cancel();
            if (_mediaManager != null)
            {
                _ = _mediaManager.TogglePlayPauseAsync();
            }
        }
        else if (e.Button == Forms.MouseButtons.Middle)
        {
            // Clic medio: Siguiente canción
            _singleClickCts?.Cancel();
            if (_mediaManager != null)
            {
                _ = _mediaManager.SkipNextAsync();
            }
        }
        else if (e.Button == Forms.MouseButtons.Left)
        {
            if (e.Clicks > 1) return;

            // Wait briefly to differentiate Single Click from Double Click
            _singleClickCts?.Cancel();
            _singleClickCts = new CancellationTokenSource();
            var token = _singleClickCts.Token;

            int doubleClickTime = Forms.SystemInformation.DoubleClickTime;
            int delayMs = Math.Clamp(doubleClickTime - 60, 180, 220);

            Task.Delay(delayMs, token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;

                Dispatcher.Invoke(() =>
                {
                    _flyoutWindow?.ToggleFlyout();
                });
            }, TaskScheduler.Default);
        }
    }

    private async void NotifyIcon_MouseDoubleClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            // Doble clic izquierdo: Siguiente canción
            _singleClickCts?.Cancel();
            _hoverCts?.Cancel();
            if (_mediaManager != null)
            {
                await _mediaManager.SkipNextAsync();
            }
        }
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General || e.Category == Microsoft.Win32.UserPreferenceCategory.Color)
        {
            Dispatcher.Invoke(() =>
            {
                if (_notifyIcon != null)
                {
                    _notifyIcon.Icon = IconHelper.CreateUniversalMediaIcon(32);
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { SpotifyService.Instance.FlushPersistentCache(); } catch { }
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        string logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_init.log");
        try { File.AppendAllText(logFile, $"[{DateTime.Now:HH:mm:ss.fff}] OnExit called! ExitCode={e.ApplicationExitCode}\nStack:\n{Environment.StackTrace}\n"); } catch { }
        _hoverCts?.Cancel();
        _hoverCts?.Dispose();
        _singleClickCts?.Cancel();
        _singleClickCts?.Dispose();

        if (_mouseWheelHook != null)
        {
            _mouseWheelHook.Dispose();
            _mouseWheelHook = null;
        }

        if (_volumeMonitor != null)
        {
            _volumeMonitor.Dispose();
            _volumeMonitor = null;
        }

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        if (_taskbarWidgetWindow != null)
        {
            _taskbarWidgetWindow.Close();
            _taskbarWidgetWindow = null;
        }

        _registeredWaitHandle?.Unregister(null);
        _registeredWaitHandle = null;
        _showFlyoutEvent?.Dispose();
        _showFlyoutEvent = null;

        if (_ownsMutex && _singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        base.OnExit(e);
    }
}
