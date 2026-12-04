using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VolumeMixer.Sync;

public sealed record CalibrationResult(
    bool Success,
    double OffsetMs,
    double SnrPc,
    double SnrBt,
    string Message);

public static class AcousticCalibrator
{
    public static float[] CreateChirpTemplate(int sampleRate, double durationSec = 0.080, double f0 = 600.0, double f1 = 3500.0)
    {
        int n = Math.Max(64, (int)Math.Round(sampleRate * durationSec));
        var chirp = new float[n];
        double k = (f1 - f0) / durationSec;

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)sampleRate;
            double phase = 2.0 * Math.PI * (f0 * t + 0.5 * k * t * t);
            double hann = n > 1 ? 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1))) : 1.0;
            chirp[i] = (float)(0.65 * hann * Math.Sin(phase));
        }

        return chirp;
    }

    public static (double OffsetMs, double Snr1, double Snr2) EstimateDelayOffsetMs(
        ReadOnlySpan<float> recording,
        int sampleRate,
        ReadOnlySpan<float> chirpTemplate,
        int expectedChirp1StartSample,
        int expectedChirp2StartSample)
    {
        if (recording.Length < chirpTemplate.Length + 64)
        {
            throw new InvalidOperationException("Запись микрофона слишком короткая для калибровки.");
        }

        var win1 = FindChirpPeak(
            recording,
            sampleRate,
            chirpTemplate,
            expectedChirp1StartSample - (int)(0.020 * sampleRate),
            expectedChirp1StartSample + (int)(0.450 * sampleRate));

        if (!win1.Valid)
        {
            throw new InvalidOperationException(
                "Не удалось услышать тестовый сигнал от колонок ПК. Проверьте громкость колонок и микрофон.");
        }

        var win2 = FindChirpPeak(
            recording,
            sampleRate,
            chirpTemplate,
            expectedChirp2StartSample - (int)(0.020 * sampleRate),
            expectedChirp2StartSample + (int)(0.750 * sampleRate));

        if (!win2.Valid)
        {
            throw new InvalidOperationException(
                "Не удалось услышать тестовый сигнал от Bluetooth-колонки. Убедитесь, что она включена и рядом с микрофоном.");
        }

        double delay1Ms = (win1.BestLag - expectedChirp1StartSample) * 1000.0 / sampleRate;
        double delay2Ms = (win2.BestLag - expectedChirp2StartSample) * 1000.0 / sampleRate;
        double offsetMs = delay2Ms - delay1Ms;

        return (offsetMs, win1.Snr, win2.Snr);
    }

    private readonly record struct PeakMatch(bool Valid, int BestLag, double PeakCorr, double Snr);

    private static PeakMatch FindChirpPeak(
        ReadOnlySpan<float> recording,
        int sampleRate,
        ReadOnlySpan<float> chirp,
        int searchStart,
        int searchEnd)
    {
        int m = chirp.Length;
        int minLag = Math.Clamp(searchStart, 0, Math.Max(0, recording.Length - m));
        int maxLag = Math.Clamp(searchEnd, minLag, Math.Max(0, recording.Length - m));
        int count = maxLag - minLag + 1;
        if (count < 16)
        {
            return new PeakMatch(false, minLag, 0, 0);
        }

        float chirpEnergy = ComputeDot(chirp, chirp);
        if (chirpEnergy <= 1e-9f)
        {
            return new PeakMatch(false, minLag, 0, 0);
        }

        // Sliding window signal energy over [lag .. lag + m - 1]
        double recEnergy = 0.0;
        for (int i = 0; i < m; i++)
        {
            float v = recording[minLag + i];
            recEnergy += v * v;
        }

        float maxRecSample = 0f;
        for (int i = minLag; i < maxLag + m && i < recording.Length; i++)
        {
            float av = Math.Abs(recording[i]);
            if (av > maxRecSample) maxRecSample = av;
        }

        if (maxRecSample < 0.0015f)
        {
            return new PeakMatch(false, minLag, 0, 0);
        }

        var absCorrs = new float[count];
        float bestAbs = 0f;
        int bestLag = minLag;

        for (int idx = 0; idx < count; idx++)
        {
            int lag = minLag + idx;
            float dot = ComputeDot(recording.Slice(lag, m), chirp);
            double denom = Math.Sqrt(Math.Max(recEnergy, 1e-12) * chirpEnergy);
            float absCorr = (float)(Math.Abs(dot) / denom);
            absCorrs[idx] = absCorr;

            if (absCorr > bestAbs)
            {
                bestAbs = absCorr;
                bestLag = lag;
            }

            if (idx + 1 < count)
            {
                float outS = recording[lag];
                float inS = recording[lag + m];
                recEnergy += (inS * inS) - (outS * outS);
                if (recEnergy < 0) recEnergy = 0;
            }
        }

        // Compute median of absCorrs (downsampled up to ~4096 points for O(1) speed)
        int stride = Math.Max(1, count / 4096);
        int sampleCount = (count + stride - 1) / stride;
        var sorted = new float[sampleCount];
        for (int i = 0, j = 0; i < count && j < sampleCount; i += stride, j++)
        {
            sorted[j] = absCorrs[i];
        }
        Array.Sort(sorted);
        float median = sorted[sampleCount / 2];

        double snr = bestAbs / Math.Max(median, 1e-6);
        bool valid = snr >= 8.5 && bestAbs >= 0.12;
        return new PeakMatch(valid, bestLag, bestAbs, snr);
    }

    private static float ComputeDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int i = 0;
        int vecSize = Vector<float>.Count;
        Vector<float> acc = Vector<float>.Zero;

        for (; i <= len - vecSize; i += vecSize)
        {
            acc += new Vector<float>(a.Slice(i, vecSize)) * new Vector<float>(b.Slice(i, vecSize));
        }

        float sum = Vector.Sum(acc);
        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }
        return sum;
    }

    public static Task<CalibrationResult> RunCalibrationAsync(
        string pcDeviceId,
        string btDeviceId,
        string micDeviceId,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        return Task.Run(() => RunCalibrationBlocking(pcDeviceId, btDeviceId, micDeviceId, onProgress, ct), ct);
    }

    private static CalibrationResult RunCalibrationBlocking(
        string pcDeviceId,
        string btDeviceId,
        string micDeviceId,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(micDeviceId))
        {
            return new CalibrationResult(false, 0, 0, 0, "Не выбран микрофон для авто-калибровки.");
        }

        onProgress?.Invoke("Подготовка микрофона...");

        using var recorder = new MicRecorderSession(micDeviceId);
        if (!recorder.Start(out string? micErr))
        {
            return new CalibrationResult(false, 0, 0, 0, micErr ?? "Не удалось запустить запись с микрофона.");
        }

        try
        {
            // Wait until capture starts delivering packets
            if (!recorder.WaitForReady(1500, ct))
            {
                return new CalibrationResult(false, 0, 0, 0, "Микрофон не передаёт аудиопоток.");
            }

            // Two pairs of chirps for cross-verification
            var pairOffsets = new List<(double OffsetMs, double Snr1, double Snr2)>();
            string? lastError = null;

            for (int pair = 0; pair < 2; pair++)
            {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke($"Измерение {pair + 1} из 2: сигнал на колонки ПК...");

                if (!PlayChirpOnDevice(pcDeviceId, out long qpcPc, out string? errPc, ct))
                {
                    return new CalibrationResult(false, 0, 0, 0, errPc ?? "Ошибка воспроизведения на колонках ПК.");
                }

                Thread.Sleep(700);
                ct.ThrowIfCancellationRequested();

                onProgress?.Invoke($"Измерение {pair + 1} из 2: сигнал на Bluetooth-колонку...");
                if (!PlayChirpOnDevice(btDeviceId, out long qpcBt, out string? errBt, ct))
                {
                    return new CalibrationResult(false, 0, 0, 0, errBt ?? "Ошибка воспроизведения на Bluetooth-колонке.");
                }

                // Wait for BT acoustic tail + mic buffering
                Thread.Sleep(950);

                var snapshot = recorder.GetSnapshot(out int micRate, out long micOriginQpc);
                if (snapshot.Length < micRate)
                {
                    lastError = "Недостаточно аудиоданных с микрофона.";
                    continue;
                }

                int expected1 = (int)Math.Round((qpcPc - micOriginQpc) * micRate / (double)Stopwatch.Frequency);
                int expected2 = (int)Math.Round((qpcBt - micOriginQpc) * micRate / (double)Stopwatch.Frequency);
                float[] template = CreateChirpTemplate(micRate);

                try
                {
                    var est = EstimateDelayOffsetMs(snapshot, micRate, template, expected1, expected2);
                    pairOffsets.Add(est);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }

            if (pairOffsets.Count == 0)
            {
                return new CalibrationResult(false, 0, 0, 0,
                    lastError ?? "Не удалось распознать тестовые сигналы. Попробуйте сделать колонки громче.");
            }

            double finalOffset;
            double snrPc;
            double snrBt;

            if (pairOffsets.Count == 2 && Math.Abs(pairOffsets[0].OffsetMs - pairOffsets[1].OffsetMs) <= 15.0)
            {
                finalOffset = 0.5 * (pairOffsets[0].OffsetMs + pairOffsets[1].OffsetMs);
                snrPc = Math.Max(pairOffsets[0].Snr1, pairOffsets[1].Snr1);
                snrBt = Math.Max(pairOffsets[0].Snr2, pairOffsets[1].Snr2);
            }
            else
            {
                var best = pairOffsets[0];
                if (pairOffsets.Count == 2 &&
                    Math.Min(pairOffsets[1].Snr1, pairOffsets[1].Snr2) > Math.Min(pairOffsets[0].Snr1, pairOffsets[0].Snr2))
                {
                    best = pairOffsets[1];
                }
                finalOffset = best.OffsetMs;
                snrPc = best.Snr1;
                snrBt = best.Snr2;
            }

            double rounded = Math.Clamp(Math.Round(finalOffset), -200.0, 500.0);
            return new CalibrationResult(
                true,
                rounded,
                snrPc,
                snrBt,
                $"Измерена задержка: {rounded:+0;-0;0} мс");
        }
        catch (OperationCanceledException)
        {
            return new CalibrationResult(false, 0, 0, 0, "Калибровка отменена.");
        }
        finally
        {
            recorder.Dispose();
        }
    }

    private static unsafe bool PlayChirpOnDevice(string deviceId, out long mixStartQpc, out string? error, CancellationToken ct)
    {
        long capturedQpc = 0;
        string? capturedErr = null;
        bool ok = false;

        var thread = new Thread(() =>
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioRenderClient? renderClient = null;
            IntPtr mixPtr = IntPtr.Zero;

            try
            {
                enumerator = WasapiHelper.CreateEnumerator();
                int hr = enumerator.GetDevice(deviceId, out device);
                if (hr != WasapiConstants.S_OK || device is null)
                {
                    capturedErr = $"Устройство калибровки недоступно (0x{hr:X8}).";
                    return;
                }

                Guid iidClient = WasapiConstants.IID_IAudioClient;
                hr = device.Activate(ref iidClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? clientObj);
                if (hr != WasapiConstants.S_OK || clientObj is not IAudioClient ac)
                {
                    capturedErr = $"Не удалось открыть устройство (0x{hr:X8}).";
                    return;
                }
                client = ac;

                client.GetMixFormat(out mixPtr);
                var fmt = WaveFormatInfo.FromPointer(mixPtr);

                // 300 ms shared buffer so the entire 80 ms chirp + silence tail fits easily
                hr = client.Initialize(
                    AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                    0,
                    3_000_000,
                    0,
                    mixPtr,
                    IntPtr.Zero);

                if (hr != WasapiConstants.S_OK)
                {
                    capturedErr = $"Устройство отклонило тестовый поток (0x{hr:X8}).";
                    return;
                }

                Guid iidRender = WasapiConstants.IID_IAudioRenderClient;
                hr = client.GetService(ref iidRender, out object? renderObj);
                if (hr != WasapiConstants.S_OK || renderObj is not IAudioRenderClient rc)
                {
                    capturedErr = $"Не удалось получить RenderClient (0x{hr:X8}).";
                    return;
                }
                renderClient = rc;

                client.GetBufferSize(out uint bufferFrames);
                float[] chirpMono = CreateChirpTemplate(fmt.SampleRate);

                // Pre-fill 50 ms silence before starting stream so BT/USB DAC wakes cleanly without gaps
                int preSilenceFrames = Math.Min((int)bufferFrames / 3, (int)(0.050 * fmt.SampleRate));
                if (renderClient.GetBuffer((uint)preSilenceFrames, out _) == 0)
                {
                    _ = renderClient.ReleaseBuffer((uint)preSilenceFrames, (uint)AUDCLNT_BUFFERFLAGS.SILENT);
                }

                hr = client.Start();
                if (hr != WasapiConstants.S_OK)
                {
                    capturedErr = $"Не удалось запустить тестовый звук (0x{hr:X8}).";
                    return;
                }

                // Wait ~20 ms while silent pre-roll is actively draining so BT A2DP stream stays continuous
                Thread.Sleep(20);

                _ = client.GetCurrentPadding(out uint paddingNow);
                long nowQpc = Stopwatch.GetTimestamp();
                capturedQpc = nowQpc + (long)(paddingNow * (double)Stopwatch.Frequency / fmt.SampleRate);

                int chirpCursor = 0;
                float[] stereoTemp = new float[Math.Max(1024, (int)bufferFrames * 2)];

                // Stream chirp + 150 ms silence tail
                int tailRemaining = (int)(0.150 * fmt.SampleRate);
                while (!ct.IsCancellationRequested && (chirpCursor < chirpMono.Length || tailRemaining > 0))
                {
                    _ = client.GetCurrentPadding(out uint pad);
                    int avail = (int)(bufferFrames - pad);
                    if (avail <= 0)
                    {
                        Thread.Sleep(4);
                        continue;
                    }

                    int need = (chirpMono.Length - chirpCursor) + tailRemaining;
                    int toWrite = Math.Min(avail, need);
                    if (toWrite <= 0) break;

                    if (stereoTemp.Length < toWrite * 2)
                        stereoTemp = new float[toWrite * 2];

                    for (int i = 0; i < toWrite; i++)
                    {
                        float s = 0f;
                        if (chirpCursor < chirpMono.Length)
                        {
                            s = chirpMono[chirpCursor++];
                        }
                        else if (tailRemaining > 0)
                        {
                            tailRemaining--;
                        }
                        stereoTemp[i * 2] = s;
                        stereoTemp[i * 2 + 1] = s;
                    }

                    if (renderClient.GetBuffer((uint)toWrite, out IntPtr dst) == 0)
                    {
                        AudioFormatConverter.ConvertFromStereoFloat32(stereoTemp.AsSpan(0, toWrite * 2), (byte*)dst, toWrite, fmt);
                        _ = renderClient.ReleaseBuffer((uint)toWrite, 0);
                    }
                    else
                    {
                        break;
                    }
                }

                // Wait until the queued chirp + tail has drained out of the WASAPI render buffer
                int waitLoops = 0;
                while (!ct.IsCancellationRequested && waitLoops++ < 45)
                {
                    if (client.GetCurrentPadding(out uint rem) != 0 || rem <= (uint)(0.010 * fmt.SampleRate))
                        break;
                    Thread.Sleep(10);
                }

                _ = client.Stop();
                ok = true;
            }
            catch (Exception ex)
            {
                capturedErr = ex.Message;
            }
            finally
            {
                if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                WasapiHelper.SafeReleaseCom(renderClient);
                WasapiHelper.SafeReleaseCom(client);
                WasapiHelper.SafeReleaseCom(device);
                WasapiHelper.SafeReleaseCom(enumerator);
            }
        });

        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join(3000);

        mixStartQpc = capturedQpc;
        error = capturedErr;
        return ok;
    }

    private sealed class MicRecorderSession : IDisposable
    {
        private readonly string _micDeviceId;
        private readonly CancellationTokenSource _cts = new();
        private readonly ManualResetEventSlim _readyEvent = new(false);
        private readonly object _dataLock = new();
        private readonly List<float> _samples = new(48000 * 6);
        private Thread? _thread;
        private volatile string? _error;
        private int _sampleRate = 48000;
        private long _minOriginQpc = long.MaxValue;

        public MicRecorderSession(string micDeviceId) => _micDeviceId = micDeviceId;

        public bool Start(out string? error)
        {
            _thread = new Thread(CaptureMain)
            {
                IsBackground = true,
                Name = "MusicEverywhere.CalibMic"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
            error = _error;
            return true;
        }

        public bool WaitForReady(int timeoutMs, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                return _readyEvent.Wait(timeoutMs, linked.Token);
            }
            catch
            {
                return false;
            }
        }

        public float[] GetSnapshot(out int sampleRate, out long originQpc)
        {
            lock (_dataLock)
            {
                sampleRate = _sampleRate;
                originQpc = _minOriginQpc == long.MaxValue ? Stopwatch.GetTimestamp() : _minOriginQpc;
                return _samples.ToArray();
            }
        }

        private unsafe void CaptureMain()
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            IntPtr mixPtr = IntPtr.Zero;

            try
            {
                enumerator = WasapiHelper.CreateEnumerator();
                if (enumerator.GetDevice(_micDeviceId, out device) != 0 || device is null)
                {
                    _error = "Микрофон недоступен.";
                    return;
                }

                Guid iidClient = WasapiConstants.IID_IAudioClient;
                if (device.Activate(ref iidClient, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object? obj) != 0 ||
                    obj is not IAudioClient ac)
                {
                    _error = "Не удалось открыть микрофон.";
                    return;
                }
                client = ac;

                client.GetMixFormat(out mixPtr);
                var fmt = WaveFormatInfo.FromPointer(mixPtr);
                _sampleRate = fmt.SampleRate;

                int hr = client.Initialize(
                    AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                    0,
                    400_000,
                    0,
                    mixPtr,
                    IntPtr.Zero);
                if (hr != 0)
                {
                    _error = $"Микрофон отклонил инициализацию (0x{hr:X8}).";
                    return;
                }

                Guid iidCap = WasapiConstants.IID_IAudioCaptureClient;
                if (client.GetService(ref iidCap, out object? capObj) != 0 || capObj is not IAudioCaptureClient cc)
                {
                    _error = "Не удалось получить IAudioCaptureClient микрофона.";
                    return;
                }
                capture = cc;

                if (client.Start() != 0)
                {
                    _error = "Не удалось запустить запись с микрофона.";
                    return;
                }

                _readyEvent.Set();
                float[] stereoScratch = new float[4096 * 2];

                while (!_cts.IsCancellationRequested)
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        if (capture.GetNextPacketSize(out uint packetFrames) != 0 || packetFrames == 0)
                            break;

                        if (capture.GetBuffer(out IntPtr dataPtr, out uint framesRead, out uint flags, out _, out _) != 0)
                            break;

                        long packetEndQpc = Stopwatch.GetTimestamp();
                        try
                        {
                            int n = (int)framesRead;
                            if (n > 0)
                            {
                                if (stereoScratch.Length < n * 2) stereoScratch = new float[n * 2];
                                Span<float> stereo = stereoScratch.AsSpan(0, n * 2);

                                if ((flags & (uint)AUDCLNT_BUFFERFLAGS.SILENT) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    stereo.Clear();
                                }
                                else
                                {
                                    AudioFormatConverter.ConvertToStereoFloat32((byte*)dataPtr, n, fmt, stereo);
                                }

                                lock (_dataLock)
                                {
                                    for (int i = 0; i < n; i++)
                                    {
                                        _samples.Add(0.5f * (stereo[i * 2] + stereo[i * 2 + 1]));
                                    }

                                    long originCandidate = packetEndQpc - (long)(_samples.Count * (double)Stopwatch.Frequency / _sampleRate);
                                    if (originCandidate < _minOriginQpc)
                                    {
                                        _minOriginQpc = originCandidate;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            _ = capture.ReleaseBuffer(framesRead);
                        }
                    }

                    if (_cts.Token.WaitHandle.WaitOne(4))
                        break;
                }

                _ = client.Stop();
            }
            catch (Exception ex)
            {
                _error = ex.Message;
            }
            finally
            {
                _readyEvent.Set();
                if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                WasapiHelper.SafeReleaseCom(capture);
                WasapiHelper.SafeReleaseCom(client);
                WasapiHelper.SafeReleaseCom(device);
                WasapiHelper.SafeReleaseCom(enumerator);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            if (_thread is not null && _thread.IsAlive)
            {
                _thread.Join(1200);
            }
            _readyEvent.Dispose();
            _cts.Dispose();
        }
    }
}
