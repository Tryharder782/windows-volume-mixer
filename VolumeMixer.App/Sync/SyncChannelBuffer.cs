using System;
using System.Threading;

namespace VolumeMixer.Sync;

public sealed class SyncChannelBuffer
{
    private readonly object _lock = new();
    private readonly float[] _ring; // interleaved stereo: length = _capacityFrames * 2
    private readonly int _capacityFrames;
    private readonly double _ringCapacitySeconds = 3.0;

    private int _inputSampleRate;
    private double _safetyBufferMs;
    private double _extraDelayMs;
    private bool _delayJumpPending;

    private long _writePos;
    private double _readPos;
    private bool _hasWrittenOnce;

    // Crossfade state for click-free delay adjustments
    private int _xfadeRemaining;
    private int _xfadeTotal;
    private double _xfadeOldReadPos;

    // Underrun / fade recovery state
    private bool _inUnderrunRecovery;
    private int _fadeInRemaining;
    private int _fadeInTotal;
    private float _lastSampleL;
    private float _lastSampleR;

    // PI clock-drift controller
    private double _errFilteredMs;
    private double _integral;
    private double _driftRatio = 1.0;

    // Gain & mute
    private float _targetVolume = 1.0f;
    private bool _muted;
    private float _currentGain = 1.0f;

    // Telemetry
    private long _underrunCount;
    private float _peakL;
    private float _peakR;

    public SyncChannelBuffer(int inputSampleRate = 48000, double safetyBufferMs = 25.0, double extraDelayMs = 0.0)
    {
        _inputSampleRate = Math.Max(8000, inputSampleRate);
        _capacityFrames = (int)Math.Ceiling(_inputSampleRate * _ringCapacitySeconds);
        _ring = new float[_capacityFrames * 2];
        _safetyBufferMs = Math.Clamp(safetyBufferMs, 5.0, 200.0);
        _extraDelayMs = Math.Clamp(extraDelayMs, 0.0, 1500.0);
        _readPos = -GetTargetRingFramesLocked();
    }

    public int InputSampleRate => Volatile.Read(ref _inputSampleRate);

    public double TargetRingLatencyMs
    {
        get
        {
            lock (_lock)
            {
                return _safetyBufferMs + _extraDelayMs;
            }
        }
    }

    public double CurrentRingLatencyMs
    {
        get
        {
            lock (_lock)
            {
                return (_writePos - _readPos) * 1000.0 / _inputSampleRate;
            }
        }
    }

    public double SyncErrorMs
    {
        get
        {
            lock (_lock)
            {
                if (!_hasWrittenOnce) return 0.0;
                double targetFrames = GetTargetRingFramesLocked();
                return ((_writePos - _readPos) - targetFrames) * 1000.0 / _inputSampleRate;
            }
        }
    }

    public double DriftPpm
    {
        get
        {
            lock (_lock)
            {
                return (_driftRatio - 1.0) * 1_000_000.0;
            }
        }
    }

    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    public void ConsumePeakLevels(out float left, out float right)
    {
        lock (_lock)
        {
            left = _peakL;
            right = _peakR;
            _peakL *= 0.80f;
            _peakR *= 0.80f;
        }
    }

    public void SetVolume(float volume)
    {
        lock (_lock)
        {
            _targetVolume = Math.Clamp(volume, 0.0f, 1.5f);
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_lock)
        {
            _muted = muted;
        }
    }

    public void SetSafetyBufferMs(double safetyBufferMs)
    {
        lock (_lock)
        {
            double clamped = Math.Clamp(safetyBufferMs, 5.0, 200.0);
            if (Math.Abs(clamped - _safetyBufferMs) > 0.01)
            {
                _safetyBufferMs = clamped;
                if (!_hasWrittenOnce)
                {
                    _readPos = -GetTargetRingFramesLocked();
                }
                else
                {
                    _delayJumpPending = true;
                }
            }
        }
    }

    public void SetTargetDelayMs(double extraDelayMs)
    {
        lock (_lock)
        {
            double clamped = Math.Clamp(extraDelayMs, 0.0, 1500.0);
            if (Math.Abs(clamped - _extraDelayMs) > 0.01)
            {
                _extraDelayMs = clamped;
                if (!_hasWrittenOnce)
                {
                    _readPos = -GetTargetRingFramesLocked();
                }
                else
                {
                    _delayJumpPending = true;
                }
            }
        }
    }

    public void Reset(int? newInputSampleRate = null)
    {
        lock (_lock)
        {
            if (newInputSampleRate.HasValue && newInputSampleRate.Value >= 8000 && newInputSampleRate.Value != _inputSampleRate)
            {
                // Buffer capacity check: if larger rate needed, caller constructs a new SyncChannelBuffer;
                // otherwise update rate if fits in capacity.
                if (newInputSampleRate.Value * _ringCapacitySeconds <= _capacityFrames + 1)
                {
                    _inputSampleRate = newInputSampleRate.Value;
                }
            }

            Array.Clear(_ring, 0, _ring.Length);
            _writePos = 0;
            _hasWrittenOnce = false;
            _readPos = -GetTargetRingFramesLocked();
            _delayJumpPending = false;
            _xfadeRemaining = 0;
            _xfadeTotal = 0;
            _inUnderrunRecovery = false;
            _fadeInRemaining = 0;
            _lastSampleL = 0f;
            _lastSampleR = 0f;
            _errFilteredMs = 0;
            _integral = 0;
            _driftRatio = 1.0;
            _peakL = 0f;
            _peakR = 0f;
            Interlocked.Exchange(ref _underrunCount, 0);
        }
    }

    public void WriteStereo(ReadOnlySpan<float> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0) return;

        lock (_lock)
        {
            if (!_hasWrittenOnce)
            {
                _hasWrittenOnce = true;
                _readPos = _writePos - GetTargetRingFramesLocked();
            }

            for (int f = 0; f < frames; f++)
            {
                int slot = (int)((_writePos + f) % _capacityFrames);
                if (slot < 0) slot += _capacityFrames;
                int dst = slot * 2;
                int src = f * 2;
                _ring[dst] = interleavedStereo[src];
                _ring[dst + 1] = interleavedStereo[src + 1];
            }

            _writePos += frames;

            // Protect against ring overrun
            double maxSafeFrames = _capacityFrames - 2048;
            if (_writePos - _readPos > maxSafeFrames)
            {
                _readPos = _writePos - GetTargetRingFramesLocked();
                _errFilteredMs = 0;
                _xfadeRemaining = 0;
            }
        }
    }

    public void ReadResampled(Span<float> outInterleavedStereo, int outputSampleRate)
    {
        int outFrames = outInterleavedStereo.Length / 2;
        if (outFrames <= 0) return;
        outputSampleRate = Math.Max(8000, outputSampleRate);

        lock (_lock)
        {
            if (!_hasWrittenOnce)
            {
                outInterleavedStereo.Clear();
                _peakL *= 0.85f;
                _peakR *= 0.85f;
                return;
            }

            double targetFrames = GetTargetRingFramesLocked();
            double baseRatio = _inputSampleRate / (double)outputSampleRate;
            double dtSec = outFrames / (double)outputSampleRate;
            double expectedBlockInputFrames = outFrames * baseRatio;

            // Handle click-free delay jump when user adjusts delay or latency diverges significantly
            double availableAfterEst = (_writePos - _readPos) - expectedBlockInputFrames;
            double errorFramesEst = availableAfterEst - targetFrames;
            double largeDivergenceFrames = 0.035 * _inputSampleRate;

            if ((_delayJumpPending || Math.Abs(errorFramesEst) > largeDivergenceFrames)
                && _xfadeRemaining == 0
                && !_inUnderrunRecovery)
            {
                _delayJumpPending = false;
                double newReadPos = _writePos - targetFrames - expectedBlockInputFrames;
                if (Math.Abs(newReadPos - _readPos) > 1.0)
                {
                    _xfadeOldReadPos = _readPos;
                    _xfadeTotal = Math.Max(16, (int)(0.015 * outputSampleRate)); // 15 ms crossfade
                    _xfadeRemaining = _xfadeTotal;
                    _readPos = newReadPos;
                    _errFilteredMs = 0;
                }
            }
            else if (_delayJumpPending && _xfadeRemaining == 0)
            {
                _delayJumpPending = false;
            }

            // Underrun recovery check
            double neededFrames = outFrames * baseRatio * 1.01 + 2.0;
            if (_inUnderrunRecovery)
            {
                double resumeThreshold = Math.Max(neededFrames * 1.25, targetFrames * 0.85);
                if (_writePos - _readPos < resumeThreshold)
                {
                    outInterleavedStereo.Clear();
                    _lastSampleL = 0f;
                    _lastSampleR = 0f;
                    return;
                }

                _inUnderrunRecovery = false;
                // Snap cursor cleanly to target delay on resume
                _readPos = _writePos - targetFrames - expectedBlockInputFrames;
                _errFilteredMs = 0;
                _fadeInTotal = Math.Max(16, (int)(0.005 * outputSampleRate)); // 5 ms fade-in
                _fadeInRemaining = _fadeInTotal;
            }

            if (_writePos - _readPos < neededFrames)
            {
                // Underrun detected: smooth 5 ms fade-out to zero
                Interlocked.Increment(ref _underrunCount);
                _inUnderrunRecovery = true;
                int fadeOutFrames = Math.Min(outFrames, Math.Max(8, (int)(0.005 * outputSampleRate)));
                for (int i = 0; i < outFrames; i++)
                {
                    float g = i < fadeOutFrames ? 1.0f - (i + 1) / (float)fadeOutFrames : 0.0f;
                    float l = _lastSampleL * g;
                    float r = _lastSampleR * g;
                    outInterleavedStereo[i * 2] = l;
                    outInterleavedStereo[i * 2 + 1] = r;
                }
                _lastSampleL = 0f;
                _lastSampleR = 0f;
                return;
            }

            // Adaptive PI clock-drift controller (only when not mid-jump)
            if (_xfadeRemaining == 0)
            {
                double postReadAvailable = (_writePos - _readPos) - expectedBlockInputFrames;
                double errMs = (postReadAvailable - targetFrames) * 1000.0 / _inputSampleRate;

                double alpha = 1.0 - Math.Exp(-dtSec / 0.16);
                _errFilteredMs = _errFilteredMs * (1.0 - alpha) + errMs * alpha;

                const double Kp = 0.0008;
                const double KiPerSec = 0.00016;
                _integral = Math.Clamp(_integral + KiPerSec * _errFilteredMs * dtSec, -0.004, 0.004);
                double adj = Math.Clamp(Kp * _errFilteredMs + _integral, -0.004, 0.004);
                _driftRatio = 1.0 + adj;
            }

            double step = baseRatio * _driftRatio;
            float targetGain = _muted ? 0.0f : _targetVolume;

            float blockPeakL = 0f;
            float blockPeakR = 0f;

            for (int f = 0; f < outFrames; f++)
            {
                ReadCatmullRomFrame(_readPos, out float sL, out float sR);
                _readPos += step;

                if (_xfadeRemaining > 0)
                {
                    ReadCatmullRomFrame(_xfadeOldReadPos, out float oldL, out float oldR);
                    _xfadeOldReadPos += step;

                    float t = 1.0f - (_xfadeRemaining / (float)_xfadeTotal);
                    sL = oldL * (1.0f - t) + sL * t;
                    sR = oldR * (1.0f - t) + sR * t;
                    _xfadeRemaining--;
                }

                if (_fadeInRemaining > 0)
                {
                    float g = 1.0f - (_fadeInRemaining / (float)_fadeInTotal);
                    sL *= g;
                    sR *= g;
                    _fadeInRemaining--;
                }

                // Smooth gain slew (no clicks on volume drag / mute)
                float gainDiff = targetGain - _currentGain;
                _currentGain += Math.Clamp(gainDiff, -0.002f, 0.002f);

                sL = SoftLimit(sL * _currentGain);
                sR = SoftLimit(sR * _currentGain);

                outInterleavedStereo[f * 2] = sL;
                outInterleavedStereo[f * 2 + 1] = sR;

                _lastSampleL = sL;
                _lastSampleR = sR;

                float absL = Math.Abs(sL);
                float absR = Math.Abs(sR);
                if (absL > blockPeakL) blockPeakL = absL;
                if (absR > blockPeakR) blockPeakR = absR;
            }

            if (blockPeakL > _peakL) _peakL = blockPeakL; else _peakL *= 0.85f;
            if (blockPeakR > _peakR) _peakR = blockPeakR; else _peakR *= 0.85f;
        }
    }

    private double GetTargetRingFramesLocked()
    {
        return (_safetyBufferMs + _extraDelayMs) * _inputSampleRate / 1000.0;
    }

    private void ReadCatmullRomFrame(double pos, out float left, out float right)
    {
        long i1 = (long)Math.Floor(pos);
        float t = (float)(pos - i1);

        GetRingSample(i1 - 1, out float l0, out float r0);
        GetRingSample(i1, out float l1, out float r1);
        GetRingSample(i1 + 1, out float l2, out float r2);
        GetRingSample(i1 + 2, out float l3, out float r3);

        left = CatmullRom(l0, l1, l2, l3, t);
        right = CatmullRom(r0, r1, r2, r3, t);
    }

    private void GetRingSample(long frameIndex, out float left, out float right)
    {
        if (frameIndex < 0 || frameIndex >= _writePos)
        {
            left = 0f;
            right = 0f;
            return;
        }

        int slot = (int)(frameIndex % _capacityFrames);
        if (slot < 0) slot += _capacityFrames;
        int idx = slot * 2;
        left = _ring[idx];
        right = _ring[idx + 1];
    }

    private static float CatmullRom(float y0, float y1, float y2, float y3, float t)
    {
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    private static float SoftLimit(float v)
    {
        float abs = Math.Abs(v);
        if (abs <= 0.95f) return v;
        float sign = v >= 0f ? 1f : -1f;
        float excess = abs - 0.95f;
        return sign * (0.95f + 0.05f * MathF.Tanh(excess / 0.05f));
    }
}
