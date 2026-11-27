#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.Contracts;

namespace Sill.Core.Media;

/// <summary>
/// Dedicated MTA WASAPI shared-mode loopback spectrum analyzer with dynamic default render endpoint following
/// (IMMDeviceNotificationClient) and strict demand gating (IAudioClient::Stop + 0% idle CPU when inactive).
/// </summary>
public sealed unsafe class WasapiSpectrumAnalyzer : ISpectrumAnalyzer
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const uint CLSCTX_ALL = 0x17;
    private const int EDataFlow_eRender = 0;
    private const int ERole_eConsole = 0;
    private const int ERole_eMultimedia = 1;

    private const ushort WAVE_FORMAT_PCM = 0x0001;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IMMDeviceNotificationClient = new("7991EEC9-7E89-4D85-8390-6C703CEC60C0");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    private static readonly void** NotificationClientVtbl = CreateNotificationClientVtbl();

    private readonly object _lifecycleLock = new();
    private readonly AutoResetEvent _controlEvent = new(false);
    private readonly AutoResetEvent _sampleEvent = new(false);
    private readonly SpscFloatRingBuffer _ringBuffer = new(8192);
    private readonly SpectrumDsp _dsp = new();
    private readonly Thread _mtaThread;

    private volatile bool _desiredActive;
    private volatile int _desiredBandCount = 5;
    private volatile bool _endpointInvalidated;
    private volatile bool _disposed;
    private int _eventsClosed;

    public WasapiSpectrumAnalyzer()
    {
        _mtaThread = new Thread(RunCaptureLoop)
        {
            Name = "Sill.WasapiSpectrum",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _mtaThread.SetApartmentState(ApartmentState.MTA);
        _mtaThread.Start();
    }

    public event Action<SpectrumFrame>? Changed;

    public void Configure(bool active, int bandCount)
    {
        int clampedBands = SpectrumDsp.ClampBandCount(bandCount);
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            bool changed = (_desiredActive != active) || (_desiredBandCount != clampedBands);
            _desiredActive = active;
            _desiredBandCount = clampedBands;

            if (changed)
            {
                _controlEvent.Set();
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _desiredActive = false;
            _controlEvent.Set();
        }

        if (Thread.CurrentThread != _mtaThread && _mtaThread.Join(millisecondsTimeout: 1000))
        {
            // Worker has exited and DisposeCapturePipeline in RunCaptureLoop.finally has completed
            CloseWaitHandlesOnce();
        }
    }

    private void OnEndpointChangedFromCom()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _endpointInvalidated = true;
            if (_desiredActive)
            {
                _controlEvent.Set();
            }
        }
    }

    private void CloseWaitHandlesOnce()
    {
        if (Interlocked.Exchange(ref _eventsClosed, 1) == 0)
        {
            try { _controlEvent.Dispose(); } catch { }
            try { _sampleEvent.Dispose(); } catch { }
        }
    }

    private void RunCaptureLoop()
    {
        void* enumerator = null;
        NativeNotificationClient* notifyClient = null;
        CapturePipeline pipeline = default;

        float[] windowScratch = new float[SpectrumDsp.FftSize];
        float[] monoScratch = new float[4096];
        WaitHandle[] activeWaits = [_controlEvent, _sampleEvent];

        bool currentlyStreaming = false;
        long lastFrameQpc = Stopwatch.GetTimestamp();
        bool silentSettled = true;

        try
        {
            Guid clsidEnum = CLSID_MMDeviceEnumerator;
            Guid iidEnum = IID_IMMDeviceEnumerator;
            int hr = CoCreateInstance(&clsidEnum, null, CLSCTX_ALL, &iidEnum, &enumerator);
            if (hr >= 0 && enumerator != null)
            {
                notifyClient = CreateNativeNotificationClient(this);
                // IMMDeviceEnumerator::RegisterEndpointNotificationCallback is vtable slot 6
                var registerCb = (delegate* unmanaged[Stdcall]<void*, void*, int>)(*(void***)enumerator)[6];
                registerCb(enumerator, notifyClient);
            }

            while (!_disposed)
            {
                if (!_desiredActive)
                {
                    if (currentlyStreaming || pipeline.IsInitialized)
                    {
                        DisposeCapturePipeline(ref pipeline);
                        currentlyStreaming = false;
                        _ringBuffer.Clear();
                        _dsp.Reset();
                        EmitFrameSafe(SpectrumFrame.Silent(_desiredBandCount));
                        silentSettled = true;
                    }

                    // Strict 0.00% CPU idle gate: sleep indefinitely until Configure(true, ...) or Dispose()!
                    _controlEvent.WaitOne(Timeout.Infinite);
                    lastFrameQpc = Stopwatch.GetTimestamp();
                    continue;
                }

                // Active mode requested: ensure valid WASAPI loopback pipeline on current default render endpoint
                if (_endpointInvalidated || !pipeline.IsInitialized)
                {
                    _endpointInvalidated = false;
                    currentlyStreaming = false;
                    DisposeCapturePipeline(ref pipeline);
                    _ringBuffer.Clear();
                    _dsp.Reset();

                    if (enumerator == null || !TryOpenDefaultLoopback(enumerator, _sampleEvent.SafeWaitHandle.DangerousGetHandle(), out pipeline))
                    {
                        // No audio endpoint plugged in or transient driver reset -> back off 500ms without spinning
                        _controlEvent.WaitOne(500);
                        continue;
                    }
                }

                if (!currentlyStreaming)
                {
                    // IAudioClient::Start is vtable slot 10
                    var startFn = (delegate* unmanaged[Stdcall]<void*, int>)(*(void***)pipeline.AudioClient)[10];
                    int startHr = startFn(pipeline.AudioClient);
                    if (startHr < 0)
                    {
                        _endpointInvalidated = true;
                        _controlEvent.WaitOne(250);
                        continue;
                    }

                    currentlyStreaming = true;
                    lastFrameQpc = Stopwatch.GetTimestamp();
                }

                int waitMs = pipeline.UsesEventCallback ? 22 : 12;
                WaitHandle.WaitAny(activeWaits, waitMs);

                if (_disposed || !_desiredActive || _endpointInvalidated)
                {
                    continue;
                }

                if (!DrainCapturePackets(ref pipeline, monoScratch, out bool hadNonSilentAudio))
                {
                    // AUDCLNT_E_DEVICE_INVALIDATED or stream error -> follow new default endpoint seamlessly
                    _endpointInvalidated = true;
                    continue;
                }

                long nowQpc = Stopwatch.GetTimestamp();
                float dtSec = (float)((nowQpc - lastFrameQpc) / (double)Stopwatch.Frequency);

                if (_ringBuffer.TryReadSlidingWindow(windowScratch, SpectrumDsp.HopSize))
                {
                    lastFrameQpc = nowQpc;
                    SpectrumFrame frame = _dsp.ProcessWindow(
                        windowScratch,
                        pipeline.SampleRate,
                        _desiredBandCount,
                        Math.Max(dtSec, 0.004f),
                        nowQpc);

                    silentSettled = IsZeroFrame(in frame);
                    EmitFrameSafe(frame);
                }
                else if (!hadNonSilentAudio && !silentSettled && dtSec >= 0.016f)
                {
                    // Endpoint paused writing buffers (digital silence): smoothly decay bars with 150ms release
                    lastFrameQpc = nowQpc;
                    SpectrumFrame decayed = _dsp.DecaySilence(_desiredBandCount, dtSec, nowQpc);
                    silentSettled = IsZeroFrame(in decayed);
                    EmitFrameSafe(decayed);
                }
            }
        }
        catch
        {
            // Suppress unexpected native audio teardown faults
        }
        finally
        {
            DisposeCapturePipeline(ref pipeline);

            if (enumerator != null && notifyClient != null)
            {
                // IMMDeviceEnumerator::UnregisterEndpointNotificationCallback is vtable slot 7
                var unregisterCb = (delegate* unmanaged[Stdcall]<void*, void*, int>)(*(void***)enumerator)[7];
                unregisterCb(enumerator, notifyClient);
            }

            if (notifyClient != null)
            {
                ReleaseNotificationClient(notifyClient);
            }

            if (enumerator != null)
            {
                ReleaseCom(enumerator);
            }

            if (_disposed)
            {
                CloseWaitHandlesOnce();
            }
        }
    }

    private bool DrainCapturePackets(ref CapturePipeline pipeline, float[] monoScratch, out bool hadNonSilentAudio)
    {
        hadNonSilentAudio = false;
        void* capture = pipeline.CaptureClient;
        if (capture == null)
        {
            return false;
        }

        // IAudioCaptureClient: GetBuffer = 3, ReleaseBuffer = 4, GetNextPacketSize = 5
        var getNextPacketSize = (delegate* unmanaged[Stdcall]<void*, uint*, int>)(*(void***)capture)[5];
        var getBuffer = (delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, ulong*, ulong*, int>)(*(void***)capture)[3];
        var releaseBuffer = (delegate* unmanaged[Stdcall]<void*, uint, int>)(*(void***)capture)[4];

        uint packetFrames = 0;
        int hr = getNextPacketSize(capture, &packetFrames);
        if (hr < 0)
        {
            return false;
        }

        int safetyPackets = 0;
        while (packetFrames > 0 && safetyPackets < 64)
        {
            safetyPackets++;
            byte* data = null;
            uint numFrames = 0;
            uint flags = 0;
            ulong devPos = 0;
            ulong qpcPos = 0;

            hr = getBuffer(capture, &data, &numFrames, &flags, &devPos, &qpcPos);
            if (hr < 0)
            {
                return false;
            }

            try
            {
                if (numFrames > 0)
                {
                    bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == null;
                    if (isSilent)
                    {
                        WriteSilentFrames((int)numFrames, monoScratch);
                    }
                    else
                    {
                        float peak = DownmixToMono(data, (int)numFrames, in pipeline, monoScratch);
                        if (peak > 1e-5f)
                        {
                            hadNonSilentAudio = true;
                        }
                    }
                }
            }
            finally
            {
                releaseBuffer(capture, numFrames);
            }

            hr = getNextPacketSize(capture, &packetFrames);
            if (hr < 0)
            {
                return false;
            }
        }

        return true;
    }

    private void WriteSilentFrames(int totalFrames, float[] scratch)
    {
        Array.Clear(scratch, 0, Math.Min(totalFrames, scratch.Length));
        int remaining = totalFrames;
        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, scratch.Length);
            _ringBuffer.Write(scratch.AsSpan(0, chunk));
            remaining -= chunk;
        }
    }

    private float DownmixToMono(byte* data, int totalFrames, in CapturePipeline pipeline, float[] scratch)
    {
        int channels = Math.Max(1, pipeline.Channels);
        float invChannels = 1.0f / channels;
        float maxAbs = 0f;

        int frameOffset = 0;
        while (frameOffset < totalFrames)
        {
            int chunkFrames = Math.Min(totalFrames - frameOffset, scratch.Length);

            if (pipeline.IsFloat32)
            {
                float* samples = (float*)data + (frameOffset * channels);
                for (int f = 0; f < chunkFrames; f++)
                {
                    float sum = 0f;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++)
                    {
                        sum += samples[baseIdx + c];
                    }

                    float mono = sum * invChannels;
                    float abs = MathF.Abs(mono);
                    if (abs > maxAbs) maxAbs = abs;
                    scratch[f] = mono;
                }
            }
            else if (pipeline.BitsPerSample == 16)
            {
                short* samples = (short*)data + (frameOffset * channels);
                const float invInt16 = 1.0f / 32768.0f;
                for (int f = 0; f < chunkFrames; f++)
                {
                    float sum = 0f;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++)
                    {
                        sum += samples[baseIdx + c] * invInt16;
                    }

                    float mono = sum * invChannels;
                    float abs = MathF.Abs(mono);
                    if (abs > maxAbs) maxAbs = abs;
                    scratch[f] = mono;
                }
            }
            else if (pipeline.BitsPerSample == 32)
            {
                int* samples = (int*)data + (frameOffset * channels);
                const float invInt32 = 1.0f / 2147483648.0f;
                for (int f = 0; f < chunkFrames; f++)
                {
                    float sum = 0f;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++)
                    {
                        sum += samples[baseIdx + c] * invInt32;
                    }

                    float mono = sum * invChannels;
                    float abs = MathF.Abs(mono);
                    if (abs > maxAbs) maxAbs = abs;
                    scratch[f] = mono;
                }
            }
            else
            {
                Array.Clear(scratch, 0, chunkFrames);
            }

            _ringBuffer.Write(scratch.AsSpan(0, chunkFrames));
            frameOffset += chunkFrames;
        }

        return maxAbs;
    }

    private static bool TryOpenDefaultLoopback(void* enumerator, nint sampleEventHandle, out CapturePipeline pipeline)
    {
        pipeline = default;
        void* endpoint = null;
        void* audioClient = null;
        void* captureClient = null;
        WaveFormatEx* mixFormat = null;

        try
        {
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint is vtable slot 4
            var getDefaultEndpoint = (delegate* unmanaged[Stdcall]<void*, int, int, void**, int>)(*(void***)enumerator)[4];
            int hr = getDefaultEndpoint(enumerator, EDataFlow_eRender, ERole_eMultimedia, &endpoint);
            if (hr < 0 || endpoint == null)
            {
                hr = getDefaultEndpoint(enumerator, EDataFlow_eRender, ERole_eConsole, &endpoint);
                if (hr < 0 || endpoint == null)
                {
                    return false;
                }
            }

            // IMMDevice::Activate is vtable slot 3
            Guid iidAudioClient = IID_IAudioClient;
            var activate = (delegate* unmanaged[Stdcall]<void*, Guid*, uint, void*, void**, int>)(*(void***)endpoint)[3];
            hr = activate(endpoint, &iidAudioClient, CLSCTX_ALL, null, &audioClient);
            if (hr < 0 || audioClient == null)
            {
                return false;
            }

            // IAudioClient::GetMixFormat is vtable slot 8
            var getMixFormat = (delegate* unmanaged[Stdcall]<void*, WaveFormatEx**, int>)(*(void***)audioClient)[8];
            hr = getMixFormat(audioClient, &mixFormat);
            if (hr < 0 || mixFormat == null || !TryInspectWaveFormat(mixFormat, out bool isFloat32, out int sampleRate, out int channels, out int bits))
            {
                return false;
            }

            // IAudioClient::Initialize is vtable slot 3 (try EVENTCALLBACK first, fallback to polled loopback if driver rejects)
            var initialize = (delegate* unmanaged[Stdcall]<void*, int, uint, long, long, WaveFormatEx*, Guid*, int>)(*(void***)audioClient)[3];
            bool usesEvent = true;
            hr = initialize(
                audioClient,
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                250_000, // 25ms buffer
                0,
                mixFormat,
                null);

            if (hr >= 0)
            {
                // IAudioClient::SetEventHandle is vtable slot 13
                var setEvent = (delegate* unmanaged[Stdcall]<void*, nint, int>)(*(void***)audioClient)[13];
                hr = setEvent(audioClient, sampleEventHandle);
            }

            if (hr < 0)
            {
                // Re-activate fresh IAudioClient without EVENTCALLBACK
                ReleaseCom(audioClient);
                audioClient = null;
                hr = activate(endpoint, &iidAudioClient, CLSCTX_ALL, null, &audioClient);
                if (hr < 0 || audioClient == null)
                {
                    return false;
                }

                usesEvent = false;
                hr = initialize(
                    audioClient,
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_LOOPBACK,
                    350_000, // 35ms buffer
                    0,
                    mixFormat,
                    null);

                if (hr < 0)
                {
                    return false;
                }
            }

            // IAudioClient::GetService is vtable slot 14
            Guid iidCapture = IID_IAudioCaptureClient;
            var getService = (delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)(*(void***)audioClient)[14];
            hr = getService(audioClient, &iidCapture, &captureClient);
            if (hr < 0 || captureClient == null)
            {
                return false;
            }

            pipeline = new CapturePipeline
            {
                AudioClient = audioClient,
                CaptureClient = captureClient,
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bits,
                IsFloat32 = isFloat32,
                UsesEventCallback = usesEvent
            };

            audioClient = null;
            captureClient = null;
            return true;
        }
        finally
        {
            if (mixFormat != null)
            {
                Marshal.FreeCoTaskMem((nint)mixFormat);
            }

            if (captureClient != null)
            {
                ReleaseCom(captureClient);
            }

            if (audioClient != null)
            {
                ReleaseCom(audioClient);
            }

            if (endpoint != null)
            {
                ReleaseCom(endpoint);
            }
        }
    }

    private static bool TryInspectWaveFormat(
        WaveFormatEx* wf,
        out bool isFloat32,
        out int sampleRate,
        out int channels,
        out int bitsPerSample)
    {
        isFloat32 = false;
        sampleRate = (int)wf->nSamplesPerSec;
        channels = wf->nChannels;
        bitsPerSample = wf->wBitsPerSample;

        if (sampleRate < 8000 || channels <= 0)
        {
            return false;
        }

        if (wf->wFormatTag == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 32)
        {
            isFloat32 = true;
            return true;
        }

        if (wf->wFormatTag == WAVE_FORMAT_PCM && bitsPerSample is 16 or 32)
        {
            isFloat32 = false;
            return true;
        }

        if (wf->wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf->cbSize >= 22)
        {
            var ext = (WaveFormatExtensible*)wf;
            if (ext->SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bitsPerSample == 32)
            {
                isFloat32 = true;
                return true;
            }

            if (ext->SubFormat == KSDATAFORMAT_SUBTYPE_PCM && bitsPerSample is 16 or 32)
            {
                isFloat32 = false;
                return true;
            }
        }

        return false;
    }

    private static void StopAudioClient(ref CapturePipeline pipeline)
    {
        if (pipeline.AudioClient != null)
        {
            // IAudioClient::Stop is vtable slot 11, Reset is slot 12
            var stopFn = (delegate* unmanaged[Stdcall]<void*, int>)(*(void***)pipeline.AudioClient)[11];
            var resetFn = (delegate* unmanaged[Stdcall]<void*, int>)(*(void***)pipeline.AudioClient)[12];
            stopFn(pipeline.AudioClient);
            resetFn(pipeline.AudioClient);
        }
    }

    private static void DisposeCapturePipeline(ref CapturePipeline pipeline)
    {
        StopAudioClient(ref pipeline);
        if (pipeline.CaptureClient != null)
        {
            ReleaseCom(pipeline.CaptureClient);
            pipeline.CaptureClient = null;
        }

        if (pipeline.AudioClient != null)
        {
            ReleaseCom(pipeline.AudioClient);
            pipeline.AudioClient = null;
        }
    }

    private static bool IsZeroFrame(in SpectrumFrame f) =>
        f.B0 == 0f && f.B1 == 0f && f.B2 == 0f && f.B3 == 0f && f.B4 == 0f;

    private void EmitFrameSafe(SpectrumFrame frame)
    {
        Action<SpectrumFrame>? handler = Changed;
        if (handler is null) return;
        try
        {
            handler(frame);
        }
        catch
        {
            // Isolate consumer callback exceptions
        }
    }

    private static void ReleaseCom(void* ptr)
    {
        if (ptr != null)
        {
            var release = (delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)ptr)[2];
            release(ptr);
        }
    }

    // --- Unmanaged COM IMMDeviceNotificationClient Implementation ---

    private struct CapturePipeline
    {
        public void* AudioClient;
        public void* CaptureClient;
        public int SampleRate;
        public int Channels;
        public int BitsPerSample;
        public bool IsFloat32;
        public bool UsesEventCallback;
        public readonly bool IsInitialized => AudioClient != null && CaptureClient != null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort Samples;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeNotificationClient
    {
        public void** Vtbl;
        public int RefCount;
        public nint WeakTargetHandle;
    }

    private static NativeNotificationClient* CreateNativeNotificationClient(WasapiSpectrumAnalyzer owner)
    {
        var client = (NativeNotificationClient*)NativeMemory.AllocZeroed((nuint)sizeof(NativeNotificationClient));
        client->Vtbl = NotificationClientVtbl;
        client->RefCount = 1;
        client->WeakTargetHandle = GCHandle.ToIntPtr(GCHandle.Alloc(owner, GCHandleType.Weak));
        return client;
    }

    private static void ReleaseNotificationClient(NativeNotificationClient* client)
    {
        ReleaseClientCore(client);
    }

    private static uint ReleaseClientCore(NativeNotificationClient* self)
    {
        uint count = (uint)Interlocked.Decrement(ref self->RefCount);
        if (count == 0)
        {
            nint handlePtr = Interlocked.Exchange(ref self->WeakTargetHandle, 0);
            if (handlePtr != 0)
            {
                GCHandle.FromIntPtr(handlePtr).Free();
            }

            NativeMemory.Free(self);
        }

        return count;
    }

    private static void** CreateNotificationClientVtbl()
    {
        var vtbl = (void**)NativeMemory.Alloc((nuint)(8 * sizeof(void*)));
        vtbl[0] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, Guid*, void**, int>)&ClientQueryInterface;
        vtbl[1] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, uint>)&ClientAddRef;
        vtbl[2] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, uint>)&ClientRelease;
        vtbl[3] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, ushort*, uint, int>)&ClientOnDeviceStateChanged;
        vtbl[4] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, ushort*, int>)&ClientOnDeviceAdded;
        vtbl[5] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, ushort*, int>)&ClientOnDeviceRemoved;
        vtbl[6] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, int, int, ushort*, int>)&ClientOnDefaultDeviceChanged;
        vtbl[7] = (delegate* unmanaged[Stdcall]<NativeNotificationClient*, ushort*, PropertyKey, int>)&ClientOnPropertyValueChanged;
        return vtbl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientQueryInterface(NativeNotificationClient* self, Guid* riid, void** ppv)
    {
        if (ppv == null) return unchecked((int)0x80004003); // E_POINTER
        if (*riid == IID_IUnknown || *riid == IID_IMMDeviceNotificationClient)
        {
            *ppv = self;
            Interlocked.Increment(ref self->RefCount);
            return 0;
        }

        *ppv = null;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ClientAddRef(NativeNotificationClient* self) =>
        (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ClientRelease(NativeNotificationClient* self) =>
        ReleaseClientCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientOnDeviceStateChanged(NativeNotificationClient* self, ushort* pwstrDeviceId, uint dwNewState)
    {
        NotifyOwner(self);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientOnDeviceAdded(NativeNotificationClient* self, ushort* pwstrDeviceId) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientOnDeviceRemoved(NativeNotificationClient* self, ushort* pwstrDeviceId)
    {
        NotifyOwner(self);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientOnDefaultDeviceChanged(NativeNotificationClient* self, int flow, int role, ushort* pwstrDefaultDeviceId)
    {
        if (flow == EDataFlow_eRender && (role == ERole_eMultimedia || role == ERole_eConsole))
        {
            NotifyOwner(self);
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ClientOnPropertyValueChanged(NativeNotificationClient* self, ushort* pwstrDeviceId, PropertyKey key) => 0;

    private static void NotifyOwner(NativeNotificationClient* self)
    {
        nint handlePtr = Volatile.Read(ref self->WeakTargetHandle);
        if (handlePtr == 0) return;

        try
        {
            if (GCHandle.FromIntPtr(handlePtr).Target is WasapiSpectrumAnalyzer owner)
            {
                owner.OnEndpointChangedFromCom();
            }
        }
        catch
        {
            // Ignore race with finalization/dispose
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);
}
