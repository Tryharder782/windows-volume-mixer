using System;

namespace VolumeMixer.Sync;

internal static unsafe class AudioFormatConverter
{
    private const float InvSqrt2 = 0.70710678f;

    public static void ConvertToStereoFloat32(
        byte* src,
        int frames,
        in WaveFormatInfo fmt,
        Span<float> dstStereo)
    {
        int ch = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        int frameStride = fmt.BlockAlign > 0 ? fmt.BlockAlign : ch * bytesPerSample;

        for (int f = 0; f < frames; f++)
        {
            byte* framePtr = src + f * frameStride;
            float left;
            float right;

            if (ch == 1)
            {
                left = ReadSample(framePtr, 0, fmt.SampleKind, bytesPerSample);
                right = left;
            }
            else if (ch == 2)
            {
                left = ReadSample(framePtr, 0, fmt.SampleKind, bytesPerSample);
                right = ReadSample(framePtr, 1, fmt.SampleKind, bytesPerSample);
            }
            else if (ch >= 6)
            {
                float fl = ReadSample(framePtr, 0, fmt.SampleKind, bytesPerSample);
                float fr = ReadSample(framePtr, 1, fmt.SampleKind, bytesPerSample);
                float fc = ReadSample(framePtr, 2, fmt.SampleKind, bytesPerSample);
                // Channel 3 is LFE; omit LFE from full-range downmix or keep very low
                float bl = ReadSample(framePtr, 4, fmt.SampleKind, bytesPerSample);
                float br = ReadSample(framePtr, 5, fmt.SampleKind, bytesPerSample);
                float sl = ch >= 8 ? ReadSample(framePtr, 6, fmt.SampleKind, bytesPerSample) : 0f;
                float sr = ch >= 8 ? ReadSample(framePtr, 7, fmt.SampleKind, bytesPerSample) : 0f;

                left = fl + InvSqrt2 * (fc + bl + sl);
                right = fr + InvSqrt2 * (fc + br + sr);
            }
            else if (ch == 4)
            {
                float fl = ReadSample(framePtr, 0, fmt.SampleKind, bytesPerSample);
                float fr = ReadSample(framePtr, 1, fmt.SampleKind, bytesPerSample);
                float bl = ReadSample(framePtr, 2, fmt.SampleKind, bytesPerSample);
                float br = ReadSample(framePtr, 3, fmt.SampleKind, bytesPerSample);
                left = fl + InvSqrt2 * bl;
                right = fr + InvSqrt2 * br;
            }
            else
            {
                left = ReadSample(framePtr, 0, fmt.SampleKind, bytesPerSample);
                right = ReadSample(framePtr, 1, fmt.SampleKind, bytesPerSample);
            }

            dstStereo[f * 2] = left;
            dstStereo[f * 2 + 1] = right;
        }
    }

    public static void ConvertFromStereoFloat32(
        ReadOnlySpan<float> srcStereo,
        byte* dst,
        int frames,
        in WaveFormatInfo fmt)
    {
        int ch = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        int frameStride = fmt.BlockAlign > 0 ? fmt.BlockAlign : ch * bytesPerSample;

        for (int f = 0; f < frames; f++)
        {
            float l = srcStereo[f * 2];
            float r = srcStereo[f * 2 + 1];
            byte* framePtr = dst + f * frameStride;

            if (ch == 1)
            {
                WriteSample(framePtr, 0, fmt.SampleKind, bytesPerSample, 0.5f * (l + r));
            }
            else
            {
                WriteSample(framePtr, 0, fmt.SampleKind, bytesPerSample, l);
                WriteSample(framePtr, 1, fmt.SampleKind, bytesPerSample, r);
                for (int c = 2; c < ch; c++)
                {
                    // Put mono sum in LFE (channel 3) for 5.1/7.1 devices
                    float val = (ch >= 6 && c == 3) ? 0.5f * (l + r) : 0.0f;
                    WriteSample(framePtr, c, fmt.SampleKind, bytesPerSample, val);
                }
            }
        }
    }

    private static float ReadSample(byte* framePtr, int channel, AudioSampleFormatKind kind, int bytesPerSample)
    {
        byte* p = framePtr + channel * bytesPerSample;
        switch (kind)
        {
            case AudioSampleFormatKind.IeeeFloat32:
                return *(float*)p;

            case AudioSampleFormatKind.Pcm16:
                return (*(short*)p) / 32768.0f;

            case AudioSampleFormatKind.Pcm24:
            {
                int val = p[0] | (p[1] << 8) | ((sbyte)p[2] << 16);
                return val / 8388608.0f;
            }

            case AudioSampleFormatKind.Pcm32:
                return (*(int*)p) / 2147483648.0f;

            default:
                return 0f;
        }
    }

    private static void WriteSample(byte* framePtr, int channel, AudioSampleFormatKind kind, int bytesPerSample, float value)
    {
        float clamped = Math.Clamp(value, -1.0f, 1.0f);
        byte* p = framePtr + channel * bytesPerSample;

        switch (kind)
        {
            case AudioSampleFormatKind.IeeeFloat32:
                *(float*)p = clamped;
                break;

            case AudioSampleFormatKind.Pcm16:
                *(short*)p = (short)Math.Clamp((int)MathF.Round(clamped * 32767.0f), -32768, 32767);
                break;

            case AudioSampleFormatKind.Pcm24:
            {
                int val = Math.Clamp((int)MathF.Round(clamped * 8388607.0f), -8388608, 8388607);
                p[0] = (byte)(val & 0xFF);
                p[1] = (byte)((val >> 8) & 0xFF);
                p[2] = (byte)((val >> 16) & 0xFF);
                break;
            }

            case AudioSampleFormatKind.Pcm32:
                *(int*)p = (int)Math.Clamp(Math.Round(clamped * 2147483647.0), int.MinValue, int.MaxValue);
                break;
        }
    }
}
