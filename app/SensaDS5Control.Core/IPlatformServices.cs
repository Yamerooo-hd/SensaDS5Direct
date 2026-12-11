namespace SensaDS5Control.Core;

public enum GameInputClassification
{
    NotGame,
    UnknownGame,
    XboxOnly,
    DualSenseOnly,
    BothSupported
}

public sealed record GameDetectionResult(
    string ProcessName,
    string ExePath,
    GameInputClassification Classification,
    string Summary,
    bool AntiCheatProtected,
    bool HasXInput,
    bool HasDualSenseSdk,
    bool HasSdl);

public sealed record VirtualDriverStatus(
    bool ViGEmInstalled,
    bool HidHideInstalled,
    bool IsAdministrator,
    string? ErrorHint);

public sealed record XboxStickTuning(
    int DeadzonePct,
    int Curve,
    int OuterDeadzonePct,
    int AntiDeadzonePct);

public sealed record DirectControllerProbe(
    string DevicePath,
    string DisplayName,
    bool IsBluetooth,
    ushort VendorId,
    ushort ProductId,
    int InputReportLength,
    int OutputReportLength,
    string InstanceId = "",
    int FeatureReportLength = 0);

public interface IDirectDualSenseTransport : IDisposable
{
    bool IsOpen { get; }
    bool IsBluetooth { get; }
    bool IsExclusive { get; }
    string DeviceName { get; }
    int InputReportLength { get; }
    int OutputReportLength { get; }
    int FeatureReportLength { get; }
    Task<int> ReadInputAsync(byte[] buffer, CancellationToken ct);
    bool WriteOutputReport(byte[] report);
    bool GetFeatureReport(byte[] report);
}

public sealed record AudioHapticBlock(sbyte[] Pcm64, byte FallbackMotorL, byte FallbackMotorR, double PeakL, double PeakR);

public interface IAudioHapticsService : IDisposable
{
    event Action<AudioHapticBlock>? HapticBlockReady;
    void SetConfig(bool enabled, int gainPct);
    void Start();
    void Stop();
}

public interface IVirtualXboxService : IDisposable
{
    bool IsActive { get; }
    bool IsPhysicalHidden { get; }
    event Action<byte, byte>? RumbleChanged;
    VirtualDriverStatus ProbeDrivers();
    bool TryStart(string? physicalInstanceId, out string? errorMessage);
    void RefreshPhysicalDeviceHide(string? physicalInstanceId);
    void Stop();
    void Submit(TelemetrySample sample, XboxStickTuning tuning);
}

public interface IPlatformServices
{
    IReadOnlyList<DirectControllerProbe> ProbeDirectControllers();
    IDirectDualSenseTransport? OpenDirectDualSense(DirectControllerProbe probe, bool exclusive = false);
    IVirtualXboxService CreateVirtualXboxService();
    IAudioHapticsService CreateAudioHapticsService();
    (uint Pid, string ProcessName, string? ExePath)? GetForegroundProcessInfo();
    GameDetectionResult InspectGameSupport(uint pid, string processName, string? exePath, bool allowLiveModuleScan = true);
    bool IsProcessAlive(uint pid);
    void MoveMouseRelative(int dx, int dy);
    void MouseLeftClick(bool down);
    void MouseRightClick(bool down);
    void MouseScroll(int delta);
    bool GetSystemMicMuted();
    void SetSystemMicMuted(bool muted);
    bool GetStartWithWindows();
    void SetStartWithWindows(bool enabled, bool startMinimized = true);
    string? GetForegroundProcessName();
    void OpenSoundSettings();
    void OpenBluetoothSettings();
}
