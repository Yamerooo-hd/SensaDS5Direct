using System.Runtime.InteropServices;
using System.Text;
using SensaDS5Control.Core;

namespace SensaDS5Control.Platform.Windows;

internal static class GameSupportDetector
{
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "sensads5direct", "sensads5control", "explorer", "shellexperiencehost", "searchhost",
        "startmenuexperiencehost", "applicationframehost", "lockapp", "taskmgr", "cmd",
        "powershell", "pwsh", "conhost", "windowsterminal", "dwm", "svchost", "devenv",
        "code", "chrome", "msedge", "firefox", "brave", "opera", "discord", "slack",
        "spotify", "steam", "steamwebhelper", "epicgameslauncher", "galaxyclient",
        "battle.net", "upc", "eadesktop", "nvcontainer", "notepad", "notepad++",
        "gamebar", "gamebarftserver", "xboxgamebarwidgets", "xboxpcapp", "xboxpcappft",
        "spotifyxboxgamebarwebview", "gamingservices", "gamingservicesnet",
        "nvdisplay.container", "nvidia overlay", "nvidia share", "rtss",
        "rtsshooksloader64", "msiafterburner", "gameinputredistservice",
        "hidhideclient", "hidhidecli", "pickerhost", "textinputhost",
        "crosshairx", "losslessscaling", "antigravity", "whatsapp", "whatsapp.root",
        "telegram", "teams", "ms-teams", "outlook", "olk", "winword", "excel",
        "powerpnt", "phoneexperiencehost", "calculatorapp", "mspaint", "photos",
        "snippingtool", "screenclippinghost", "vlc", "obs64", "audacity",
        "claude", "cursor"
    };

    public static (uint Pid, string ProcessName, string? ExePath)? GetForegroundProcessInfo()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            if (pid == (uint)Environment.ProcessId)
                return (pid, "sensads5direct", Environment.ProcessPath);

            string? exePath = QueryProcessPath(pid);
            string procName = !string.IsNullOrWhiteSpace(exePath)
                ? Path.GetFileNameWithoutExtension(exePath)
                : "";

            if (string.IsNullOrWhiteSpace(procName))
            {
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch { return null; }
            }

            if (string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(procName) && !IgnoredProcesses.Contains(procName))
                exePath = LookupInstalledGameExe(procName);

            // UWP / Microsoft Store / Xbox App games (e.g. Forza Horizon 5) sit inside ApplicationFrameHost's CoreWindow child
            if (string.Equals(procName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                uint childPid = FindUwpChildProcessPid(hwnd, pid);
                if (childPid != 0)
                {
                    pid = childPid;
                    exePath = QueryProcessPath(pid);
                    procName = !string.IsNullOrWhiteSpace(exePath)
                        ? Path.GetFileNameWithoutExtension(exePath)
                        : "";
                    if (string.IsNullOrWhiteSpace(procName))
                    {
                        try
                        {
                            using var cproc = System.Diagnostics.Process.GetProcessById((int)pid);
                            procName = cproc.ProcessName;
                        }
                        catch { return null; }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(procName)) return null;
            return (pid, procName, exePath);
        }
        catch
        {
            return null;
        }
    }

    public static GameDetectionResult InspectGameSupport(uint pid, string processName, string? exePath, bool allowLiveModuleScan)
    {
        string safeExe = exePath ?? "";
        if (IgnoredProcesses.Contains(processName) ||
            processName.StartsWith("sensads5", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\MicrosoftWindows.", StringComparison.OrdinalIgnoreCase))
        {
            return new GameDetectionResult(processName, safeExe, GameInputClassification.NotGame, "Desktop / system app", false, false, false, false);
        }

        var signals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool antiCheatBlocked = false;

        // Stage 1: On-disk PE Import Table + nearby folder DLL scan (works even under anti-cheat)
        if (!string.IsNullOrWhiteSpace(safeExe) && File.Exists(safeExe))
        {
            foreach (var imp in ReadPeImportedDlls(safeExe))
                signals.Add(imp);

            var dir = Path.GetDirectoryName(safeExe);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                ScanDirectoryDlls(dir, signals, maxDepth: 2);
                // If an Unreal Shipping exe lives in Binaries\Win64, also scan root/Engine plugins briefly
                var parent = Directory.GetParent(dir)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent) && safeExe.Contains("-Win64-", StringComparison.OrdinalIgnoreCase))
                    ScanDirectoryDlls(parent, signals, maxDepth: 2);
            }
        }

        // Stage 2: Live loaded process modules (catches runtime LoadLibrary calls when accessible)
        if (allowLiveModuleScan && pid != 0)
        {
            var (ok, liveMods) = TryEnumerateLoadedModules(pid);
            if (!ok)
                antiCheatBlocked = true;
            else
            {
                foreach (var m in liveMods)
                    signals.Add(m);
            }
        }

        bool hasHidSignal = signals.Any(s => s.Equals("hid.dll", StringComparison.OrdinalIgnoreCase));
        bool inKnownGameLibrary =
            safeExe.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\Epic Games\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\HYDRA\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\Games\", StringComparison.OrdinalIgnoreCase) ||
            safeExe.Contains(@"\GOG Games\", StringComparison.OrdinalIgnoreCase);

        bool hasXInput = signals.Any(s => s.StartsWith("xinput", StringComparison.OrdinalIgnoreCase));
        bool hasGameInput = signals.Any(s =>
            s.Contains("gameinput", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("windows.gaming.input", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("xgameruntime", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("gamingtcui", StringComparison.OrdinalIgnoreCase));
        bool hasDualSenseSdk = signals.Any(s =>
            s.Contains("scepad", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("dualsense", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("windualshock", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("dualshock", StringComparison.OrdinalIgnoreCase));
        if (!hasDualSenseSdk && (hasXInput || hasHidSignal || inKnownGameLibrary) && ReadPeDualSenseHint(safeExe))
        {
            hasDualSenseSdk = true;
            signals.Add("DualSense (embedded SDK)");
        }
        bool hasSdl = signals.Any(s =>
            s.StartsWith("sdl2", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("sdl3", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("rewired", StringComparison.OrdinalIgnoreCase));
        bool hasGraphicsOrEngine = signals.Any(s =>
            s.StartsWith("d3d11", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("d3d12", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("dxgi", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("vulkan-1", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("opengl32", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("unityplayer", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("steam_api", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("eossdk", StringComparison.OrdinalIgnoreCase)) ||
            safeExe.Contains("-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ||
            inKnownGameLibrary;

        bool dualCapable = hasDualSenseSdk || hasSdl;
        bool xboxCapable = hasXInput || hasGameInput ||
            (processName.Contains("forza", StringComparison.OrdinalIgnoreCase) && !xboxCapableFallbackSkip(processName));

        static bool xboxCapableFallbackSkip(string p) =>
            p.Contains("installer", StringComparison.OrdinalIgnoreCase);

        if (!hasGraphicsOrEngine && !dualCapable && !xboxCapable)
        {
            return new GameDetectionResult(
                processName, safeExe, GameInputClassification.NotGame,
                "Non-game application", antiCheatBlocked, false, false, false);
        }

        var tags = new List<string>(4);
        if (hasDualSenseSdk) tags.Add("libScePad/DS");
        if (hasSdl) tags.Add("SDL");
        if (hasXInput) tags.Add("XInput");
        if (hasGameInput) tags.Add("GameInput");
        if (antiCheatBlocked) tags.Add("AC-disk-scan");
        string tagSummary = tags.Count > 0 ? string.Join(" + ", tags) : "3D engine";

        GameInputClassification cls;
        if (dualCapable && xboxCapable)
            cls = GameInputClassification.BothSupported;
        else if (dualCapable)
            cls = GameInputClassification.DualSenseOnly;
        else if (xboxCapable)
            cls = GameInputClassification.XboxOnly;
        else
            cls = GameInputClassification.UnknownGame;

        return new GameDetectionResult(
            processName, safeExe, cls, tagSummary,
            antiCheatBlocked, hasXInput || hasGameInput, hasDualSenseSdk, hasSdl);
    }

    private static void ScanDirectoryDlls(string rootDir, HashSet<string> dst, int maxDepth)
    {
        try
        {
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((rootDir, 0));
            int visited = 0;

            while (stack.Count > 0 && visited < 600)
            {
                var (dir, depth) = stack.Pop();
                visited++;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.dll"))
                    {
                        dst.Add(Path.GetFileName(file));
                    }
                    if (depth < maxDepth)
                    {
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            var name = Path.GetFileName(sub);
                            if (name.StartsWith(".", StringComparison.Ordinal) ||
                                name.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("Paks", StringComparison.OrdinalIgnoreCase))
                                continue;
                            stack.Push((sub, depth + 1));
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static List<string> ReadPeImportedDlls(string exePath)
    {
        var list = new List<string>();
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
            if (fs.Length < 256 || br.ReadUInt16() != 0x5A4D) return list; // MZ

            fs.Position = 0x3C;
            uint peOffset = br.ReadUInt32();
            if (peOffset + 128 > fs.Length) return list;

            fs.Position = peOffset;
            if (br.ReadUInt32() != 0x00004550) return list; // PE\0\0

            ushort machine = br.ReadUInt16();
            ushort numSections = br.ReadUInt16();
            fs.Position += 12; // TimeDateStamp, PointerToSymbolTable, NumberOfSymbols
            ushort optSize = br.ReadUInt16();
            fs.Position += 2; // Characteristics

            long optStart = fs.Position;
            ushort magic = br.ReadUInt16();
            bool isPe32Plus = magic == 0x20B;
            if (magic != 0x10B && !isPe32Plus) return list;

            int dataDirOffset = isPe32Plus ? 112 : 96;
            if (dataDirOffset + 16 > optSize) return list;

            fs.Position = optStart + dataDirOffset + 8; // IMAGE_DIRECTORY_ENTRY_IMPORT (index 1)
            uint importRva = br.ReadUInt32();
            uint importSize = br.ReadUInt32();
            uint delayRva = 0, delaySize = 0;
            if (optStart + dataDirOffset + 13 * 8 + 8 <= fs.Length && dataDirOffset + 13 * 8 + 8 <= optSize)
            {
                fs.Position = optStart + dataDirOffset + 13 * 8; // IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT (index 13)
                delayRva = br.ReadUInt32();
                delaySize = br.ReadUInt32();
            }
            if ((importRva == 0 || importSize == 0) && (delayRva == 0 || delaySize == 0)) return list;

            fs.Position = optStart + optSize;
            var sections = new (uint VirtAddr, uint VirtSize, uint RawPtr, uint RawSize)[Math.Min((int)numSections, 96)];
            for (int i = 0; i < sections.Length; i++)
            {
                fs.Position += 8; // Name
                uint vSize = br.ReadUInt32();
                uint vAddr = br.ReadUInt32();
                uint rSize = br.ReadUInt32();
                uint rPtr = br.ReadUInt32();
                fs.Position += 16; // Relocs/LineNums/Characteristics
                sections[i] = (vAddr, vSize, rPtr, rSize);
            }

            long RvaToOffset(uint rva)
            {
                foreach (var s in sections)
                {
                    uint span = Math.Max(s.VirtSize, s.RawSize);
                    if (rva >= s.VirtAddr && rva < s.VirtAddr + span)
                        return s.RawPtr + (rva - s.VirtAddr);
                }
                return -1;
            }

            if (importRva != 0 && importSize != 0)
            {
                long impOff = RvaToOffset(importRva);
                if (impOff >= 0 && impOff + 20 <= fs.Length)
                {
                    for (int idx = 0; idx < 256; idx++)
                    {
                        fs.Position = impOff + idx * 20;
                        if (fs.Position + 20 > fs.Length) break;
                        uint oft = br.ReadUInt32();
                        fs.Position += 8; // TimeDateStamp + ForwarderChain
                        uint nameRva = br.ReadUInt32();
                        uint ft = br.ReadUInt32();
                        if (oft == 0 && nameRva == 0 && ft == 0) break;

                        long nameOff = RvaToOffset(nameRva);
                        if (nameOff <= 0 || nameOff >= fs.Length) continue;
                        fs.Position = nameOff;
                        var sb = new StringBuilder(64);
                        int b;
                        while (sb.Length < 128 && (b = fs.ReadByte()) > 0)
                            sb.Append((char)b);
                        if (sb.Length > 0)
                            list.Add(sb.ToString());
                    }
                }
            }

            if (delayRva != 0 && delaySize != 0)
            {
                long delOff = RvaToOffset(delayRva);
                if (delOff >= 0 && delOff + 32 <= fs.Length)
                {
                    for (int idx = 0; idx < 256; idx++)
                    {
                        fs.Position = delOff + idx * 32;
                        if (fs.Position + 32 > fs.Length) break;
                        uint attrs = br.ReadUInt32();
                        uint nameRva = br.ReadUInt32();
                        fs.Position += 24;
                        if (attrs == 0 && nameRva == 0) break;

                        long nameOff = RvaToOffset(nameRva);
                        if (nameOff <= 0 || nameOff >= fs.Length) continue;
                        fs.Position = nameOff;
                        var sb = new StringBuilder(64);
                        int b;
                        while (sb.Length < 128 && (b = fs.ReadByte()) > 0)
                            sb.Append((char)b);
                        if (sb.Length > 0)
                            list.Add(sb.ToString());
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private static readonly object DualSenseHintLock = new();
    private static readonly Dictionary<string, bool> DualSenseHintCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly byte[] SigDualSense = Encoding.ASCII.GetBytes("DualSense");
    private static readonly byte[] SigLibScePad = Encoding.ASCII.GetBytes("libScePad");
    private static readonly byte[] SigScePadInit = Encoding.ASCII.GetBytes("scePadInit");

    private static bool ReadPeDualSenseHint(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
        lock (DualSenseHintLock)
        {
            if (DualSenseHintCache.TryGetValue(exePath, out bool cached))
                return cached;
        }

        bool found = false;
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int chunkSize = 1024 * 1024;
            const int overlap = 32;
            const long maxScanBytes = 96L * 1024 * 1024;
            var buf = new byte[chunkSize + overlap];
            long scanned = 0;
            int carry = 0;

            while (scanned < maxScanBytes)
            {
                int read = fs.Read(buf, carry, chunkSize);
                if (read <= 0) break;
                var span = buf.AsSpan(0, carry + read);
                if (span.IndexOf(SigDualSense) >= 0 || span.IndexOf(SigLibScePad) >= 0 || span.IndexOf(SigScePadInit) >= 0)
                {
                    found = true;
                    break;
                }
                scanned += read;
                carry = Math.Min(overlap, span.Length);
                span.Slice(span.Length - carry, carry).CopyTo(buf);
            }
        }
        catch { }

        lock (DualSenseHintLock)
        {
            DualSenseHintCache[exePath] = found;
        }
        return found;
    }

    private static (bool Ok, List<string> Modules) TryEnumerateLoadedModules(uint pid)
    {
        var mods = new List<string>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return (false, mods);

        try
        {
            var me = new MODULEENTRY32 { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32>() };
            if (Module32FirstW(snap, ref me))
            {
                int guard = 0;
                do
                {
                    if (!string.IsNullOrWhiteSpace(me.szModule))
                        mods.Add(me.szModule);
                } while (++guard < 512 && Module32NextW(snap, ref me));
            }
            return (true, mods);
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    private static string? QueryProcessPath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(512);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    private static readonly object GameIndexLock = new();
    private static Dictionary<string, string>? _gameExeIndex;
    private static long _gameExeIndexBuiltMs;

    private static string? LookupInstalledGameExe(string procName)
    {
        long now = Environment.TickCount64;
        Dictionary<string, string>? idx;
        lock (GameIndexLock)
        {
            if (_gameExeIndex == null || now - _gameExeIndexBuiltMs > 60_000)
            {
                _gameExeIndex = BuildInstalledGameExeIndex();
                _gameExeIndexBuiltMs = now;
            }
            idx = _gameExeIndex;
        }
        return idx.TryGetValue(procName, out var path) ? path : null;
    }

    private static Dictionary<string, string> BuildInstalledGameExeIndex()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
            string r = d.RootDirectory.FullName;
            roots.Add(Path.Combine(r, "SteamLibrary", "steamapps", "common"));
            roots.Add(Path.Combine(r, "Program Files (x86)", "Steam", "steamapps", "common"));
            roots.Add(Path.Combine(r, "XboxGames"));
            roots.Add(Path.Combine(r, "Program Files", "Epic Games"));
            roots.Add(Path.Combine(r, "Program Files", "EA Games"));
            roots.Add(Path.Combine(r, "HYDRA"));
            roots.Add(Path.Combine(r, "Games"));
        }

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var stack = new Stack<(string Dir, int Depth)>();
                stack.Push((root, 0));
                int visited = 0;
                while (stack.Count > 0 && visited < 400)
                {
                    var (dir, depth) = stack.Pop();
                    visited++;
                    try
                    {
                        foreach (var exe in Directory.EnumerateFiles(dir, "*.exe"))
                        {
                            string name = Path.GetFileNameWithoutExtension(exe);
                            if (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                                name.StartsWith("crash", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("redist", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("dxwebsetup", StringComparison.OrdinalIgnoreCase))
                                continue;
                            map.TryAdd(name, exe);
                        }
                        if (depth < 2)
                        {
                            foreach (var sub in Directory.EnumerateDirectories(dir))
                            {
                                string subName = Path.GetFileName(sub);
                                if (subName.StartsWith("_", StringComparison.Ordinal) ||
                                    subName.Equals("Content", StringComparison.OrdinalIgnoreCase) && depth >= 1)
                                    continue;
                                stack.Push((sub, depth + 1));
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return map;
    }

    private static uint FindUwpChildProcessPid(IntPtr parentHwnd, uint hostPid)
    {
        uint found = 0;
        EnumChildWindows(parentHwnd, (childHwnd, _) =>
        {
            GetWindowThreadProcessId(childHwnd, out uint childPid);
            if (childPid != 0 && childPid != hostPid)
            {
                found = childPid;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
