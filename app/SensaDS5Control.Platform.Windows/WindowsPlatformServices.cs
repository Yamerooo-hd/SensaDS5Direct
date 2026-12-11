using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SensaDS5Control.Core;

namespace SensaDS5Control.Platform.Windows;

public sealed class WindowsPlatformServices : IPlatformServices
{
    private static Guid GuidDevInterfaceComPort = new("86E0D1E0-8089-11D0-9CE4-08003E301F73");
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;

    public IReadOnlyList<DirectControllerProbe> ProbeDirectControllers()
    {
        var results = new List<DirectControllerProbe>();
        var picoParents = GetPicoCompositeDevInsts();

        HidD_GetHidGuid(out Guid hidGuid);
        nint devInfo = SetupDiGetClassDevs(ref hidGuid, null, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == nint.Zero || devInfo == new nint(-1))
            return results;

        try
        {
            var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint idx = 0; SetupDiEnumDeviceInterfaces(devInfo, nint.Zero, ref hidGuid, idx, ref ifaceData); idx++)
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, nint.Zero, 0, out int reqSize, nint.Zero);
                if (reqSize <= 4) continue;

                string? path = null;
                var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                nint detailBuf = Marshal.AllocHGlobal(reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, nint.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetailWithInfo(devInfo, ref ifaceData, detailBuf, reqSize, out _, ref devData))
                        path = Marshal.PtrToStringUni(detailBuf + 4);
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
                if (string.IsNullOrEmpty(path)) continue;
                // Matches both USB ("vid_054c&pid_0ce6") and Windows BTHENUM ("vid&0002054c_pid&0ce6")
                if (!path.Contains("054c", StringComparison.OrdinalIgnoreCase)) continue;
                if (!path.Contains("0ce6", StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains("0df2", StringComparison.OrdinalIgnoreCase)) continue;

                if (picoParents.Count > 0 && devData.DevInst != 0)
                {
                    if (CM_Get_Parent(out uint p1, devData.DevInst, 0) == 0)
                    {
                        if (picoParents.Contains(p1)) continue;
                        if (CM_Get_Parent(out uint p2, p1, 0) == 0 && picoParents.Contains(p2)) continue;
                    }
                }

                using var h = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nint.Zero, OPEN_EXISTING, 0, nint.Zero);
                if (h.IsInvalid) continue;

                var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(h, ref attr)) continue;
                if (attr.VendorID != 0x054C || (attr.ProductID != 0x0CE6 && attr.ProductID != 0x0DF2)) continue;

                if (!HidD_GetPreparsedData(h, out nint pp)) continue;
                HIDP_CAPS caps;
                bool okCaps;
                try { okCaps = HidP_GetCaps(pp, out caps) == HIDP_STATUS_SUCCESS; }
                finally { HidD_FreePreparsedData(pp); }
                if (!okCaps || caps.UsagePage != 0x0001 || caps.Usage != 0x0005) continue;

                bool isBt = path.Contains("bth", StringComparison.OrdinalIgnoreCase) ||
                            caps.InputReportByteLength >= 78 || caps.OutputReportByteLength >= 78;

                string prod = "DualSense / Sensa";
                var nameBuf = new byte[256];
                if (HidD_GetProductString(h, nameBuf, (uint)nameBuf.Length))
                {
                    var s = Encoding.Unicode.GetString(nameBuf).Split('\0')[0].Trim();
                    if (!string.IsNullOrWhiteSpace(s)) prod = s;
                }

                string instId = "";
                var instBuf = new char[512];
                if (SetupDiGetDeviceInstanceId(devInfo, ref devData, instBuf, instBuf.Length, out int instLen) && instLen > 0)
                    instId = new string(instBuf, 0, Math.Min(instLen, instBuf.Length)).TrimEnd('\0');

                if (results.All(r => !string.Equals(r.DevicePath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    results.Add(new DirectControllerProbe(
                        DevicePath: path,
                        DisplayName: $"{prod} ({(isBt ? "PC Bluetooth" : "USB Wired")})",
                        IsBluetooth: isBt,
                        VendorId: attr.VendorID,
                        ProductId: attr.ProductID,
                        InputReportLength: caps.InputReportByteLength,
                        OutputReportLength: caps.OutputReportByteLength,
                        InstanceId: instId,
                        FeatureReportLength: caps.FeatureReportByteLength));
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
        return results;
    }

    private static HashSet<uint> GetPicoCompositeDevInsts()
    {
        var parents = new HashSet<uint>();
        nint devInfo = SetupDiGetClassDevs(ref GuidDevInterfaceComPort, null, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == nint.Zero || devInfo == new nint(-1))
            return parents;
        try
        {
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var idBuf = new char[512];
            for (uint idx = 0; SetupDiEnumDeviceInfo(devInfo, idx, ref devData); idx++)
            {
                if (!SetupDiGetDeviceInstanceId(devInfo, ref devData, idBuf, idBuf.Length, out int len) || len <= 0)
                    continue;
                var instanceId = new string(idBuf, 0, Math.Min(len, idBuf.Length)).TrimEnd('\0');
                if (instanceId.Contains("VID_054C&PID_0CE6", StringComparison.OrdinalIgnoreCase) ||
                    instanceId.Contains("VID_1209&PID_DB05", StringComparison.OrdinalIgnoreCase))
                {
                    if (CM_Get_Parent(out uint p, devData.DevInst, 0) == 0 && p != 0)
                        parents.Add(p);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
        return parents;
    }

    public IDirectDualSenseTransport? OpenDirectDualSense(DirectControllerProbe probe, bool exclusive = false)
    {
        SafeFileHandle? handle = null;
        bool gotExclusive = false;
        if (exclusive)
        {
            handle = CreateFileW(
                probe.DevicePath,
                GENERIC_READ | GENERIC_WRITE,
                0,
                nint.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                nint.Zero);
            if (!handle.IsInvalid)
            {
                gotExclusive = true;
            }
            else
            {
                handle.Dispose();
                handle = null;
            }
        }

        handle ??= CreateFileW(
            probe.DevicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nint.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            nint.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return new WindowsDirectDualSenseTransport(handle, probe, gotExclusive);
    }

    public IVirtualXboxService CreateVirtualXboxService() => new WindowsVirtualXboxService();
    public IAudioHapticsService CreateAudioHapticsService() => new WindowsAudioHapticsService();

    public (uint Pid, string ProcessName, string? ExePath)? GetForegroundProcessInfo()
        => GameSupportDetector.GetForegroundProcessInfo();

    public GameDetectionResult InspectGameSupport(uint pid, string processName, string? exePath, bool allowLiveModuleScan = true)
        => GameSupportDetector.InspectGameSupport(pid, processName, exePath, allowLiveModuleScan);

    public bool IsProcessAlive(uint pid)
    {
        if (pid == 0) return false;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public void MoveMouseRelative(int dx, int dy) => SendMouse(0x0001, dx, dy, 0);
    public void MouseLeftClick(bool down) => SendMouse(down ? 0x0002u : 0x0004u, 0, 0, 0);
    public void MouseRightClick(bool down) => SendMouse(down ? 0x0008u : 0x0010u, 0, 0, 0);
    public void MouseScroll(int delta) => SendMouse(0x0800, 0, 0, delta);

    public bool GetSystemMicMuted()
    {
        try
        {
            var vol = GetDefaultCaptureVolume();
            if (vol != null && vol.GetMute(out bool muted) == 0)
            {
                Marshal.ReleaseComObject(vol);
                return muted;
            }
        }
        catch { }
        return false;
    }

    public void SetSystemMicMuted(bool muted)
    {
        try
        {
            var vol = GetDefaultCaptureVolume();
            if (vol != null)
            {
                var guid = Guid.Empty;
                vol.SetMute(muted, ref guid);
                Marshal.ReleaseComObject(vol);
            }
        }
        catch { }
    }

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SensaDS5Direct";

    public bool GetStartWithWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            if (key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s))
                return true;
        }
        catch { }

        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /TN \"SensaDS5Direct\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(1500);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public string? GetForegroundProcessName()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public void OpenBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }

    public void OpenSoundSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("mmsys.cpl") { UseShellExecute = true });
            }
            catch { }
        }
    }

    public void SetStartWithWindows(bool enabled, bool startMinimized = true)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    string cmd = startMinimized ? $"\\\"{exe}\\\" --minimized" : $"\\\"{exe}\\\"";
                    using var p = Process.Start(new ProcessStartInfo("schtasks.exe",
                        $"/Create /F /TN \"SensaDS5Direct\" /SC ONLOGON /RL HIGHEST /TR \"{cmd}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    });
                    p?.WaitForExit(3000);
                }
            }
            else
            {
                using var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Delete /F /TN \"SensaDS5Direct\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(2000);
            }
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, nint hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(nint deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(nint deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, [Out] char[] deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    private static void SendMouse(uint flags, int dx, int dy, int data)
    {
        var input = new INPUT
        {
            type = 0,
            mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    private static IAudioEndpointVolume? GetDefaultCaptureVolume()
    {
        var enumType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (enumType == null) return null;
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
        if (enumerator.GetDefaultAudioEndpoint(1, 0, out var dev) != 0 || dev == null)
        {
            Marshal.ReleaseComObject(enumerator);
            return null;
        }
        var iidVol = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        dev.Activate(ref iidVol, 1, nint.Zero, out var obj);
        Marshal.ReleaseComObject(dev);
        Marshal.ReleaseComObject(enumerator);
        return obj as IAudioEndpointVolume;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out nint ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint pNotify);
        int UnregisterControlChangeNotify(nint pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    private sealed class WindowsDirectDualSenseTransport : IDirectDualSenseTransport
    {
        private readonly SafeFileHandle _handle;
        private readonly FileStream _stream;
        private readonly object _writeLock = new();
        private volatile bool _disposed;

        public bool IsOpen => !_disposed && !_handle.IsInvalid && !_handle.IsClosed;
        public bool IsBluetooth { get; }
        public bool IsExclusive { get; }
        public string DeviceName { get; }
        public int InputReportLength { get; }
        public int OutputReportLength { get; }
        public int FeatureReportLength { get; }

        public WindowsDirectDualSenseTransport(SafeFileHandle handle, DirectControllerProbe probe, bool isExclusive)
        {
            _handle = handle;
            IsBluetooth = probe.IsBluetooth;
            IsExclusive = isExclusive;
            DeviceName = probe.DisplayName;
            InputReportLength = Math.Max(probe.InputReportLength, probe.IsBluetooth ? 78 : 64);
            OutputReportLength = probe.IsBluetooth
                ? 78
                : Math.Max(probe.OutputReportLength, 48);
            FeatureReportLength = Math.Max(probe.FeatureReportLength, 41);
            _stream = new FileStream(handle, FileAccess.ReadWrite, Math.Max(128, InputReportLength), isAsync: true);
        }

        public async Task<int> ReadInputAsync(byte[] buffer, CancellationToken ct)
        {
            if (_disposed) return 0;
            return await _stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, InputReportLength)), ct);
        }

        public bool WriteOutputReport(byte[] report)
        {
            if (!IsOpen || report.Length == 0) return false;
            int targetLen = IsBluetooth
                ? report[0] switch
                {
                    0x31 => 78,
                    0x32 => 142,
                    0x36 => 398,
                    0x39 => 547,
                    _ => OutputReportLength
                }
                : OutputReportLength;
            var buf = report.Length == targetLen ? report : ResizePad(report, targetLen);
            lock (_writeLock)
            {
                if (!IsOpen) return false;
                try
                {
                    using var cts = new CancellationTokenSource(300);
                    _stream.WriteAsync(buf, 0, buf.Length, cts.Token).GetAwaiter().GetResult();
                    return true;
                }
                catch
                {
                    if (_disposed || _handle.IsInvalid || _handle.IsClosed) return false;
                    try { return HidD_SetOutputReport(_handle, buf, (uint)buf.Length); }
                    catch { return false; }
                }
            }
        }

        public bool GetFeatureReport(byte[] report)
        {
            if (!IsOpen || report.Length == 0) return false;
            try
            {
                if (HidD_GetFeature(_handle, report, (uint)report.Length))
                    return true;
                if (FeatureReportLength > report.Length)
                {
                    var padded = new byte[FeatureReportLength];
                    padded[0] = report[0];
                    if (HidD_GetFeature(_handle, padded, (uint)padded.Length))
                    {
                        Buffer.BlockCopy(padded, 0, report, 0, report.Length);
                        return true;
                    }
                }
                return false;
            }
            catch { return false; }
        }

        private static byte[] ResizePad(byte[] src, int len)
        {
            var dst = new byte[len];
            Buffer.BlockCopy(src, 0, dst, 0, Math.Min(src.Length, len));
            return dst;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _stream.Dispose(); } catch { }
            try { _handle.Dispose(); } catch { }
        }
    }

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        nint deviceInfoSet, nint deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        nint deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        nint deviceInterfaceDetailData, int deviceInterfaceDetailDataSize,
        out int requiredSize, nint deviceInfoData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailWithInfo(
        nint deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        nint deviceInterfaceDetailData, int deviceInterfaceDetailDataSize,
        out int requiredSize, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out nint preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(nint preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(nint preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, [In, Out] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetOutputReport(SafeFileHandle hidDeviceObject, [In] byte[] reportBuffer, uint reportBufferLength);
}
