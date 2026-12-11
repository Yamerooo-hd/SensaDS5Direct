using Microsoft.Win32;
using Nefarius.Drivers.HidHide;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using System.Security.Principal;
using SensaDS5Control.Core;

namespace SensaDS5Control.Platform.Windows;

public sealed class WindowsVirtualXboxService : IVirtualXboxService
{
    private readonly object _lock = new();
    private ViGEmClient? _client;
    private IXbox360Controller? _xbox;
    private HidHideControlService? _hidHide;
    private string? _blockedInstanceId;
    private bool _appRegistered;
    private volatile bool _active;

    public bool IsActive => _active;
    public bool IsPhysicalHidden => !string.IsNullOrWhiteSpace(_blockedInstanceId);
    public event Action<byte, byte>? RumbleChanged;

    public VirtualDriverStatus ProbeDrivers()
    {
        bool vigem = false;
        bool hidHide = false;
        bool isAdmin = IsProcessAdministrator();
        string? err = null;

        try
        {
            using var reg = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus", writable: false);
            vigem = reg != null;
        }
        catch { }

        if (!vigem)
        {
            try
            {
                using var probeClient = new ViGEmClient();
                vigem = true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
        }

        try
        {
            using var regHh = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\HidHide", writable: false);
            hidHide = regHh != null;
        }
        catch { }

        return new VirtualDriverStatus(vigem, hidHide, isAdmin, err);
    }

    public bool TryStart(string? physicalInstanceId, out string? errorMessage)
    {
        lock (_lock)
        {
            if (_active && _xbox != null)
            {
                if (!string.IsNullOrWhiteSpace(physicalInstanceId) && !IsPhysicalHidden)
                    ApplyHidHideRuleLocked(physicalInstanceId);
                errorMessage = null;
                return true;
            }

            try
            {
                ApplyHidHideRuleLocked(physicalInstanceId);

                var client = new ViGEmClient();
                var xbox = client.CreateXbox360Controller();
                xbox.AutoSubmitReport = false;
                xbox.FeedbackReceived += OnXboxFeedback;
                xbox.Connect();

                _client = client;
                _xbox = xbox;
                _active = true;
                errorMessage = null;
                return true;
            }
            catch (Exception ex)
            {
                ClearHidHideRuleLocked();
                errorMessage = ex.GetType().Name.Contains("NotFound", StringComparison.OrdinalIgnoreCase)
                    ? "ViGEmBus driver is not installed. Install ViGEmBus to enable virtual Xbox 360 mode."
                    : ex.Message;
                return false;
            }
        }
    }

    public void RefreshPhysicalDeviceHide(string? physicalInstanceId)
    {
        lock (_lock)
        {
            if (!_active || string.IsNullOrWhiteSpace(physicalInstanceId)) return;
            if (!string.Equals(_blockedInstanceId, physicalInstanceId, StringComparison.OrdinalIgnoreCase))
                ApplyHidHideRuleLocked(physicalInstanceId);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _active = false;
            if (_xbox != null)
            {
                try { _xbox.FeedbackReceived -= OnXboxFeedback; } catch { }
                try { _xbox.Disconnect(); } catch { }
                _xbox = null;
            }
            if (_client != null)
            {
                try { _client.Dispose(); } catch { }
                _client = null;
            }
            ClearHidHideRuleLocked();
        }
    }

    public void Submit(TelemetrySample s, XboxStickTuning tuning)
    {
        var xbox = _xbox;
        if (!_active || xbox == null) return;

        int dpad = s.DPad;
        xbox.SetButtonState(Xbox360Button.Up, dpad is 0 or 1 or 7);
        xbox.SetButtonState(Xbox360Button.Right, dpad is 1 or 2 or 3);
        xbox.SetButtonState(Xbox360Button.Down, dpad is 3 or 4 or 5);
        xbox.SetButtonState(Xbox360Button.Left, dpad is 5 or 6 or 7);

        xbox.SetButtonState(Xbox360Button.A, s.Cross);
        xbox.SetButtonState(Xbox360Button.B, s.Circle);
        xbox.SetButtonState(Xbox360Button.X, s.Square);
        xbox.SetButtonState(Xbox360Button.Y, s.Triangle);

        xbox.SetButtonState(Xbox360Button.LeftShoulder, s.L1);
        xbox.SetButtonState(Xbox360Button.RightShoulder, s.R1);
        xbox.SetButtonState(Xbox360Button.LeftThumb, s.L3);
        xbox.SetButtonState(Xbox360Button.RightThumb, s.R3);
        xbox.SetButtonState(Xbox360Button.Back, s.Create);
        xbox.SetButtonState(Xbox360Button.Start, s.Options);
        xbox.SetButtonState(Xbox360Button.Guide, s.Ps);

        xbox.SetSliderValue(Xbox360Slider.LeftTrigger, s.L2);
        xbox.SetSliderValue(Xbox360Slider.RightTrigger, s.R2);

        (short lx, short ly) = TransformStick(s.Lx, s.Ly, tuning);
        (short rx, short ry) = TransformStick(s.Rx, s.Ry, tuning);
        xbox.SetAxisValue(Xbox360Axis.LeftThumbX, lx);
        xbox.SetAxisValue(Xbox360Axis.LeftThumbY, ly);
        xbox.SetAxisValue(Xbox360Axis.RightThumbX, rx);
        xbox.SetAxisValue(Xbox360Axis.RightThumbY, ry);

        try { xbox.SubmitReport(); } catch { }
    }

    private void OnXboxFeedback(object? sender, Xbox360FeedbackReceivedEventArgs e)
    {
        RumbleChanged?.Invoke(e.LargeMotor, e.SmallMotor);
    }

    private static (short X, short Y) TransformStick(byte rawX, byte rawY, XboxStickTuning t)
    {
        double nx = (rawX - 127.5) / 127.5;
        double ny = -((rawY - 127.5) / 127.5); // DualSense 0=Up -> Xbox +32767=Up

        double mag = Math.Sqrt(nx * nx + ny * ny);
        double innerDz = Math.Clamp(t.DeadzonePct, 0, 25) / 100.0;
        if (mag <= innerDz || mag < 1e-6)
            return (0, 0);

        double outerMax = 1.0 - (Math.Clamp(t.OuterDeadzonePct, 0, 15) / 100.0);
        double span = Math.Max(0.05, outerMax - innerDz);
        double norm = Math.Clamp((mag - innerDz) / span, 0.0, 1.0);

        norm = t.Curve switch
        {
            1 => 0.45 * norm + 0.55 * norm * norm * norm, // Precision
            2 => Math.Pow(norm, 0.72),                    // Aggressive
            _ => norm                                     // Linear
        };

        double anti = Math.Clamp(t.AntiDeadzonePct, 0, 20) / 100.0;
        if (anti > 0.0)
            norm = Math.Clamp(anti + (1.0 - anti) * norm, 0.0, 1.0);

        double scale = norm / mag;
        double ox = Math.Clamp(nx * scale, -1.0, 1.0);
        double oy = Math.Clamp(ny * scale, -1.0, 1.0);

        return (ToShort(ox), ToShort(oy));
    }

    private static short ToShort(double v)
    {
        int s = (int)Math.Round(v * (v >= 0 ? 32767.0 : 32768.0));
        return (short)Math.Clamp(s, -32768, 32767);
    }

    private void ApplyHidHideRuleLocked(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return;
        try
        {
            _hidHide ??= new HidHideControlService();
            var selfExe = Environment.ProcessPath;
            if (!_appRegistered && !string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe))
            {
                string root = Path.GetPathRoot(selfExe) ?? "";
                string relPath = selfExe.Substring(root.Length).TrimStart('\\');
                bool alreadyListed = _hidHide.ApplicationPaths.Any(p =>
                    string.Equals(p, selfExe, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(relPath) && p.EndsWith("\\" + relPath, StringComparison.OrdinalIgnoreCase)));
                if (!alreadyListed)
                    _hidHide.AddApplicationPath(selfExe, false);
                _appRegistered = true;
            }
            _hidHide.IsAppListInverted = false;
            _hidHide.IsActive = true;
            if (!_hidHide.BlockedInstanceIds.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
                _hidHide.AddBlockedInstanceId(instanceId);
            _blockedInstanceId = instanceId;
        }
        catch
        {
            // Non-admin or HidHide not installed: fall back cleanly without failing Xbox startup
            _blockedInstanceId = null;
        }
    }

    private void ClearHidHideRuleLocked()
    {
        if (string.IsNullOrWhiteSpace(_blockedInstanceId) || _hidHide == null)
        {
            _blockedInstanceId = null;
            return;
        }
        try
        {
            if (_hidHide.BlockedInstanceIds.Contains(_blockedInstanceId, StringComparer.OrdinalIgnoreCase))
                _hidHide.RemoveBlockedInstanceId(_blockedInstanceId);
            if (_hidHide.BlockedInstanceIds.Count == 0)
                _hidHide.IsActive = false;
        }
        catch { }
        finally
        {
            _blockedInstanceId = null;
        }
    }

    private static bool IsProcessAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose() => Stop();
}
