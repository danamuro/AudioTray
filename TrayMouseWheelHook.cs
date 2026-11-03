using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Forms = System.Windows.Forms;

namespace AudioTray;

public class TrayMouseWheelHook : IDisposable
{
    public event Action? VolumeAdjusted;

    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const byte VK_VOLUME_MUTE = 0xAD;
    private const byte VK_VOLUME_DOWN = 0xAE;
    private const byte VK_VOLUME_UP = 0xAF;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public bool Contains(int x, int y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    private static readonly FieldInfo? WindowField =
        typeof(Forms.NotifyIcon).GetField("_window", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? typeof(Forms.NotifyIcon).GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo? IdField =
        typeof(Forms.NotifyIcon).GetField("_id", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? typeof(Forms.NotifyIcon).GetField("id", BindingFlags.NonPublic | BindingFlags.Instance);

    private readonly Forms.NotifyIcon? _notifyIcon;
    private readonly LowLevelMouseProc _proc;
    private IntPtr _hookId = IntPtr.Zero;

    private RECT _cachedIconRect;
    private DateTime _lastIconRectTime = DateTime.MinValue;
    private POINT _lastMouseMovePoint;
    private DateTime _lastMouseMoveTime = DateTime.MinValue;

    public TrayMouseWheelHook(Forms.NotifyIcon? notifyIcon = null)
    {
        _notifyIcon = notifyIcon;
        _proc = HookCallback;
        _hookId = SetWindowsHookEx(WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
    }

    public void OnNotifyIconMouseMove(int x, int y)
    {
        _lastMouseMovePoint = new POINT { x = x, y = y };
        _lastMouseMoveTime = DateTime.UtcNow;

        if (TryGetIconRect(out var rect))
        {
            _cachedIconRect = rect;
            _lastIconRectTime = DateTime.UtcNow;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)WM_MOUSEWHEEL)
        {
            var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            int px = hookStruct.pt.x;
            int py = hookStruct.pt.y;

            if (IsCursorOverIcon(px, py))
            {
                short delta = (short)((hookStruct.mouseData >> 16) & 0xFFFF);
                if (delta > 0)
                {
                    // Scroll Up -> Volume Up
                    AdjustVolume(VK_VOLUME_UP);
                    VolumeAdjusted?.Invoke();
                    return (IntPtr)1; // Handled
                }
                else if (delta < 0)
                {
                    // Scroll Down -> Volume Down
                    AdjustVolume(VK_VOLUME_DOWN);
                    VolumeAdjusted?.Invoke();
                    return (IntPtr)1; // Handled
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public bool IsCursorOverIcon(int x, int y)
    {
        // 1. Cursor MUST be physically over a Windows Taskbar/Tray window, not another app
        if (!IsShellTrayWindowAt(x, y))
        {
            return false;
        }

        // 2. If NotifyIcon reference is available, check exact icon rectangle
        if (_notifyIcon != null)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastIconRectTime).TotalMilliseconds > 400 || _cachedIconRect.Right <= _cachedIconRect.Left)
            {
                if (TryGetIconRect(out var rect))
                {
                    _cachedIconRect = rect;
                    _lastIconRectTime = now;
                }
            }

            if (_cachedIconRect.Right > _cachedIconRect.Left && _cachedIconRect.Bottom > _cachedIconRect.Top)
            {
                // Exact hit-test with a 2px comfort margin
                if (x >= _cachedIconRect.Left - 2 && x <= _cachedIconRect.Right + 2 &&
                    y >= _cachedIconRect.Top - 2 && y <= _cachedIconRect.Bottom + 2)
                {
                    return true;
                }
            }

            // 3. Fallback: recent MouseMove fired directly by this NotifyIcon at this spot
            if ((now - _lastMouseMoveTime).TotalMilliseconds < 1500)
            {
                int dx = Math.Abs(x - _lastMouseMovePoint.x);
                int dy = Math.Abs(y - _lastMouseMovePoint.y);
                if (dx <= 16 && dy <= 16)
                {
                    return true;
                }
            }

            return false;
        }

        // Fallback if NotifyIcon was not provided
        return IsCursorOverTray(x, y);
    }

    private bool TryGetIconRect(out RECT rect)
    {
        rect = default;
        if (_notifyIcon == null) return false;

        try
        {
            if (WindowField?.GetValue(_notifyIcon) is Forms.NativeWindow win &&
                win.Handle != IntPtr.Zero &&
                IdField?.GetValue(_notifyIcon) is int id)
            {
                var nid = new NOTIFYICONIDENTIFIER
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                    hWnd = win.Handle,
                    uID = (uint)id,
                    guidItem = Guid.Empty
                };

                int hr = Shell_NotifyIconGetRect(ref nid, out rect);
                if (hr == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Suppress reflection/interop exceptions
        }

        return false;
    }

    public static bool IsShellTrayWindowAt(int x, int y)
    {
        try
        {
            IntPtr hwnd = WindowFromPoint(new POINT { x = x, y = y });
            if (hwnd == IntPtr.Zero) return false;

            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;

            var sb = new StringBuilder(256);
            if (GetClassName(root, sb, sb.Capacity) > 0)
            {
                string cls = sb.ToString();
                if (cls == "Shell_TrayWnd" ||
                    cls == "Shell_SecondaryTrayWnd" ||
                    cls == "NotifyIconOverflowWindow" ||
                    cls == "TopLevelWindowForOverflow" ||
                    cls == "XamlExplorerHostIslandWindow" ||
                    cls == "Windows.UI.Core.CoreWindow")
                {
                    return true;
                }
            }
        }
        catch
        {
            // Suppress window query errors
        }

        return false;
    }

    public static bool IsCursorOverTray(int x, int y)
    {
        if (!IsShellTrayWindowAt(x, y))
        {
            return false;
        }

        try
        {
            // 1. Check main Tray notification area (TrayNotifyWnd)
            IntPtr trayWnd = FindWindow("Shell_TrayWnd", null);
            if (trayWnd != IntPtr.Zero)
            {
                IntPtr trayNotify = FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
                if (trayNotify != IntPtr.Zero && GetWindowRect(trayNotify, out RECT rect) && rect.Contains(x, y))
                {
                    return true;
                }

                // On Windows 11 taskbar tray section
                if (GetWindowRect(trayWnd, out RECT mainRect))
                {
                    var rightSection = new RECT
                    {
                        Left = mainRect.Right - 320,
                        Top = mainRect.Top,
                        Right = mainRect.Right,
                        Bottom = mainRect.Bottom
                    };
                    if (rightSection.Contains(x, y))
                    {
                        return true;
                    }
                }
            }

            // 2. Check secondary monitor taskbars
            IntPtr secTray = FindWindow("Shell_SecondaryTrayWnd", null);
            if (secTray != IntPtr.Zero && GetWindowRect(secTray, out RECT secRect))
            {
                var rightSectionSec = new RECT
                {
                    Left = secRect.Right - 300,
                    Top = secRect.Top,
                    Right = secRect.Right,
                    Bottom = secRect.Bottom
                };
                if (rightSectionSec.Contains(x, y))
                {
                    return true;
                }
            }

            // 3. Check overflow tray window (hidden icons popup)
            IntPtr overflowWnd = FindWindow("NotifyIconOverflowWindow", null);
            if (overflowWnd != IntPtr.Zero && GetWindowRect(overflowWnd, out RECT overflowRect) && overflowRect.Contains(x, y))
            {
                return true;
            }

            // 4. Windows 11 TopLevelWindowForOverflow
            IntPtr win11Overflow = FindWindow("TopLevelWindowForOverflow", null);
            if (win11Overflow != IntPtr.Zero && GetWindowRect(win11Overflow, out RECT win11Rect) && win11Rect.Contains(x, y))
            {
                return true;
            }
        }
        catch
        {
            // Suppress any window query errors
        }

        return false;
    }

    public static void AdjustVolume(byte vkKey)
    {
        keybd_event(vkKey, 0, 0, 0);
        keybd_event(vkKey, 0, KEYEVENTF_KEYUP, 0);
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
        GC.SuppressFinalize(this);
    }
}
