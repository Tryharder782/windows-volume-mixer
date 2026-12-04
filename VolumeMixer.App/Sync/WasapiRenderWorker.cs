using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VolumeMixer.Sync;

public enum RenderWorkerState
{
    Stopped,
    Starting,
    Running,
    Reconnecting,
    Error
}

internal sealed class WasapiRenderWorker : IDisposable
{
    private readonly string _deviceId;
    private readonly string _roleName;
    private readonly SyncChannelBuffer _buffer;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;

    private volatile RenderWorkerState _state = RenderWorkerState.Stopped;
    private volatile string? _lastError;
    private volatile int _outputSampleRate;

    public WasapiRenderWorker(string deviceId, string roleName, SyncChannelBuffer buffer)
    {
        _deviceId = deviceId;
        _roleName = roleName;
        _buffer = buffer;
    }

    public RenderWorkerState State => _state;
    public string? LastError => _lastError;
    public int OutputSampleRate => _outputSampleRate;

    public void Start()
    {
        if (_thread is not null) return;
        _state = RenderWorkerState.Starting;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = $"VolumeMixer.Render.{_roleName}",
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void ThreadMain()
    {
        uint taskIndex = 0;
        IntPtr avrtHandle = NativeMethods.AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);

        try
        {
            bool firstAttempt = true;
            while (!_cts.IsCancellationRequested)
            {
                if (!firstAttempt)
                {
                    _state = RenderWorkerState.Reconnecting;
                    if (_cts.Token.WaitHandle.WaitOne(1000))
                        break;
                }
                firstAttempt = false;

                RunDeviceSession();
            }
        }
        finally
        {
            if (avrtHandle != IntPtr.Zero)
            {
                NativeMethods.AvRevertMmThreadCharacteristics(avrtHandle);
            }
            _state = RenderWorkerState.Stopped;
        }
    }

    private unsafe void RunDeviceSession()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        AutoResetEvent? audioEvent = null;
        IntPtr mixFormatPtr = IntPtr.Zero;
        IntPtr customFormatPtr = IntPtr.Zero;

        try
        {
            enumerator = WasapiHelper.CreateEnumerator();
            int hr = enumerator.GetDevice(_deviceId, out device);
            if (hr != WasapiConstants.S_OK || device is null)
            {
                _lastError = $"Устройство {_roleName} недоступно (0x{hr:X8}). Ожидание переподключения...";
                _state = RenderWorkerState.Reconnecting;
                return;
            }

            Guid iidAudioClient = WasapiConstants.IID_IAudioClient;
            hr = device.Activate(ref iidAudioClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? clientObj);
            if (hr != WasapiConstants.S_OK || clientObj is not IAudioClient client)
            {
                _lastError = $"Не удалось открыть аудиопоток {_roleName} (0x{hr:X8}).";
                _state = WasapiHelper.IsDeviceInvalidatedHResult(hr) ? RenderWorkerState.Reconnecting : RenderWorkerState.Error;
                return;
            }
            audioClient = client;

            audioClient.GetMixFormat(out mixFormatPtr);
            var mixInfo = WaveFormatInfo.FromPointer(mixFormatPtr);
            audioClient.GetDevicePeriod(out long defaultPeriod, out _);
            long bufferDuration = Math.Max(defaultPeriod, 100_000); // >= 10 ms

            // Primary initialization: 2ch (or 1ch if mono device) IEEE float32 at device sample rate with AUTOCONVERTPCM
            bool useDirectStereoFloat = false;
            WaveFormatInfo activeFormat = mixInfo;

            if (mixInfo.Channels >= 1 && mixInfo.SampleRate >= 8000)
            {
                var desired = mixInfo.Channels == 1
                    ? WAVEFORMATEXTENSIBLE.CreateMonoFloat32((uint)mixInfo.SampleRate)
                    : WAVEFORMATEXTENSIBLE.CreateStereoFloat32((uint)mixInfo.SampleRate);

                customFormatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>());
                Marshal.StructureToPtr(desired, customFormatPtr, false);

                uint flags = (uint)(AUDCLNT_STREAMFLAGS.EVENTCALLBACK
                    | AUDCLNT_STREAMFLAGS.AUTOCONVERTPCM
                    | AUDCLNT_STREAMFLAGS.SRC_DEFAULT_QUALITY);

                int initHr = audioClient.Initialize(
                    AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                    flags,
                    bufferDuration,
                    0,
                    customFormatPtr,
                    IntPtr.Zero);

                if (initHr == WasapiConstants.S_OK)
                {
                    activeFormat = WaveFormatInfo.FromPointer(customFormatPtr);
                    useDirectStereoFloat = activeFormat.Channels == 2 && activeFormat.SampleKind == AudioSampleFormatKind.IeeeFloat32;
                }
                else
                {
                    // Fallback: recreate audioClient and initialize with exact GetMixFormat()
                    WasapiHelper.SafeReleaseCom(audioClient);
                    audioClient = null;
                    hr = device.Activate(ref iidAudioClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                    if (hr != WasapiConstants.S_OK || clientObj is not IAudioClient fallbackClient)
                    {
                        _lastError = $"Ошибка повторной инициализации {_roleName} (0x{hr:X8}).";
                        _state = RenderWorkerState.Reconnecting;
                        return;
                    }
                    audioClient = fallbackClient;

                    int fallbackHr = audioClient.Initialize(
                        AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                        (uint)AUDCLNT_STREAMFLAGS.EVENTCALLBACK,
                        bufferDuration,
                        0,
                        mixFormatPtr,
                        IntPtr.Zero);

                    if (fallbackHr != WasapiConstants.S_OK)
                    {
                        _lastError = $"Устройство {_roleName} отклонило формат звука (0x{fallbackHr:X8}).";
                        _state = WasapiHelper.IsDeviceInvalidatedHResult(fallbackHr) ? RenderWorkerState.Reconnecting : RenderWorkerState.Error;
                        return;
                    }
                    activeFormat = mixInfo;
                }
            }

            _outputSampleRate = activeFormat.SampleRate;
            audioClient.GetBufferSize(out uint bufferFrames);

            audioEvent = new AutoResetEvent(false);
            hr = audioClient.SetEventHandle(audioEvent.SafeWaitHandle.DangerousGetHandle());
            if (hr != WasapiConstants.S_OK)
            {
                _lastError = $"Не удалось привязать событие WASAPI для {_roleName} (0x{hr:X8}).";
                _state = RenderWorkerState.Reconnecting;
                return;
            }

            Guid iidRender = WasapiConstants.IID_IAudioRenderClient;
            hr = audioClient.GetService(ref iidRender, out object? renderObj);
            if (hr != WasapiConstants.S_OK || renderObj is not IAudioRenderClient rc)
            {
                _lastError = $"Не удалось получить RenderClient для {_roleName} (0x{hr:X8}).";
                _state = RenderWorkerState.Reconnecting;
                return;
            }
            renderClient = rc;

            // Pre-fill initial buffer with silence before Start()
            hr = renderClient.GetBuffer(bufferFrames, out IntPtr prefillPtr);
            if (hr == WasapiConstants.S_OK)
            {
                _ = renderClient.ReleaseBuffer(bufferFrames, (uint)AUDCLNT_BUFFERFLAGS.SILENT);
            }

            hr = audioClient.Start();
            if (hr != WasapiConstants.S_OK)
            {
                _lastError = $"Не удалось запустить поток {_roleName} (0x{hr:X8}).";
                _state = RenderWorkerState.Reconnecting;
                return;
            }

            _lastError = null;
            _state = RenderWorkerState.Running;

            float[] stereoScratch = new float[Math.Max(4096, (int)bufferFrames * 2)];
            WaitHandle[] waitHandles = [audioEvent, _cts.Token.WaitHandle];

            while (!_cts.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(waitHandles, 200);
                if (signaled == 1 || _cts.IsCancellationRequested)
                    break;

                hr = audioClient.GetCurrentPadding(out uint paddingFrames);
                if (hr != WasapiConstants.S_OK)
                {
                    if (WasapiHelper.IsDeviceInvalidatedHResult(hr))
                    {
                        _lastError = $"{_roleName}: устройство отключено, переподключение...";
                        _state = RenderWorkerState.Reconnecting;
                    }
                    break;
                }

                if (paddingFrames >= bufferFrames)
                    continue;

                int framesToWrite = (int)(bufferFrames - paddingFrames);
                if (framesToWrite <= 0) continue;

                if (stereoScratch.Length < framesToWrite * 2)
                {
                    stereoScratch = new float[framesToWrite * 2];
                }

                Span<float> stereoSpan = stereoScratch.AsSpan(0, framesToWrite * 2);
                _buffer.ReadResampled(stereoSpan, activeFormat.SampleRate);

                hr = renderClient.GetBuffer((uint)framesToWrite, out IntPtr dataPtr);
                if (hr != WasapiConstants.S_OK)
                {
                    if (WasapiHelper.IsDeviceInvalidatedHResult(hr))
                    {
                        _lastError = $"{_roleName}: устройство отключено, переподключение...";
                        _state = RenderWorkerState.Reconnecting;
                    }
                    break;
                }

                if (useDirectStereoFloat)
                {
                    fixed (float* srcPtr = stereoSpan)
                    {
                        Buffer.MemoryCopy(srcPtr, (void*)dataPtr, (long)framesToWrite * 2 * sizeof(float), (long)framesToWrite * 2 * sizeof(float));
                    }
                }
                else
                {
                    AudioFormatConverter.ConvertFromStereoFloat32(stereoSpan, (byte*)dataPtr, framesToWrite, activeFormat);
                }

                hr = renderClient.ReleaseBuffer((uint)framesToWrite, 0);
                if (hr != WasapiConstants.S_OK)
                {
                    if (WasapiHelper.IsDeviceInvalidatedHResult(hr))
                    {
                        _lastError = $"{_roleName}: устройство отключено, переподключение...";
                        _state = RenderWorkerState.Reconnecting;
                    }
                    break;
                }
            }

            _ = audioClient.Stop();
        }
        catch (Exception ex)
        {
            _lastError = $"{_roleName}: {ex.Message}";
            _state = RenderWorkerState.Reconnecting;
        }
        finally
        {
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (customFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(customFormatPtr);
            audioEvent?.Dispose();
            WasapiHelper.SafeReleaseCom(renderClient);
            WasapiHelper.SafeReleaseCom(audioClient);
            WasapiHelper.SafeReleaseCom(device);
            WasapiHelper.SafeReleaseCom(enumerator);
        }
    }

    public void Stop()
    {
        _cts.Cancel();
        if (_thread is not null && _thread.IsAlive)
        {
            _thread.Join(1500);
        }
        _thread = null;
        _state = RenderWorkerState.Stopped;
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }
}
