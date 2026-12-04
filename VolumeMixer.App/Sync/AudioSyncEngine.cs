using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VolumeMixer.Sync;

public sealed class EngineStartOptions
{
    public required string PcDeviceId { get; init; }
    public required string BtDeviceId { get; init; }
    public string? VirtualBusDeviceId { get; init; }
    public bool DirectMirrorMode { get; init; }
    public bool AutoSwitchDefaultDevice { get; init; } = true;
    public double SafetyBufferMs { get; init; } = 25.0;
    public double DelayOffsetMs { get; init; } = 180.0;
    public float PcVolume { get; init; } = 1.0f;
    public float BtVolume { get; init; } = 1.0f;
    public bool PcMuted { get; init; }
    public bool BtMuted { get; init; }
}

public sealed class EngineTelemetry
{
    public bool IsRunning { get; init; }
    public bool DirectMirrorMode { get; init; }
    public int CaptureSampleRate { get; init; }
    public RenderWorkerState PcState { get; init; }
    public RenderWorkerState BtState { get; init; }
    public string? PcError { get; init; }
    public string? BtError { get; init; }
    public string? EngineError { get; init; }
    public double PcLatencyMs { get; init; }
    public double BtLatencyMs { get; init; }
    public double PcDriftPpm { get; init; }
    public double BtDriftPpm { get; init; }
    public long PcUnderruns { get; init; }
    public long BtUnderruns { get; init; }
    public float InputPeakL { get; init; }
    public float InputPeakR { get; init; }
    public float PcPeakL { get; init; }
    public float PcPeakR { get; init; }
    public float BtPeakL { get; init; }
    public float BtPeakR { get; init; }
}

public sealed class AudioSyncEngine : IDisposable
{
    private readonly SyncDeviceManager _deviceManager;
    private readonly SyncStateService _appState;
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _cts;
    private Thread? _keepAliveThread;
    private Thread? _captureThread;
    private WasapiRenderWorker? _pcWorker;
    private WasapiRenderWorker? _btWorker;
    private SyncChannelBuffer? _pcChannel;
    private SyncChannelBuffer? _btChannel;

    private volatile bool _isRunning;
    private volatile bool _directMirrorMode;
    private volatile bool _metronomeEnabled;
    private volatile int _captureSampleRate;
    private volatile string? _engineError;
    private bool _timerPeriodEnabled;

    // Input VU peaks (written on capture thread, decayed on UI read)
    private readonly object _peakLock = new();
    private float _inputPeakL;
    private float _inputPeakR;

    // Metronome synthesis state (capture thread only)
    private long _metronomeSampleCounter;

    public AudioSyncEngine(SyncDeviceManager deviceManager, SyncStateService appState)
    {
        _deviceManager = deviceManager;
        _appState = appState;
    }

    public bool IsRunning => _isRunning;

    public bool MetronomeEnabled
    {
        get => _metronomeEnabled;
        set => _metronomeEnabled = value;
    }

    public bool TryStart(EngineStartOptions options, out string? errorMessage)
    {
        lock (_lifecycleLock)
        {
            if (_isRunning)
            {
                errorMessage = null;
                return true;
            }

            errorMessage = ValidateOptions(options);
            if (errorMessage is not null)
            {
                return false;
            }

            string loopbackDeviceId = options.DirectMirrorMode
                ? options.PcDeviceId
                : options.VirtualBusDeviceId!;

            int? mixRate = ProbeDeviceMixSampleRate(loopbackDeviceId, out string? probeError);
            if (mixRate is null)
            {
                errorMessage = probeError ?? "Не удалось определить частоту дискретизации виртуального устройства.";
                return false;
            }

            _captureSampleRate = mixRate.Value;
            _directMirrorMode = options.DirectMirrorMode;
            _engineError = null;
            _metronomeSampleCounter = 0;

            if (!options.DirectMirrorMode && options.AutoSwitchDefaultDevice)
            {
                var renderDevices = _deviceManager.GetRenderDevices();
                string? origConsole = _deviceManager.GetDefaultRenderDeviceId(0);
                string? origMultimedia = _deviceManager.GetDefaultRenderDeviceId(1);
                var busVol = _deviceManager.GetEndpointVolume(options.VirtualBusDeviceId!)
                    ?? new EndpointVolumeState(1.0f, false);

                var fallbackPhysical = SyncDeviceManager.FindDefaultRestoreSpeaker(renderDevices, options.PcDeviceId);

                var origConsoleInfo = _deviceManager.GetDeviceById(origConsole);
                string? safeRestoreConsoleId =
                    origConsoleInfo is not null &&
                    origConsoleInfo.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree
                        ? origConsoleInfo.Id
                        : (fallbackPhysical?.Id ?? options.PcDeviceId);

                var origMmInfo = _deviceManager.GetDeviceById(origMultimedia);
                string? safeRestoreMmId =
                    origMmInfo is not null &&
                    origMmInfo.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree
                        ? origMmInfo.Id
                        : safeRestoreConsoleId;

                _appState.MarkRoutingSwitched(
                    safeRestoreConsoleId,
                    safeRestoreMmId,
                    options.VirtualBusDeviceId!,
                    busVol.Scalar,
                    busVol.Muted);

                _deviceManager.SetEndpointVolume(options.VirtualBusDeviceId!, 1.0f, muted: false);

                bool alreadyOnVirtualBus =
                    string.Equals(origConsole, options.VirtualBusDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(origMultimedia, options.VirtualBusDeviceId, StringComparison.OrdinalIgnoreCase);

                if (!alreadyOnVirtualBus)
                {
                    if (!_deviceManager.SetDefaultRenderDevice(options.VirtualBusDeviceId!, includeCommunications: false, out int hr))
                    {
                        _appState.ClearRecoveryFlag();
                        errorMessage = $"Не удалось переключить устройство воспроизведения Windows (HRESULT 0x{hr:X8}).";
                        return false;
                    }
                }
            }

            double pcExtra = options.DelayOffsetMs >= 0 ? options.DelayOffsetMs : 0.0;
            double btExtra = options.DelayOffsetMs < 0 ? -options.DelayOffsetMs : 0.0;

            _btChannel = new SyncChannelBuffer(_captureSampleRate, options.SafetyBufferMs, btExtra);
            _btChannel.SetVolume(options.BtVolume);
            _btChannel.SetMuted(options.BtMuted);

            if (!options.DirectMirrorMode)
            {
                _pcChannel = new SyncChannelBuffer(_captureSampleRate, options.SafetyBufferMs, pcExtra);
                _pcChannel.SetVolume(options.PcVolume);
                _pcChannel.SetMuted(options.PcMuted);
            }
            else
            {
                _pcChannel = null;
            }

            _cts = new CancellationTokenSource();
            _timerPeriodEnabled = NativeMethods.timeBeginPeriod(1) == 0;

            if (!options.DirectMirrorMode)
            {
                var busReady = new ManualResetEventSlim(false);
                _keepAliveThread = new Thread(() => SilentKeepAliveMain(options.VirtualBusDeviceId!, _cts.Token, busReady))
                {
                    IsBackground = true,
                    Name = "MusicEverywhere.VirtualBusKeepAlive",
                    Priority = ThreadPriority.AboveNormal
                };
                _keepAliveThread.SetApartmentState(ApartmentState.MTA);
                _keepAliveThread.Start();
                busReady.Wait(500);
                busReady.Dispose();
            }

            _captureThread = new Thread(() => LoopbackCaptureMain(loopbackDeviceId, _cts.Token))
            {
                IsBackground = true,
                Name = "VolumeMixer.LoopbackCapture",
                Priority = ThreadPriority.Highest
            };
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();

            _btWorker = new WasapiRenderWorker(options.BtDeviceId, "Bluetooth", _btChannel);
            _btWorker.Start();

            if (!options.DirectMirrorMode && _pcChannel is not null)
            {
                _pcWorker = new WasapiRenderWorker(options.PcDeviceId, "Колонки ПК", _pcChannel);
                _pcWorker.Start();
            }

            _isRunning = true;
            return true;
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (!_isRunning && _cts is null)
            {
                // Still verify recovery if flag remained set
                if (_appState.Config.Recovery.WasSwitched)
                {
                    _deviceManager.RestoreAudioRouting(_appState.Config.Recovery, _appState.Config.PcDeviceId, out _, out _);
                    _appState.ClearRecoveryFlag();
                }
                _deviceManager.EnsureDefaultIsNotVirtual(_appState.Config.PcDeviceId, out _);
                return;
            }

            _isRunning = false;
            _metronomeEnabled = false;

            try
            {
                _cts?.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }

            _pcWorker?.Dispose();
            _pcWorker = null;

            _btWorker?.Dispose();
            _btWorker = null;

            if (_captureThread is not null && _captureThread.IsAlive)
            {
                _captureThread.Join(1500);
            }
            _captureThread = null;

            if (_keepAliveThread is not null && _keepAliveThread.IsAlive)
            {
                _keepAliveThread.Join(1500);
            }
            _keepAliveThread = null;

            _cts?.Dispose();
            _cts = null;

            if (_timerPeriodEnabled)
            {
                _ = NativeMethods.timeEndPeriod(1);
                _timerPeriodEnabled = false;
            }

            _pcChannel = null;
            _btChannel = null;

            lock (_peakLock)
            {
                _inputPeakL = 0f;
                _inputPeakR = 0f;
            }

            if (_appState.Config.Recovery.WasSwitched)
            {
                _deviceManager.RestoreAudioRouting(_appState.Config.Recovery, _appState.Config.PcDeviceId, out _, out _);
                _appState.ClearRecoveryFlag();
            }
            _deviceManager.EnsureDefaultIsNotVirtual(_appState.Config.PcDeviceId, out _);
        }
    }

    public void SetDelayOffsetMs(double offsetMs)
    {
        double pcExtra = offsetMs >= 0 ? offsetMs : 0.0;
        double btExtra = offsetMs < 0 ? -offsetMs : 0.0;
        _pcChannel?.SetTargetDelayMs(pcExtra);
        _btChannel?.SetTargetDelayMs(btExtra);
    }

    public void SetSafetyBufferMs(double safetyBufferMs)
    {
        _pcChannel?.SetSafetyBufferMs(safetyBufferMs);
        _btChannel?.SetSafetyBufferMs(safetyBufferMs);
    }

    public void SetPcVolume(float volume) => _pcChannel?.SetVolume(volume);
    public void SetBtVolume(float volume) => _btChannel?.SetVolume(volume);
    public void SetPcMuted(bool muted) => _pcChannel?.SetMuted(muted);
    public void SetBtMuted(bool muted) => _btChannel?.SetMuted(muted);

    public EngineTelemetry GetTelemetry()
    {
        float inL, inR;
        lock (_peakLock)
        {
            inL = _inputPeakL;
            inR = _inputPeakR;
            _inputPeakL *= 0.80f;
            _inputPeakR *= 0.80f;
        }

        float pcL = 0f, pcR = 0f, btL = 0f, btR = 0f;
        _pcChannel?.ConsumePeakLevels(out pcL, out pcR);
        _btChannel?.ConsumePeakLevels(out btL, out btR);

        return new EngineTelemetry
        {
            IsRunning = _isRunning,
            DirectMirrorMode = _directMirrorMode,
            CaptureSampleRate = _captureSampleRate,
            PcState = _pcWorker?.State ?? RenderWorkerState.Stopped,
            BtState = _btWorker?.State ?? RenderWorkerState.Stopped,
            PcError = _pcWorker?.LastError,
            BtError = _btWorker?.LastError,
            EngineError = _engineError,
            PcLatencyMs = _pcChannel?.CurrentRingLatencyMs ?? 0,
            BtLatencyMs = _btChannel?.CurrentRingLatencyMs ?? 0,
            PcDriftPpm = _pcChannel?.DriftPpm ?? 0,
            BtDriftPpm = _btChannel?.DriftPpm ?? 0,
            PcUnderruns = _pcChannel?.UnderrunCount ?? 0,
            BtUnderruns = _btChannel?.UnderrunCount ?? 0,
            InputPeakL = inL,
            InputPeakR = inR,
            PcPeakL = pcL,
            PcPeakR = pcR,
            BtPeakL = btL,
            BtPeakR = btR
        };
    }

    private static string? ValidateOptions(EngineStartOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.BtDeviceId))
            return "Выберите Bluetooth-колонку для вывода звука.";

        if (string.IsNullOrWhiteSpace(options.PcDeviceId))
            return "Выберите основные колонки ПК.";

        if (string.Equals(options.PcDeviceId, options.BtDeviceId, StringComparison.OrdinalIgnoreCase))
            return "Основные колонки ПК и Bluetooth-колонка не могут быть одним и тем же устройством.";

        if (!options.DirectMirrorMode)
        {
            if (string.IsNullOrWhiteSpace(options.VirtualBusDeviceId))
                return "Не найдена виртуальная аудиошина (Virtual Bus). Включите режим Direct Mirror или установите VB-Cable.";

            if (string.Equals(options.VirtualBusDeviceId, options.PcDeviceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(options.VirtualBusDeviceId, options.BtDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return "Виртуальная шина должна отличаться от колонок ПК и Bluetooth-колонки (иначе возникнет звуковая петля).";
            }
        }

        return null;
    }

    private static int? ProbeDeviceMixSampleRate(string deviceId, out string? error)
    {
        int? rate = null;
        string? err = null;

        var thread = new Thread(() =>
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IntPtr mixPtr = IntPtr.Zero;

            try
            {
                enumerator = WasapiHelper.CreateEnumerator();
                int hr = enumerator.GetDevice(deviceId, out device);
                if (hr != WasapiConstants.S_OK || device is null)
                {
                    err = $"Не удалось найти устройство захвата (HRESULT 0x{hr:X8}).";
                    return;
                }

                Guid iid = WasapiConstants.IID_IAudioClient;
                hr = device.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? obj);
                if (hr != WasapiConstants.S_OK || obj is not IAudioClient ac)
                {
                    err = $"Не удалось активировать устройство захвата (HRESULT 0x{hr:X8}).";
                    return;
                }
                client = ac;
                client.GetMixFormat(out mixPtr);
                var info = WaveFormatInfo.FromPointer(mixPtr);
                if (info.SampleKind == AudioSampleFormatKind.Unknown || info.SampleRate < 8000)
                {
                    err = "Неподдерживаемый формат микшера устройства захвата.";
                    return;
                }
                rate = info.SampleRate;
            }
            catch (Exception ex)
            {
                err = $"Ошибка проверки устройства: {ex.Message}";
            }
            finally
            {
                if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                WasapiHelper.SafeReleaseCom(client);
                WasapiHelper.SafeReleaseCom(device);
                WasapiHelper.SafeReleaseCom(enumerator);
            }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join(2000);

        error = err;
        return rate;
    }

    private void SilentKeepAliveMain(string virtualBusId, CancellationToken ct, ManualResetEventSlim readyEvent)
    {
        uint taskIndex = 0;
        IntPtr avrt = NativeMethods.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        AutoResetEvent? renderEvent = null;
        IntPtr mixPtr = IntPtr.Zero;

        try
        {
            enumerator = WasapiHelper.CreateEnumerator();
            if (enumerator.GetDevice(virtualBusId, out device) != 0 || device is null)
                return;

            Guid iidClient = WasapiConstants.IID_IAudioClient;
            if (device.Activate(ref iidClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? clientObj) != 0 ||
                clientObj is not IAudioClient client)
                return;
            audioClient = client;

            audioClient.GetMixFormat(out mixPtr);
            audioClient.GetDevicePeriod(out long defaultPeriod, out _);
            long bufferDuration = Math.Max(defaultPeriod, 100_000);

            int hr = audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                (uint)AUDCLNT_STREAMFLAGS.EVENTCALLBACK,
                bufferDuration,
                0,
                mixPtr,
                IntPtr.Zero);

            if (hr != WasapiConstants.S_OK) return;

            audioClient.GetBufferSize(out uint bufferFrames);
            renderEvent = new AutoResetEvent(false);
            if (audioClient.SetEventHandle(renderEvent.SafeWaitHandle.DangerousGetHandle()) != 0)
                return;

            Guid iidRender = WasapiConstants.IID_IAudioRenderClient;
            if (audioClient.GetService(ref iidRender, out object? renderObj) != 0 || renderObj is not IAudioRenderClient rc)
                return;
            renderClient = rc;

            if (renderClient.GetBuffer(bufferFrames, out _) == 0)
            {
                _ = renderClient.ReleaseBuffer(bufferFrames, (uint)AUDCLNT_BUFFERFLAGS.SILENT);
            }

            if (audioClient.Start() != 0) return;

            readyEvent.Set();

            WaitHandle[] handles = [renderEvent, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles, 200);
                if (signaled == 1 || ct.IsCancellationRequested) break;

                if (audioClient.GetCurrentPadding(out uint padding) != 0) break;
                if (padding >= bufferFrames) continue;

                uint toWrite = bufferFrames - padding;
                if (renderClient.GetBuffer(toWrite, out _) != 0) break;
                if (renderClient.ReleaseBuffer(toWrite, (uint)AUDCLNT_BUFFERFLAGS.SILENT) != 0) break;
            }

            _ = audioClient.Stop();
        }
        catch
        {
            // Keep-alive exits cleanly on shutdown.
        }
        finally
        {
            readyEvent.Set();
            if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
            renderEvent?.Dispose();
            WasapiHelper.SafeReleaseCom(renderClient);
            WasapiHelper.SafeReleaseCom(audioClient);
            WasapiHelper.SafeReleaseCom(device);
            WasapiHelper.SafeReleaseCom(enumerator);
            if (avrt != IntPtr.Zero) NativeMethods.AvRevertMmThreadCharacteristics(avrt);
        }
    }

    private unsafe void LoopbackCaptureMain(string loopbackDeviceId, CancellationToken ct)
    {
        uint taskIndex = 0;
        IntPtr avrt = NativeMethods.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr mixPtr = IntPtr.Zero;

        try
        {
            enumerator = WasapiHelper.CreateEnumerator();
            int hr = enumerator.GetDevice(loopbackDeviceId, out device);
            if (hr != WasapiConstants.S_OK || device is null)
            {
                _engineError = $"Устройство захвата недоступно (0x{hr:X8}).";
                return;
            }

            Guid iidClient = WasapiConstants.IID_IAudioClient;
            hr = device.Activate(ref iidClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? clientObj);
            if (hr != WasapiConstants.S_OK || clientObj is not IAudioClient client)
            {
                _engineError = $"Не удалось открыть loopback захват (0x{hr:X8}).";
                return;
            }
            audioClient = client;

            audioClient.GetMixFormat(out mixPtr);
            var fmt = WaveFormatInfo.FromPointer(mixPtr);
            _captureSampleRate = fmt.SampleRate;

            // Update buffers if runtime sample rate differs from probe
            if (_btChannel is not null && _btChannel.InputSampleRate != fmt.SampleRate)
                _btChannel.Reset(fmt.SampleRate);
            if (_pcChannel is not null && _pcChannel.InputSampleRate != fmt.SampleRate)
                _pcChannel.Reset(fmt.SampleRate);

            hr = audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                (uint)AUDCLNT_STREAMFLAGS.LOOPBACK,
                400_000, // 40 ms
                0,
                mixPtr,
                IntPtr.Zero);

            if (hr != WasapiConstants.S_OK)
            {
                _engineError = $"Ошибка инициализации loopback (0x{hr:X8}).";
                return;
            }

            Guid iidCapture = WasapiConstants.IID_IAudioCaptureClient;
            hr = audioClient.GetService(ref iidCapture, out object? capObj);
            if (hr != WasapiConstants.S_OK || capObj is not IAudioCaptureClient cc)
            {
                _engineError = $"Не удалось получить IAudioCaptureClient (0x{hr:X8}).";
                return;
            }
            captureClient = cc;

            hr = audioClient.Start();
            if (hr != WasapiConstants.S_OK)
            {
                _engineError = $"Не удалось запустить захват звука (0x{hr:X8}).";
                return;
            }

            float[] stereoScratch = new float[4096 * 2];

            while (!ct.IsCancellationRequested)
            {
                while (!ct.IsCancellationRequested)
                {
                    hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr != WasapiConstants.S_OK)
                    {
                        if (WasapiHelper.IsDeviceInvalidatedHResult(hr))
                        {
                            _engineError = "Виртуальная аудиошина была отключена.";
                        }
                        goto ExitLoop;
                    }

                    if (packetFrames == 0)
                        break;

                    hr = captureClient.GetBuffer(
                        out IntPtr dataPtr,
                        out uint framesToRead,
                        out uint flags,
                        out _,
                        out _);

                    if (hr == WasapiConstants.AUDCLNT_E_BUFFER_EMPTY)
                        break;

                    if (hr != WasapiConstants.S_OK)
                    {
                        if (WasapiHelper.IsDeviceInvalidatedHResult(hr))
                        {
                            _engineError = "Поток захвата остановлен системой.";
                        }
                        goto ExitLoop;
                    }

                    try
                    {
                        int nFrames = (int)framesToRead;
                        if (nFrames > 0)
                        {
                            if (stereoScratch.Length < nFrames * 2)
                            {
                                stereoScratch = new float[nFrames * 2];
                            }

                            Span<float> stereoSpan = stereoScratch.AsSpan(0, nFrames * 2);
                            bool isSilent = (flags & (uint)AUDCLNT_BUFFERFLAGS.SILENT) != 0 || dataPtr == IntPtr.Zero;

                            if (isSilent)
                            {
                                stereoSpan.Clear();
                            }
                            else
                            {
                                AudioFormatConverter.ConvertToStereoFloat32((byte*)dataPtr, nFrames, fmt, stereoSpan);
                            }

                            if (_metronomeEnabled)
                            {
                                MixMetronomeClick(stereoSpan, fmt.SampleRate);
                            }

                            UpdateInputPeaks(stereoSpan);

                            _btChannel?.WriteStereo(stereoSpan);
                            if (!_directMirrorMode)
                            {
                                _pcChannel?.WriteStereo(stereoSpan);
                            }
                        }
                    }
                    finally
                    {
                        _ = captureClient.ReleaseBuffer(framesToRead);
                    }
                }

                if (ct.WaitHandle.WaitOne(3))
                    break;
            }

        ExitLoop:
            _ = audioClient.Stop();
        }
        catch (Exception ex)
        {
            _engineError = $"Ошибка захвата: {ex.Message}";
        }
        finally
        {
            if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
            WasapiHelper.SafeReleaseCom(captureClient);
            WasapiHelper.SafeReleaseCom(audioClient);
            WasapiHelper.SafeReleaseCom(device);
            WasapiHelper.SafeReleaseCom(enumerator);
            if (avrt != IntPtr.Zero) NativeMethods.AvRevertMmThreadCharacteristics(avrt);
        }
    }

    private void MixMetronomeClick(Span<float> stereoSpan, int sampleRate)
    {
        int frames = stereoSpan.Length / 2;
        long periodFrames = Math.Max(1, sampleRate / 2); // 120 BPM (every 500 ms)
        int burstFrames = Math.Max(1, (int)(0.008 * sampleRate)); // 8 ms crisp click

        for (int f = 0; f < frames; f++)
        {
            long posInBeat = _metronomeSampleCounter % periodFrames;
            if (posInBeat < burstFrames)
            {
                double tSec = posInBeat / (double)sampleRate;
                double env = Math.Exp(-tSec / 0.0022);
                float click = (float)(0.45 * env * Math.Sin(2.0 * Math.PI * 1200.0 * tSec));
                stereoSpan[f * 2] = Math.Clamp(stereoSpan[f * 2] + click, -1.0f, 1.0f);
                stereoSpan[f * 2 + 1] = Math.Clamp(stereoSpan[f * 2 + 1] + click, -1.0f, 1.0f);
            }
            _metronomeSampleCounter++;
        }
    }

    private void UpdateInputPeaks(ReadOnlySpan<float> stereoSpan)
    {
        float pL = 0f;
        float pR = 0f;
        for (int i = 0; i < stereoSpan.Length; i += 2)
        {
            float aL = Math.Abs(stereoSpan[i]);
            float aR = Math.Abs(stereoSpan[i + 1]);
            if (aL > pL) pL = aL;
            if (aR > pR) pR = aR;
        }

        lock (_peakLock)
        {
            if (pL > _inputPeakL) _inputPeakL = pL;
            if (pR > _inputPeakR) _inputPeakR = pR;
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
