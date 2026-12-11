using System.Runtime.InteropServices;
using SensaDS5Control.Core;

namespace SensaDS5Control.Platform.Windows;

/// Real-time WASAPI loopback audio-to-haptics synthesizer for BT & USB Wired DualSense controllers.
public sealed class WindowsAudioHapticsService : IAudioHapticsService
{
    private const int CLSCTX_ALL = 0x17;
    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private volatile bool _enabled = true;
    private volatile int _gainPct = 100;
    private volatile bool _disposed;

    private static readonly sbyte[] ZeroPcm64 = new sbyte[64];
    public event Action<AudioHapticBlock>? HapticBlockReady;

    public void SetConfig(bool enabled, int gainPct)
    {
        _enabled = enabled;
        _gainPct = Math.Clamp(gainPct, 20, 250);
        if (!enabled)
            HapticBlockReady?.Invoke(new AudioHapticBlock(ZeroPcm64, 0, 0, 0.0, 0.0));
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _worker != null) return;
            var cts = new CancellationTokenSource();
            _cts = cts;
            var thread = new Thread(() => CaptureLoop(cts.Token))
            {
                IsBackground = true,
                Name = "SensaAudioHaptics"
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _worker = thread;
            thread.Start();
        }
    }

    public void Stop()
    {
        Thread? worker;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            worker = _worker;
            _worker = null;
        }
        try { cts?.Cancel(); } catch { }
        try { worker?.Join(600); } catch { }
        try { cts?.Dispose(); } catch { }
        HapticBlockReady?.Invoke(new AudioHapticBlock(ZeroPcm64, 0, 0, 0.0, 0.0));
    }

    private void CaptureLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_enabled)
            {
                if (ct.WaitHandle.WaitOne(80)) break;
                continue;
            }

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            nint pMixFormat = nint.Zero;

            try
            {
                var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null) break;
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device) != 0 || device == null)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }

                string initialDeviceId = "";
                try { device.GetId(out initialDeviceId); } catch { }

                var iidClient = IID_IAudioClient;
                if (device.Activate(ref iidClient, CLSCTX_ALL, nint.Zero, out object clientObj) != 0)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }
                audioClient = (IAudioClient)clientObj;

                if (audioClient.GetMixFormat(out pMixFormat) != 0 || pMixFormat == nint.Zero)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }

                ushort formatTag = (ushort)Marshal.ReadInt16(pMixFormat, 0);
                ushort channels = (ushort)Marshal.ReadInt16(pMixFormat, 2);
                uint sampleRate = (uint)Marshal.ReadInt32(pMixFormat, 4);
                ushort blockAlign = (ushort)Marshal.ReadInt16(pMixFormat, 12);
                ushort bitsPerSample = (ushort)Marshal.ReadInt16(pMixFormat, 14);
                ushort cbSize = (ushort)Marshal.ReadInt16(pMixFormat, 16);

                bool isFloat = formatTag == 3;
                if (formatTag == 0xFFFE && cbSize >= 22)
                {
                    var subBytes = new byte[16];
                    Marshal.Copy(pMixFormat + 24, subBytes, 0, 16);
                    isFloat = new Guid(subBytes) == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }

                long hnsBufferDuration = 400_000; // 40 ms
                int initHr = audioClient.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_LOOPBACK,
                    hnsBufferDuration,
                    0,
                    pMixFormat,
                    nint.Zero);

                if (initHr != 0)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }

                var iidCapture = IID_IAudioCaptureClient;
                if (audioClient.GetService(ref iidCapture, out object capObj) != 0)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }
                captureClient = (IAudioCaptureClient)capObj;

                if (audioClient.Start() != 0)
                {
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }

                var dsp = new LoopbackHapticDsp(Math.Max(8000u, sampleRate));
                byte[] scratch = new byte[8192];
                long lastEndpointCheck = Environment.TickCount64;
                byte lastSentL = 255, lastSentR = 255;

                while (!ct.IsCancellationRequested)
                {
                    if (!_enabled)
                    {
                        HapticBlockReady?.Invoke(new AudioHapticBlock(ZeroPcm64, 0, 0, 0.0, 0.0));
                        break;
                    }

                    long now = Environment.TickCount64;
                    if (now - lastEndpointCheck >= 2000)
                    {
                        lastEndpointCheck = now;
                        try
                        {
                            if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var curDev) == 0 && curDev != null)
                            {
                                string curId = "";
                                try { curDev.GetId(out curId); } catch { }
                                Marshal.ReleaseComObject(curDev);
                                if (!string.IsNullOrEmpty(curId) && !string.Equals(curId, initialDeviceId, StringComparison.OrdinalIgnoreCase))
                                    break; // Default audio device changed; rebind cleanly
                            }
                        }
                        catch { }
                    }

                    int hrNext = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hrNext == AUDCLNT_E_DEVICE_INVALIDATED || hrNext < 0)
                        break;

                    if (packetFrames == 0)
                    {
                        dsp.TickSilence();
                        var (sl, sr, pl, pr) = dsp.ComputeOutput(_gainPct);
                        if (sl != lastSentL || sr != lastSentR)
                        {
                            lastSentL = sl; lastSentR = sr;
                            HapticBlockReady?.Invoke(new AudioHapticBlock(ZeroPcm64, sl, sr, pl, pr));
                        }
                        if (ct.WaitHandle.WaitOne(8)) break;
                        continue;
                    }

                    while (!ct.IsCancellationRequested && packetFrames > 0)
                    {
                        int hrBuf = captureClient.GetBuffer(out nint pData, out uint numFrames, out uint flags, out _, out _);
                        if (hrBuf < 0) break;

                        try
                        {
                            if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || pData == nint.Zero || numFrames == 0)
                            {
                                dsp.TickSilence();
                            }
                            else
                            {
                                int byteCount = (int)Math.Min((long)numFrames * blockAlign, int.MaxValue);
                                if (scratch.Length < byteCount)
                                    scratch = new byte[byteCount];
                                Marshal.Copy(pData, scratch, 0, byteCount);
                                dsp.ProcessBuffer(scratch, (int)numFrames, channels, bitsPerSample, isFloat, _gainPct);
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }

                        if (captureClient.GetNextPacketSize(out packetFrames) < 0)
                            break;
                    }

                    var (outL, outR, peakL, peakR) = dsp.ComputeOutput(_gainPct);
                    var pcm = dsp.TakePcmBlock();
                    if (outL != lastSentL || outR != lastSentR || outL > 0 || outR > 0 || !ReferenceEquals(pcm, ZeroPcm64))
                    {
                        lastSentL = outL; lastSentR = outR;
                        HapticBlockReady?.Invoke(new AudioHapticBlock(pcm, outL, outR, peakL, peakR));
                    }

                    if (ct.WaitHandle.WaitOne(8)) break;
                }

                try { audioClient.Stop(); } catch { }
            }
            catch
            {
                if (ct.WaitHandle.WaitOne(400)) break;
            }
            finally
            {
                if (pMixFormat != nint.Zero) Marshal.FreeCoTaskMem(pMixFormat);
                if (captureClient != null) Marshal.ReleaseComObject(captureClient);
                if (audioClient != null) Marshal.ReleaseComObject(audioClient);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    /// Dual-channel bass + transient impact envelope follower calibrated for DualSense motor actuators.
    private sealed class LoopbackHapticDsp
    {
        private readonly float _lpBassAlpha;
        private readonly float _lpPunchAlpha;
        private readonly float _lpHaptic1kAlpha;
        private readonly float _resampleStep;
        private float _dcPrevInL, _dcPrevOutL;
        private float _dcPrevInR, _dcPrevOutR;
        private float _lpBassL, _lpBassR;
        private float _lpPunchL, _lpPunchR;
        private float _hpfL, _hpfR;
        private float _hapticLpf1L, _hapticLpf2L;
        private float _hapticLpf1R, _hapticLpf2R;
        private float _resamplePhase;
        private readonly float[] _buildingL = new float[32];
        private readonly float[] _buildingR = new float[32];
        private int _buildingIdx;
        private readonly sbyte[] _readyPcm = new sbyte[64];
        private bool _readyPcmValid;
        private float _envL, _envR;
        private float _slowEnvL, _slowEnvR;
        private float _refPeak = 0.08f;
        private float _hapticEnvL, _hapticEnvR;
        private float _hapticRefPeak = 0.032f;
        private float _smoothOutL, _smoothOutR;
        private float _smoothHapticL, _smoothHapticR;

        public LoopbackHapticDsp(uint sampleRate)
        {
            float sr = Math.Max(8000f, sampleRate);
            _lpBassAlpha = 1f - MathF.Exp(-2f * MathF.PI * 100f / sr);
            _lpPunchAlpha = 1f - MathF.Exp(-2f * MathF.PI * 300f / sr);
            _lpHaptic1kAlpha = 1f - MathF.Exp(-2f * MathF.PI * 1000f / sr);
            _resampleStep = 3000f / sr;
        }

        public sbyte[] TakePcmBlock()
        {
            if (!_readyPcmValid) return ZeroPcm64;
            _readyPcmValid = false;
            float hPeak = MathF.Max(_hapticEnvL, _hapticEnvR);
            if (hPeak <= 0.0035f) return ZeroPcm64;
            var copy = new sbyte[64];
            Buffer.BlockCopy(_readyPcm, 0, copy, 0, 64);
            return copy;
        }

        public void TickSilence()
        {
            _envL *= 0.72f;
            _envR *= 0.72f;
            _hapticEnvL *= 0.72f;
            _hapticEnvR *= 0.72f;
            _slowEnvL *= 0.94f;
            _slowEnvR *= 0.94f;
            _refPeak = MathF.Max(0.06f, _refPeak * 0.996f);
            _hapticRefPeak = MathF.Max(0.032f, _hapticRefPeak * 0.995f);
        }

        public void ProcessBuffer(byte[] data, int frames, int channels, int bitsPerSample, bool isFloat, int gainPct)
        {
            if (frames <= 0 || channels <= 0) return;

            float peakL = 0f, peakR = 0f;
            double sumSqL = 0, sumSqR = 0;
            double hapSumSqL = 0, hapSumSqR = 0;
            float transL = 0f, transR = 0f;

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0) return;
            int stride = channels * bytesPerSample;

            for (int i = 0; i < frames; i++)
            {
                int baseOff = i * stride;
                if (baseOff + stride > data.Length) break;

                float sL = ReadSample(data, baseOff, bitsPerSample, isFloat);
                float sR = channels >= 2 ? ReadSample(data, baseOff + bytesPerSample, bitsPerSample, isFloat) : sL;

                // Fold LFE/Center slightly if surround format
                if (channels >= 6)
                {
                    float center = ReadSample(data, baseOff + 2 * bytesPerSample, bitsPerSample, isFloat);
                    float lfe = ReadSample(data, baseOff + 3 * bytesPerSample, bitsPerSample, isFloat);
                    sL = Math.Clamp(sL + 0.35f * center + 0.6f * lfe, -1f, 1f);
                    sR = Math.Clamp(sR + 0.35f * center + 0.6f * lfe, -1f, 1f);
                }

                // DC blocker
                float dcL = sL - _dcPrevInL + 0.995f * _dcPrevOutL;
                _dcPrevInL = sL; _dcPrevOutL = dcL;
                float dcR = sR - _dcPrevInR + 0.995f * _dcPrevOutR;
                _dcPrevInR = sR; _dcPrevOutR = dcR;

                _lpBassL += _lpBassAlpha * (dcL - _lpBassL);
                _lpBassR += _lpBassAlpha * (dcR - _lpBassR);
                _lpPunchL += _lpPunchAlpha * (dcL - _lpPunchL);
                _lpPunchR += _lpPunchAlpha * (dcR - _lpPunchR);

                float aBassL = MathF.Abs(_lpBassL);
                float aBassR = MathF.Abs(_lpBassR);
                sumSqL += _lpBassL * _lpBassL;
                sumSqR += _lpBassR * _lpBassR;
                if (aBassL > peakL) peakL = aBassL;
                if (aBassR > peakR) peakR = aBassR;

                float midL = MathF.Abs(_lpPunchL - _lpBassL);
                float midR = MathF.Abs(_lpPunchR - _lpBassR);
                _slowEnvL += 0.0015f * (midL - _slowEnvL);
                _slowEnvR += 0.0015f * (midR - _slowEnvR);
                float tL = MathF.Max(0f, midL - _slowEnvL * 1.35f);
                float tR = MathF.Max(0f, midR - _slowEnvR * 1.35f);
                if (tL > transL) transL = tL;
                if (tR > transR) transR = tR;

                // 2-stage 1000 Hz IIR low-pass -> 3 kHz VCA PCM waveform (matching DualSense 0x36 DSP)
                _hapticLpf1L += _lpHaptic1kAlpha * (dcL - _hapticLpf1L);
                _hapticLpf2L += _lpHaptic1kAlpha * (_hapticLpf1L - _hapticLpf2L);
                _hapticLpf1R += _lpHaptic1kAlpha * (dcR - _hapticLpf1R);
                _hapticLpf2R += _lpHaptic1kAlpha * (_hapticLpf1R - _hapticLpf2R);
                _hpfL += 0.004f * (_hapticLpf2L - _hpfL);
                _hpfR += 0.004f * (_hapticLpf2R - _hpfR);
                float bpL = _hapticLpf2L - _hpfL;
                float bpR = _hapticLpf2R - _hpfR;
                hapSumSqL += bpL * bpL;
                hapSumSqR += bpR * bpR;

                _resamplePhase += _resampleStep;
                if (_resamplePhase >= 1f)
                {
                    _resamplePhase -= 1f;
                    _buildingL[_buildingIdx] = bpL;
                    _buildingR[_buildingIdx] = bpR;
                    _buildingIdx++;
                    if (_buildingIdx >= 32)
                    {
                        // Adaptive boost so quiet precision games (e.g. Control Resonant 1..10% cues) feel tactile on 0x36 VCA
                        float dynScale = Math.Clamp(0.08f / MathF.Max(0.025f, _hapticRefPeak), 1.4f, 3.6f);
                        float gain = (gainPct / 100f) * dynScale;
                        for (int k = 0; k < 32; k++)
                        {
                            _readyPcm[k * 2] = (sbyte)Math.Clamp((int)MathF.Round(MathF.Tanh(_buildingL[k] * gain) * 127f), -127, 127);
                            _readyPcm[k * 2 + 1] = (sbyte)Math.Clamp((int)MathF.Round(MathF.Tanh(_buildingR[k] * gain) * 127f), -127, 127);
                        }
                        _readyPcmValid = true;
                        _buildingIdx = 0;
                    }
                }
            }

            float rmsL = MathF.Sqrt((float)(sumSqL / frames));
            float rmsR = MathF.Sqrt((float)(sumSqR / frames));
            float rawL = rmsL * 0.75f + transL * 0.85f;
            float rawR = rmsR * 0.75f + transR * 0.85f;

            _envL = rawL > _envL ? _envL + 0.65f * (rawL - _envL) : _envL + 0.35f * (rawL - _envL);
            _envR = rawR > _envR ? _envR + 0.65f * (rawR - _envR) : _envR + 0.35f * (rawR - _envR);

            float maxEnv = MathF.Max(_envL, _envR);
            if (maxEnv > _refPeak)
                _refPeak = MathF.Min(0.75f, _refPeak + 0.25f * (maxEnv - _refPeak));
            else
                _refPeak = MathF.Max(0.06f, _refPeak * 0.996f);

            float hapRmsL = MathF.Sqrt((float)(hapSumSqL / frames));
            float hapRmsR = MathF.Sqrt((float)(hapSumSqR / frames));
            _hapticEnvL = hapRmsL > _hapticEnvL ? _hapticEnvL + 0.70f * (hapRmsL - _hapticEnvL) : _hapticEnvL + 0.30f * (hapRmsL - _hapticEnvL);
            _hapticEnvR = hapRmsR > _hapticEnvR ? _hapticEnvR + 0.70f * (hapRmsR - _hapticEnvR) : _hapticEnvR + 0.30f * (hapRmsR - _hapticEnvR);

            float maxHap = MathF.Max(_hapticEnvL, _hapticEnvR);
            if (maxHap > _hapticRefPeak)
                _hapticRefPeak = MathF.Min(0.55f, _hapticRefPeak + 0.22f * (maxHap - _hapticRefPeak));
            else
                _hapticRefPeak = MathF.Max(0.032f, _hapticRefPeak * 0.995f);
        }

        public (byte L, byte R, double PeakL, double PeakR) ComputeOutput(int gainPct)
        {
            const float MotorFloor = 0.010f;
            const float HapticFloor = 0.0035f;
            float gain = gainPct / 100f;

            float NormMotor(float env)
            {
                if (env <= MotorFloor) return 0f;
                float n = (env - MotorFloor) / MathF.Max(0.035f, _refPeak - MotorFloor);
                return Math.Clamp(n * gain, 0f, 1f);
            }

            float NormHaptic(float env)
            {
                if (env <= HapticFloor) return 0f;
                float n = (env - HapticFloor) / MathF.Max(0.020f, _hapticRefPeak - HapticFloor);
                return Math.Clamp(n * gain, 0f, 1f);
            }

            float targetL = NormMotor(_envL);
            float targetR = NormMotor(_envR);
            _smoothOutL = targetL > _smoothOutL ? _smoothOutL + 0.65f * (targetL - _smoothOutL) : _smoothOutL * 0.62f;
            _smoothOutR = targetR > _smoothOutR ? _smoothOutR + 0.65f * (targetR - _smoothOutR) : _smoothOutR * 0.62f;
            if (_smoothOutL < 0.04f) _smoothOutL = 0f;
            if (_smoothOutR < 0.04f) _smoothOutR = 0f;

            float hTargetL = NormHaptic(_hapticEnvL);
            float hTargetR = NormHaptic(_hapticEnvR);
            _smoothHapticL = hTargetL > _smoothHapticL ? _smoothHapticL + 0.70f * (hTargetL - _smoothHapticL) : _smoothHapticL * 0.65f;
            _smoothHapticR = hTargetR > _smoothHapticR ? _smoothHapticR + 0.70f * (hTargetR - _smoothHapticR) : _smoothHapticR * 0.65f;
            if (_smoothHapticL < 0.015f) _smoothHapticL = 0f;
            if (_smoothHapticR < 0.015f) _smoothHapticR = 0f;

            byte bL = _smoothOutL <= 0f ? (byte)0 : (byte)Math.Clamp((int)MathF.Round(MathF.Pow(_smoothOutL, 0.95f) * 215f), 16, 255);
            byte bR = _smoothOutR <= 0f ? (byte)0 : (byte)Math.Clamp((int)MathF.Round(MathF.Pow(_smoothOutR, 0.95f) * 215f), 16, 255);
            return (bL, bR, Math.Clamp(_smoothHapticL * 100.0, 0.0, 100.0), Math.Clamp(_smoothHapticR * 100.0, 0.0, 100.0));
        }

        private static float ReadSample(byte[] buf, int off, int bits, bool isFloat)
        {
            if (isFloat && bits == 32)
                return BitConverter.ToSingle(buf, off);
            if (!isFloat && bits == 16)
                return BitConverter.ToInt16(buf, off) / 32768f;
            if (!isFloat && bits == 24)
            {
                int s = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
                return s / 8388608f;
            }
            if (!isFloat && bits == 32)
                return BitConverter.ToInt32(buf, off) / 2147483648f;
            return 0f;
        }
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
        int OpenPropertyStore(int stgmAccess, out nint ppProperties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, nint pFormat, nint audioSessionGuid);
        int GetBufferSize(out uint pNumBufferFrames);
        int GetStreamLatency(out long phnsLatency);
        int GetCurrentPadding(out uint pNumPaddingFrames);
        int IsFormatSupported(int shareMode, nint pFormat, out nint ppClosestMatch);
        int GetMixFormat(out nint ppDeviceFormat);
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(nint eventHandle);
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        int GetBuffer(out nint ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        int ReleaseBuffer(uint numFramesRead);
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
