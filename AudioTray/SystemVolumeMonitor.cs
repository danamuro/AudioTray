using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AudioTray;

public class SystemVolumeMonitor : IDisposable
{
    public event Action? VolumeChanged;

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const byte VK_VOLUME_MUTE = 0xAD;
    private const byte VK_VOLUME_DOWN = 0xAE;
    private const byte VK_VOLUME_UP = 0xAF;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _keyboardProc;
    private IntPtr _keyboardHookId = IntPtr.Zero;

    // Core Audio COM Interfaces
    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const int CLSCTX_ALL = 23;

    private IMMDeviceEnumerator? _deviceEnumerator;
    private IMMDevice? _defaultDevice;
    private IAudioEndpointVolume? _endpointVolume;
    private AudioEndpointVolumeCallback? _volumeCallback;

    public SystemVolumeMonitor()
    {
        _keyboardProc = KeyboardHookCallback;
        try
        {
            _keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemVolumeMonitor] Keyboard hook error: {ex.Message}");
        }

        try
        {
            InitCoreAudio();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemVolumeMonitor] Core Audio init error: {ex.Message}");
        }
    }

    private void InitCoreAudio()
    {
        var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (enumeratorType == null) return;

        _deviceEnumerator = Activator.CreateInstance(enumeratorType) as IMMDeviceEnumerator;
        if (_deviceEnumerator == null) return;

        int hr = _deviceEnumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out _defaultDevice);
        if (hr != 0 || _defaultDevice == null) return;

        var iidAudioEndpointVolume = new Guid("5BC64874-38B4-4B57-B437-27B300AA0560");
        hr = _defaultDevice.Activate(ref iidAudioEndpointVolume, CLSCTX_ALL, IntPtr.Zero, out object volumeObj);
        if (hr != 0 || volumeObj is not IAudioEndpointVolume endpointVol) return;

        _endpointVolume = endpointVol;
        _volumeCallback = new AudioEndpointVolumeCallback(this);
        _endpointVolume.RegisterControlChangeNotify(_volumeCallback);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            if (vkCode == VK_VOLUME_UP || vkCode == VK_VOLUME_DOWN || vkCode == VK_VOLUME_MUTE)
            {
                NotifyVolumeChanged();
            }
        }

        return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    public void NotifyVolumeChanged()
    {
        try
        {
            VolumeChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemVolumeMonitor] Notify error: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_keyboardHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }

        if (_endpointVolume != null && _volumeCallback != null)
        {
            try { _endpointVolume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
            _endpointVolume = null;
            _volumeCallback = null;
        }

        if (_defaultDevice != null)
        {
            Marshal.ReleaseComObject(_defaultDevice);
            _defaultDevice = null;
        }

        if (_deviceEnumerator != null)
        {
            Marshal.ReleaseComObject(_deviceEnumerator);
            _deviceEnumerator = null;
        }

        GC.SuppressFinalize(this);
    }

    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig]
        int OnNotify(IntPtr pNotify);
    }

    private class AudioEndpointVolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly SystemVolumeMonitor _parent;

        public AudioEndpointVolumeCallback(SystemVolumeMonitor parent)
        {
            _parent = parent;
        }

        public int OnNotify(IntPtr pNotify)
        {
            _parent.NotifyVolumeChanged();
            return 0; // S_OK
        }
    }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out int pdwState);
    }

    [Guid("5BC64874-38B4-4B57-B437-27B300AA0560"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);

        [PreserveSig]
        int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);

        [PreserveSig]
        int VolumeStepUp(ref Guid pguidEventContext);

        [PreserveSig]
        int VolumeStepDown(ref Guid pguidEventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint pdwHardwareSupportMask);

        [PreserveSig]
        int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
    }
}
