namespace SensaDS5Control.Core;

/// Direct HID client for Sony DualSense / Cosmic Byte Sensa connected over USB Wired or PC Bluetooth (no Pico required).
public sealed class DirectDualSenseClient : IDisposable
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private IDirectDualSenseTransport? _transport;
    private CancellationTokenSource? _cts;
    private readonly object _txLock = new();
    private readonly SemaphoreSlim _txSignal = new(0);
    private int _txForceInit;
    private long _sessionGen;
    private byte _btSeq;

    // Live output state mirrored directly to USB 0x02 / BT 0x31 output reports
    private bool _ledOverride;
    private byte _ledR, _ledG, _ledB = 255;
    private byte _micLedMode;
    private byte _speakerVolPct = 100;
    private byte _speakerGain = 6;
    private bool _trigLOverride;
    private readonly byte[] _trigL = new byte[11];
    private bool _trigROverride;
    private readonly byte[] _trigR = new byte[11];
    private bool _pendingResetTrigL;
    private bool _pendingResetTrigR;
    private byte _rumbleR;
    private byte _rumbleL;
    private long _rumbleUntilMs;
    private Timer? _rumbleTimer;
    private byte _impulseTestPct;
    private long _impulseTestUntilMs;
    private Timer? _impulseTimer;
    private byte _gameRumbleL;
    private byte _gameRumbleR;
    private long _lastGameRumbleMs;
    private byte _synthRumbleL;
    private byte _synthRumbleR;
    private int _audioHapticsMode = 0; // 0=Off (Game Only), 1=Games Only (Bass/Impact), 2=All Audio
    private volatile bool _audioGameFocused;
    private int _impulseMode = 1;
    private int _impulseStrengthPct = 85;
    private volatile byte _lastL2;
    private volatile byte _lastR2;
    private bool _impulseActiveL;
    private bool _impulseActiveR;

    private bool _btFullUnlocked;
    private ushort _rxHz;

    public bool IsConnected => _transport is { IsOpen: true };
    public bool IsBluetooth => _transport?.IsBluetooth ?? false;
    public string? ActiveDeviceName { get; private set; }
    public string? ActiveDevicePath { get; private set; }
    public string? ActiveInstanceId { get; private set; }
    public bool IsExclusive { get; private set; }

    public event Action<bool, string?>? ConnectionChanged;
    public event Action<TelemetrySample>? TelemetryReceived;

    public bool Connect(IPlatformServices platform, DirectControllerProbe probe, bool exclusive = false)
    {
        long gen = Interlocked.Increment(ref _sessionGen);
        CloseCurrent(null);

        var transport = platform.OpenDirectDualSense(probe, exclusive);
        if (transport == null || !transport.IsOpen)
            return false;

        if (Volatile.Read(ref _sessionGen) != gen)
        {
            transport.Dispose();
            return false;
        }

        var cts = new CancellationTokenSource();
        _transport = transport;
        _cts = cts;
        _btFullUnlocked = !transport.IsBluetooth;
        _rxHz = 0;
        _gameRumbleL = 0;
        _gameRumbleR = 0;
        ActiveDeviceName = probe.DisplayName;
        ActiveDevicePath = probe.DevicePath;
        ActiveInstanceId = probe.InstanceId;
        IsExclusive = exclusive;

        ConnectionChanged?.Invoke(true, probe.DisplayName);

        _ = Task.Run(() => ReadLoopAsync(gen, transport, cts.Token));
        _ = Task.Run(() => TxLoopAsync(gen, transport, cts.Token));
        RequestFlush(forceHapticsInit: transport.IsBluetooth);
        return true;
    }

    public void Disconnect(string? reason = null)
    {
        Interlocked.Increment(ref _sessionGen);
        CloseCurrent(reason);
    }

    private void CloseCurrent(string? reason)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch { }

        var t = Interlocked.Exchange(ref _rumbleTimer, null);
        try { t?.Dispose(); } catch { }
        var ti = Interlocked.Exchange(ref _impulseTimer, null);
        try { ti?.Dispose(); } catch { }
        _rumbleR = 0;
        _rumbleL = 0;
        _rumbleUntilMs = 0;
        _impulseTestPct = 0;
        _impulseTestUntilMs = 0;
        _gameRumbleL = 0;
        _gameRumbleR = 0;
        _synthRumbleL = 0;
        _synthRumbleR = 0;
        _impulseActiveL = false;
        _impulseActiveR = false;

        var tr = Interlocked.Exchange(ref _transport, null);
        bool wasOpen = tr != null || ActiveDeviceName != null;
        ActiveDeviceName = null;
        ActiveDevicePath = null;
        _btFullUnlocked = false;
        _rxHz = 0;

        if (tr != null)
        {
            Task.Run(() => { try { tr.Dispose(); } catch { } });
        }

        if (wasOpen)
            ConnectionChanged?.Invoke(false, reason);
    }

    private void RequestFlush(bool forceHapticsInit = false)
    {
        if (forceHapticsInit) Interlocked.Exchange(ref _txForceInit, 1);
        if (_transport is not { IsOpen: true }) return;
        if (_txSignal.CurrentCount == 0)
        {
            try { _txSignal.Release(); } catch { }
        }
    }

    private bool IsActiveOutputStreaming()
        => _rumbleR > 0 || _rumbleL > 0 ||
           _impulseTestPct > 0 ||
           _gameRumbleL > 0 || _gameRumbleR > 0 ||
           _synthRumbleL > 0 || _synthRumbleR > 0 ||
           _impulseActiveL || _impulseActiveR;

    private async Task TxLoopAsync(long gen, IDirectDualSenseTransport transport, CancellationToken ct)
    {
        if (transport.IsBluetooth)
            TryUnlockBluetoothFullMode(transport);

        // Initial clean SetHapticsMode init followed by full profile output state
        Interlocked.Exchange(ref _txForceInit, 0);
        FlushOutputState(forceHapticsInit: true);
        try { await Task.Delay(15, ct); } catch (OperationCanceledException) { return; }
        FlushOutputState(forceHapticsInit: false);

        while (!ct.IsCancellationRequested && Volatile.Read(ref _sessionGen) == gen && transport.IsOpen)
        {
            try
            {
                if (IsActiveOutputStreaming())
                    await _txSignal.WaitAsync(20, ct); // 50 Hz smooth refresh while actuators or triggers are active
                else
                    await _txSignal.WaitAsync(ct);

                bool forceInit = Interlocked.Exchange(ref _txForceInit, 0) != 0;
                if (forceInit)
                {
                    FlushOutputState(forceHapticsInit: true);
                    await Task.Delay(15, ct);
                }
                FlushOutputState(forceHapticsInit: false);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private void TryUnlockBluetoothFullMode(IDirectDualSenseTransport transport)
    {
        try
        {
            var feat05 = new byte[Math.Max(41, transport.FeatureReportLength)];
            feat05[0] = 0x05;
            transport.GetFeatureReport(feat05);
        }
        catch { }
    }

    private async Task ReadLoopAsync(long gen, IDirectDualSenseTransport transport, CancellationToken ct)
    {
        var buf = new byte[Math.Max(128, transport.InputReportLength)];
        var secStart = Environment.TickCount64;
        int secCount = 0;
        long lastUnlockRetryMs = secStart;
        int unlockRetries = 5;

        while (!ct.IsCancellationRequested && Volatile.Read(ref _sessionGen) == gen && transport.IsOpen)
        {
            try
            {
                int n = await transport.ReadInputAsync(buf, ct);
                if (n <= 0) break;

                long now = Environment.TickCount64;
                byte reportId = buf[0];

                // Ignore BT mic/audio subreports
                if (transport.IsBluetooth && reportId == 0x31 && n >= 2 && (buf[1] & 0x02) != 0)
                    continue;

                secCount++;
                if (now - secStart >= 1000)
                {
                    _rxHz = (ushort)Math.Clamp(secCount, 0, ushort.MaxValue);
                    secCount = 0;
                    secStart = now;
                }

                if (transport.IsBluetooth && !_btFullUnlocked && reportId == 0x01 && unlockRetries > 0 && now - lastUnlockRetryMs >= 950)
                {
                    unlockRetries--;
                    lastUnlockRetryMs = now;
                    TryUnlockBluetoothFullMode(transport);
                    RequestFlush(forceHapticsInit: true);
                }

                if (TryBuildTelemetry(buf, n, transport.IsBluetooth, out var sample))
                {
                    _lastL2 = sample.L2;
                    _lastR2 = sample.R2;
                    TelemetryReceived?.Invoke(sample);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested && Volatile.Read(ref _sessionGen) == gen)
                {
                    if (Interlocked.CompareExchange(ref _sessionGen, gen + 1, gen) == gen)
                        CloseCurrent($"Direct connection closed: {ex.Message}");
                }
                break;
            }
        }
    }

    private bool TryBuildTelemetry(byte[] buf, int len, bool isBt, out TelemetrySample sample)
    {
        sample = default!;
        byte reportId = buf[0];

        if ((!isBt && reportId == 0x01 && len >= 64) || (isBt && reportId == 0x31 && len >= 65))
        {
            if (isBt && !_btFullUnlocked)
            {
                _btFullUnlocked = true;
                RequestFlush(forceHapticsInit: true);
            }
            int off = isBt ? 2 : 1; // USB 0x01: body @ buf[1..]; BT 0x31: seq @ buf[1], body @ buf[2..]

            short RdI16(int rel) => (short)(buf[off + rel] | (buf[off + rel + 1] << 8));

            bool t0Down = (buf[off + 32] & 0x80) == 0;
            ushort t0X = (ushort)(buf[off + 33] | ((buf[off + 34] & 0x0F) << 8));
            ushort t0Y = (ushort)((buf[off + 34] >> 4) | (buf[off + 35] << 4));
            bool t1Down = (buf[off + 36] & 0x80) == 0;
            ushort t1X = (ushort)(buf[off + 37] | ((buf[off + 38] & 0x0F) << 8));
            ushort t1Y = (ushort)((buf[off + 38] >> 4) | (buf[off + 39] << 4));

            byte bat = (byte)(Math.Min(buf[off + 52] & 0x0F, 10) * 10);
            byte chg = (byte)((buf[off + 52] >> 4) & 0x0F);

            sample = new TelemetrySample(
                FullMode0x31: true,
                Lx: buf[off + 0], Ly: buf[off + 1], Rx: buf[off + 2], Ry: buf[off + 3],
                L2: buf[off + 4], R2: buf[off + 5],
                Btn0: buf[off + 7], Btn1: buf[off + 8], Btn2: buf[off + 9], Btn3: buf[off + 10],
                GyroX: RdI16(15), GyroY: RdI16(17), GyroZ: RdI16(19),
                AccelX: RdI16(21), AccelY: RdI16(23), AccelZ: RdI16(25),
                Touch0Down: t0Down, Touch0X: t0X, Touch0Y: t0Y,
                Touch1Down: t1Down, Touch1X: t1X, Touch1Y: t1Y,
                BatteryPct: bat, ChargingState: chg,
                PeakHapticL: 0, PeakHapticR: 0,
                Mode: 0, Tx0x36: 0, HapticGainPct: 100, MicLedMode: _micLedMode,
                UsbMode: 0, ImpulseMode: 0, ImpulseStrengthPct: 0,
                BtControllerReady: true,
                BtRxHz: _rxHz,
                UsbSpeakerStreaming: false);
            return true;
        }

        if (isBt && reportId == 0x01 && len >= 10)
        {
            sample = new TelemetrySample(
                FullMode0x31: false,
                Lx: buf[1], Ly: buf[2], Rx: buf[3], Ry: buf[4],
                L2: buf[8], R2: buf[9],
                Btn0: buf[5], Btn1: buf[6], Btn2: buf[7], Btn3: 0,
                GyroX: 0, GyroY: 0, GyroZ: 0,
                AccelX: 0, AccelY: 0, AccelZ: 0,
                Touch0Down: false, Touch0X: 0, Touch0Y: 0,
                Touch1Down: false, Touch1X: 0, Touch1Y: 0,
                BatteryPct: 100, ChargingState: 0,
                PeakHapticL: 0, PeakHapticR: 0,
                Mode: 0, Tx0x36: 0, HapticGainPct: 100, MicLedMode: _micLedMode,
                UsbMode: 0, ImpulseMode: 0, ImpulseStrengthPct: 0,
                BtControllerReady: true,
                BtRxHz: _rxHz,
                UsbSpeakerStreaming: false);
            return true;
        }

        return false;
    }

    public void SetLed(byte r, byte g, byte b)
    {
        _ledOverride = true;
        _ledR = r;
        _ledG = g;
        _ledB = b;
        RequestFlush();
    }

    public void SetLedAuto()
    {
        _ledOverride = false;
        RequestFlush();
    }

    public void SetMicLed(byte mode)
    {
        _micLedMode = (byte)Math.Clamp((int)mode, 0, 2);
        RequestFlush();
    }

    public void SetSpeakerVolume(int volPct)
    {
        _speakerVolPct = (byte)Math.Clamp(volPct, 0, 100);
        RequestFlush();
    }

    public void SetSpeakerGain(int gain1to7)
    {
        _speakerGain = (byte)Math.Clamp(gain1to7, 1, 7);
        RequestFlush();
    }

    public void SetTrigger(string side, TriggerPresetKind kind, byte start, byte end, byte force, byte freqHz)
    {
        bool isLeft = side.StartsWith("l", StringComparison.OrdinalIgnoreCase);
        bool isRight = side.StartsWith("r", StringComparison.OrdinalIgnoreCase) || side.StartsWith("b", StringComparison.OrdinalIgnoreCase);
        if (side.StartsWith("b", StringComparison.OrdinalIgnoreCase)) isLeft = true;

        if (kind == TriggerPresetKind.AutoGame)
        {
            if (isRight) { _trigROverride = false; _pendingResetTrigR = true; }
            if (isLeft) { _trigLOverride = false; _pendingResetTrigL = true; }
        }
        else
        {
            var block = TriggerPresets.BuildBlock(kind, start, end, force, freqHz);
            if (isRight) { Array.Copy(block, _trigR, 11); _trigROverride = true; _pendingResetTrigR = false; }
            if (isLeft) { Array.Copy(block, _trigL, 11); _trigLOverride = true; _pendingResetTrigL = false; }
        }
        RequestFlush();
    }

    public void TriggerTestPulse(int r, int l, int ms)
    {
        _rumbleR = (byte)Math.Clamp(r, 0, 255);
        _rumbleL = (byte)Math.Clamp(l, 0, 255);
        int dur = Math.Clamp(ms, 50, 3000);
        _rumbleUntilMs = Environment.TickCount64 + dur;
        RequestFlush();

        _rumbleTimer?.Dispose();
        _rumbleTimer = new Timer(_ =>
        {
            if (Environment.TickCount64 >= _rumbleUntilMs)
            {
                _rumbleR = 0;
                _rumbleL = 0;
                RequestFlush();
                var t = Interlocked.Exchange(ref _rumbleTimer, null);
                try { t?.Dispose(); } catch { }
            }
        }, null, dur + 20, Timeout.Infinite);
    }

    public void TriggerImpulseTest(int pct, int ms)
    {
        _impulseTestPct = (byte)Math.Clamp(pct, 10, 100);
        int dur = Math.Clamp(ms, 50, 3000);
        _impulseTestUntilMs = Environment.TickCount64 + dur;
        RequestFlush();

        _impulseTimer?.Dispose();
        _impulseTimer = new Timer(_ =>
        {
            if (Environment.TickCount64 >= _impulseTestUntilMs)
            {
                _impulseTestPct = 0;
                RequestFlush();
                var ti = Interlocked.Exchange(ref _impulseTimer, null);
                try { ti?.Dispose(); } catch { }
            }
        }, null, dur + 20, Timeout.Infinite);
    }

    public void SetImpulseConfig(int impulseMode, int impulseStrengthPct)
    {
        _impulseMode = Math.Clamp(impulseMode, 0, 2);
        _impulseStrengthPct = Math.Clamp(impulseStrengthPct, 0, 100);
        RequestFlush();
    }

    public void SetAudioHapticsMode(int mode)
    {
        _audioHapticsMode = Math.Clamp(mode, 0, 2);
        if (_audioHapticsMode == 0)
        {
            _synthRumbleL = 0;
            _synthRumbleR = 0;
        }
        RequestFlush();
    }

    public void SetAudioGameFocused(bool inGame)
    {
        if (_audioGameFocused == inGame) return;
        _audioGameFocused = inGame;
        if (_audioHapticsMode == 1 && !inGame)
        {
            _synthRumbleL = 0;
            _synthRumbleR = 0;
            RequestFlush();
        }
    }

    public void SetAudioSynthRumble(byte left, byte right)
    {
        if (_audioHapticsMode == 0)
        {
            left = 0;
            right = 0;
        }
        if (Math.Abs(left - _synthRumbleL) < 2 &&
            Math.Abs(right - _synthRumbleR) < 2 &&
            (left == 0) == (_synthRumbleL == 0) &&
            (right == 0) == (_synthRumbleR == 0))
            return;
        _synthRumbleL = left;
        _synthRumbleR = right;
        RequestFlush();
    }

    public void SetGameRumble(byte leftHeavy, byte rightLight)
    {
        if ((leftHeavy | rightLight) != 0)
            Volatile.Write(ref _lastGameRumbleMs, Environment.TickCount64);
        if (_gameRumbleL == leftHeavy && _gameRumbleR == rightLight)
            return;
        _gameRumbleL = leftHeavy;
        _gameRumbleR = rightLight;
        RequestFlush();
    }

    private void ComputeDynamicImpulsePct(byte driveL, byte driveR, long nowMs, out byte outLPct, out byte outRPct)
    {
        if (_impulseTestPct > 0 && nowMs < _impulseTestUntilMs)
        {
            outLPct = _impulseTestPct;
            outRPct = _impulseTestPct;
            return;
        }

        if (_impulseMode == 0 || _impulseStrengthPct <= 0 || (driveL | driveR) == 0)
        {
            outLPct = 0;
            outRPct = 0;
            return;
        }

        byte rawL = Math.Max(driveL, (byte)(driveR * 3 / 4));
        byte rawR = Math.Max(driveR, (byte)(driveL * 3 / 4));

        byte ScaleSide(byte raw, byte pullDepth)
        {
            if (raw < 10) return 0;
            int pct = (raw * 100 + 127) / 255;
            pct = (pct * _impulseStrengthPct + 50) / 100;
            if (_impulseMode == 2)
            {
                if (pullDepth < 20) return 0;
                int pullScale = 35 + ((pullDepth - 20) * 65 / 235);
                pct = (pct * pullScale + 50) / 100;
            }
            return (byte)Math.Clamp(pct, 12, 100);
        }

        outLPct = ScaleSide(rawL, _lastL2);
        outRPct = ScaleSide(rawR, _lastR2);
    }

    private static void WriteImpulseTriggerEffect(Span<byte> dst, int pct)
    {
        dst.Clear();
        if (pct <= 0)
        {
            dst[0] = 0x05; // Reset / Off
            return;
        }
        int fp = Math.Clamp((pct * 7 + 99) / 100, 1, 7);
        byte freq = (byte)Math.Clamp(18 + pct * 38 / 100, 18, 56);
        uint packed30 = 0;
        for (int z = 0; z < 10; z++)
            packed30 |= (uint)(fp & 0x07) << (z * 3);

        dst[0] = 0x26; // Official DualSense Vibration trigger mode
        dst[1] = 0xFF; // Zones 0..7 enabled
        dst[2] = 0x03; // Zones 8..9 enabled
        dst[3] = (byte)(packed30 & 0xFF);
        dst[4] = (byte)((packed30 >> 8) & 0xFF);
        dst[5] = (byte)((packed30 >> 16) & 0xFF);
        dst[6] = (byte)((packed30 >> 24) & 0xFF);
        dst[9] = freq;
    }

    private void FlushOutputState(bool forceHapticsInit = false)
    {
        var transport = _transport;
        if (transport is not { IsOpen: true }) return;

        long nowMs = Environment.TickCount64;
        if ((_rumbleR | _rumbleL) != 0 && nowMs >= _rumbleUntilMs)
        {
            _rumbleR = 0;
            _rumbleL = 0;
        }
        if (_impulseTestPct != 0 && nowMs >= _impulseTestUntilMs)
            _impulseTestPct = 0;

        bool recentGameRumble = (nowMs - Volatile.Read(ref _lastGameRumbleMs)) < 1200;
        bool allowSynth = _audioHapticsMode != 0 && !recentGameRumble && (_audioHapticsMode == 2 || _audioGameFocused);
        byte synthL = allowSynth ? _synthRumbleL : (byte)0;
        byte synthR = allowSynth ? _synthRumbleR : (byte)0;

        byte effL = Math.Max(_rumbleL, Math.Max(_gameRumbleL, synthL));
        byte effR = Math.Max(_rumbleR, Math.Max(_gameRumbleR, synthR));

        Span<byte> p = stackalloc byte[47];
        p.Clear();

        if (forceHapticsInit)
        {
            // ds5-untethered SetHapticsMode: PowerSaveControl | HapticsLowPass | MotorPowerControl (0x62), p[9]=0, p[36]=0
            p[1] |= 0x62;
        }
        else if ((effR | effL) != 0)
        {
            p[0] |= 0x03; // CompatibleVibration | HapticsSelect
            p[2] = effR;
            p[3] = effL;
            p[38] |= 0x04; // EnableImprovedRumbleEmulation
        }
        else
        {
            p[0] = (byte)((p[0] | 0x01) & ~0x02);
        }

        byte spkVol = (byte)((_speakerVolPct * 0x64 + 50) / 100);
        p[0] |= 0x10 | 0x20 | 0x80;
        p[1] |= 0x01 | 0x80;
        p[4] = 0x7F;
        p[5] = spkVol;
        p[7] = 0x30; // OutputPathSpeaker
        p[8] = _micLedMode;
        p[37] = (byte)(_speakerGain & 0x07);

        ComputeDynamicImpulsePct(_gameRumbleL, _gameRumbleR, nowMs, out byte impLPct, out byte impRPct);

        if (_trigROverride)
        {
            p[0] |= 0x04;
            _trigR.AsSpan().CopyTo(p.Slice(10, 11));
            _impulseActiveR = false;
        }
        else if (impRPct > 0)
        {
            _impulseActiveR = true;
            p[0] |= 0x04;
            WriteImpulseTriggerEffect(p.Slice(10, 11), impRPct);
        }
        else if (_pendingResetTrigR || _impulseActiveR)
        {
            _pendingResetTrigR = false;
            _impulseActiveR = false;
            p[0] |= 0x04;
            p[10] = 0x05;
        }

        if (_trigLOverride)
        {
            p[0] |= 0x08;
            _trigL.AsSpan().CopyTo(p.Slice(21, 11));
            _impulseActiveL = false;
        }
        else if (impLPct > 0)
        {
            _impulseActiveL = true;
            p[0] |= 0x08;
            WriteImpulseTriggerEffect(p.Slice(21, 11), impLPct);
        }
        else if (_pendingResetTrigL || _impulseActiveL)
        {
            _pendingResetTrigL = false;
            _impulseActiveL = false;
            p[0] |= 0x08;
            p[21] = 0x05;
        }

        if (_ledOverride)
        {
            p[1] |= 0x04;
            p[44] = _ledR;
            p[45] = _ledG;
            p[46] = _ledB;
        }

        lock (_txLock)
        {
            if (transport.IsBluetooth)
            {
                const int rptLen = 78; // Report ID 0x31 over BT HID must stay exact 78 bytes (never pad to 547)
                var rpt = new byte[rptLen];
                rpt[0] = 0x31;
                rpt[1] = (byte)((_btSeq++ & 0x0F) << 4);
                rpt[2] = 0x10;
                p.CopyTo(rpt.AsSpan(3, 47));
                WriteBtReportCrc(rpt, rptLen);
                transport.WriteOutputReport(rpt);
            }
            else
            {
                int rptLen = Math.Max(48, transport.OutputReportLength);
                var rpt = new byte[rptLen];
                rpt[0] = 0x02;
                p.CopyTo(rpt.AsSpan(1, 47));
                transport.WriteOutputReport(rpt);
            }
        }
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static void WriteBtReportCrc(byte[] report, int reportLen)
    {
        if (reportLen < 4 || report.Length < reportLen) return;
        uint crc = ~0xEADA2D49u; // CRC32({0xA2})
        for (int i = 0; i < reportLen - 4; i++)
            crc = (crc >> 8) ^ Crc32Table[(crc ^ report[i]) & 0xFF];
        crc = ~crc;
        report[reportLen - 4] = (byte)(crc & 0xFF);
        report[reportLen - 3] = (byte)((crc >> 8) & 0xFF);
        report[reportLen - 2] = (byte)((crc >> 16) & 0xFF);
        report[reportLen - 1] = (byte)((crc >> 24) & 0xFF);
    }

    public void Dispose() => Disconnect("Closing");
}
