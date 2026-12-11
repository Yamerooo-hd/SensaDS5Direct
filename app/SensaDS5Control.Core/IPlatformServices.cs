namespace SensaDS5Control.Core;

public sealed record DirectControllerProbe(
    string DevicePath,
    string DisplayName,
    bool IsBluetooth,
    ushort VendorId,
    ushort ProductId,
    int InputReportLength,
    int OutputReportLength);

public interface IDirectDualSenseTransport : IDisposable
{
    bool IsOpen { get; }
    bool IsBluetooth { get; }
    string DeviceName { get; }
    int InputReportLength { get; }
    int OutputReportLength { get; }
    Task<int> ReadInputAsync(byte[] buffer, CancellationToken ct);
    bool WriteOutputReport(byte[] report);
    bool GetFeatureReport(byte[] report);
}

public interface IPlatformServices
{
    IReadOnlyList<DirectControllerProbe> ProbeDirectControllers();
    IDirectDualSenseTransport? OpenDirectDualSense(DirectControllerProbe probe);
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
