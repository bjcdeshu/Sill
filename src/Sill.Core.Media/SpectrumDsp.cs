#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using Sill.Contracts;

namespace Sill.Core.Media;

/// <summary>
/// Lock-free single-producer single-consumer power-of-two audio ring buffer supporting sliding 2048-sample window reads.
/// </summary>
public sealed class SpscFloatRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private long _writeEpoch;
    private long _writeSequence;
    private long _minValidSequence;
    private long _lastConsumedSequence;

    public SpscFloatRingBuffer(int capacityPowerOfTwo = 8192)
    {
        if (capacityPowerOfTwo < 2048 || (capacityPowerOfTwo & (capacityPowerOfTwo - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityPowerOfTwo), "Capacity must be a power of two >= 2048.");
        }

        _buffer = new float[capacityPowerOfTwo];
        _mask = capacityPowerOfTwo - 1;
    }

    public int Capacity => _buffer.Length;

    public void Clear()
    {
        long epoch = Volatile.Read(ref _writeEpoch);
        long oddEpoch = (epoch & 1L) != 0 ? epoch + 2L : epoch + 1L;
        Volatile.Write(ref _writeEpoch, oddEpoch);
        Interlocked.MemoryBarrier();

        Array.Clear(_buffer, 0, _buffer.Length);
        long currentSeq = Volatile.Read(ref _writeSequence);
        Volatile.Write(ref _minValidSequence, currentSeq);

        Interlocked.MemoryBarrier();
        Volatile.Write(ref _writeEpoch, oddEpoch + 1L);
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        long epoch = Volatile.Read(ref _writeEpoch);
        long oddEpoch = (epoch & 1L) != 0 ? epoch + 2L : epoch + 1L;
        Volatile.Write(ref _writeEpoch, oddEpoch);
        Interlocked.MemoryBarrier();

        long writeSeq = Volatile.Read(ref _writeSequence);
        for (int i = 0; i < samples.Length; i++)
        {
            _buffer[(int)(writeSeq & _mask)] = samples[i];
            writeSeq++;
        }

        Volatile.Write(ref _writeSequence, writeSeq);
        Interlocked.MemoryBarrier();
        Volatile.Write(ref _writeEpoch, oddEpoch + 1L);
    }

    /// <summary>
    /// Reads a tear-free snapshot of the latest <paramref name="windowLength"/> samples once at least
    /// <paramref name="hopLength"/> new samples have arrived, guarded by a producer seqlock epoch.
    /// </summary>
    public bool TryReadSlidingWindow(Span<float> destination, int hopLength = 512)
    {
        int windowLength = destination.Length;
        if (windowLength <= 0 || windowLength > _buffer.Length)
        {
            return false;
        }

        for (int attempt = 0; attempt < 6; attempt++)
        {
            long epochBefore = Volatile.Read(ref _writeEpoch);
            if ((epochBefore & 1L) != 0)
            {
                Thread.SpinWait(4);
                continue;
            }

            Interlocked.MemoryBarrier();
            long writeSeq = Volatile.Read(ref _writeSequence);
            long minValidSeq = Volatile.Read(ref _minValidSequence);
            long lastConsumed = Math.Max(Volatile.Read(ref _lastConsumedSequence), minValidSeq);

            if ((writeSeq - minValidSeq) < windowLength || (writeSeq - lastConsumed) < hopLength)
            {
                return false;
            }

            long startSeq = writeSeq - windowLength;
            for (int i = 0; i < windowLength; i++)
            {
                destination[i] = _buffer[(int)((startSeq + i) & _mask)];
            }

            Interlocked.MemoryBarrier();
            long epochAfter = Volatile.Read(ref _writeEpoch);
            if (epochBefore == epochAfter)
            {
                Volatile.Write(ref _lastConsumedSequence, writeSeq);
                return true;
            }

            Thread.SpinWait(4);
        }

        return false;
    }
}

/// <summary>
/// Zero-allocation 2048-point Hann FFT + 5 perceptual logarithmic frequency bands + 20ms attack / 150ms release envelope smoother.
/// </summary>
public sealed class SpectrumDsp
{
    public const int FftSize = 2048;
    public const int HopSize = 512;
    public const float AttackTauSeconds = 0.020f;
    public const float ReleaseTauSeconds = 0.150f;

    // 5 perceptual log bands per architecture blueprint §4.3:
    // B0: 45-140Hz, B1: 140-400Hz, B2: 400-1200Hz, B3: 1200-3600Hz, B4: 3600-12000Hz
    private static readonly (float LowHz, float HighHz)[] FiveBandEdges =
    [
        (45f, 140f),
        (140f, 400f),
        (400f, 1200f),
        (1200f, 3600f),
        (3600f, 12000f)
    ];

    private static readonly (float LowHz, float HighHz)[] FourBandEdges =
    [
        (45f, 180f),
        (180f, 750f),
        (750f, 3000f),
        (3000f, 12000f)
    ];

    private static readonly (float LowHz, float HighHz)[] ThreeBandEdges =
    [
        (45f, 250f),
        (250f, 2000f),
        (2000f, 12000f)
    ];

    private static readonly float[] HannWindow = BuildHannWindow();
    private static readonly int[] BitReversedIndices = BuildBitReversalTable();
    private static readonly (float Cos, float Sin)[] StageTwiddles = BuildStageTwiddles();

    private readonly float[] _real = new float[FftSize];
    private readonly float[] _imag = new float[FftSize];
    private readonly float[] _rawBands = new float[5];
    private readonly float[] _smoothed = new float[5];

    public void Reset()
    {
        Array.Clear(_smoothed, 0, _smoothed.Length);
    }

    public SpectrumFrame ProcessWindow(
        ReadOnlySpan<float> samples2048,
        int sampleRate,
        int bandCount,
        float dtSeconds,
        long atQpc = 0)
    {
        if (samples2048.Length < FftSize || sampleRate <= 0)
        {
            return SpectrumFrame.Silent(ClampBandCount(bandCount));
        }

        int clampedBands = ClampBandCount(bandCount);
        ComputeRawBands(samples2048, sampleRate, clampedBands, out Span<float> rawTargets);

        float safeDt = Math.Clamp(dtSeconds, 0.001f, 0.500f);
        float alphaAttack = 1f - MathF.Exp(-safeDt / AttackTauSeconds);
        float alphaRelease = 1f - MathF.Exp(-safeDt / ReleaseTauSeconds);

        for (int b = 0; b < 5; b++)
        {
            float target = b < clampedBands ? rawTargets[b] : 0f;
            float current = _smoothed[b];
            float alpha = target > current ? alphaAttack : alphaRelease;
            float next = current + (target - current) * alpha;
            if (next < 0.0015f)
            {
                next = 0f;
            }

            _smoothed[b] = Math.Clamp(next, 0f, 1f);
        }

        long qpc = atQpc != 0 ? atQpc : Stopwatch.GetTimestamp();
        return new SpectrumFrame(
            AtQpc: qpc,
            BandCount: clampedBands,
            B0: _smoothed[0],
            B1: _smoothed[1],
            B2: _smoothed[2],
            B3: _smoothed[3],
            B4: _smoothed[4]);
    }

    /// <summary>
    /// Decays the current smoothed envelope toward digital silence using the 150ms release time constant.
    /// </summary>
    public SpectrumFrame DecaySilence(int bandCount, float dtSeconds, long atQpc = 0)
    {
        int clampedBands = ClampBandCount(bandCount);
        float safeDt = Math.Clamp(dtSeconds, 0.001f, 0.500f);
        float alphaRelease = 1f - MathF.Exp(-safeDt / ReleaseTauSeconds);

        for (int b = 0; b < 5; b++)
        {
            float next = _smoothed[b] * (1f - alphaRelease);
            _smoothed[b] = next < 0.0015f ? 0f : Math.Clamp(next, 0f, 1f);
        }

        long qpc = atQpc != 0 ? atQpc : Stopwatch.GetTimestamp();
        return new SpectrumFrame(
            AtQpc: qpc,
            BandCount: clampedBands,
            B0: _smoothed[0],
            B1: _smoothed[1],
            B2: _smoothed[2],
            B3: _smoothed[3],
            B4: _smoothed[4]);
    }

    public void ComputeRawBands(ReadOnlySpan<float> samples2048, int sampleRate, int bandCount, out Span<float> targetBands)
    {
        Array.Clear(_rawBands, 0, _rawBands.Length);
        if (samples2048.Length < FftSize || sampleRate <= 0)
        {
            targetBands = _rawBands;
            return;
        }

        // Apply Hann window + bit-reversed copy in one pass (0 heap allocations inside FFT)
        for (int i = 0; i < FftSize; i++)
        {
            int rev = BitReversedIndices[i];
            _real[rev] = samples2048[i] * HannWindow[i];
            _imag[rev] = 0f;
        }

        ExecuteInPlaceRadix2Fft(_real, _imag);

        (float LowHz, float HighHz)[] edges = bandCount switch
        {
            3 => ThreeBandEdges,
            4 => FourBandEdges,
            _ => FiveBandEdges
        };

        float binHz = (float)sampleRate / FftSize;
        int nyquistBin = (FftSize / 2) - 1;
        // Hann coherent gain = 0.5 => scale single-sided amplitude by 4.0 / FftSize so a full-scale 1.0 sine yields 1.0 (0 dBFS)
        const float normScale = 4.0f / FftSize;

        for (int b = 0; b < edges.Length; b++)
        {
            (float lowHz, float highHz) = edges[b];
            int minBin = Math.Clamp((int)MathF.Floor(lowHz / binHz), 1, nyquistBin);
            int maxBin = Math.Clamp((int)MathF.Ceiling(highHz / binHz), minBin, nyquistBin);

            float sumSq = 0f;
            float peakMag = 0f;
            int count = 0;
            for (int k = minBin; k <= maxBin; k++)
            {
                float re = _real[k];
                float im = _imag[k];
                float mag = MathF.Sqrt(re * re + im * im) * normScale;
                sumSq += mag * mag;
                if (mag > peakMag)
                {
                    peakMag = mag;
                }
                count++;
            }

            if (count == 0)
            {
                _rawBands[b] = 0f;
                continue;
            }

            // Blend RMS and peak so both pure narrowband tones and broadband musical energy register naturally
            float rms = MathF.Sqrt(sumSq / count);
            float blendedMag = MathF.Max(rms * 1.65f, peakMag * 0.85f);

            // Gentle perceptual high-frequency tilt (+2.2 dB per octave above 300 Hz) for balanced musical bars
            float centerHz = MathF.Sqrt(lowHz * highHz);
            float octaveLiftDb = centerHz > 300f ? MathF.Log2(centerHz / 300f) * 2.2f : 0f;

            float db = 20f * MathF.Log10(MathF.Max(blendedMag, 1e-6f)) + octaveLiftDb;
            // Map [-56 dBFS .. -4 dBFS] -> [0.0 .. 1.0]
            const float floorDb = -56f;
            const float ceilDb = -4f;
            float normalized = (db - floorDb) / (ceilDb - floorDb);
            _rawBands[b] = Math.Clamp(normalized, 0f, 1f);
        }

        targetBands = _rawBands;
    }

    public static int ClampBandCount(int bandCount) => Math.Clamp(bandCount, 3, 5);

    private static void ExecuteInPlaceRadix2Fft(float[] real, float[] imag)
    {
        int twiddleOffset = 0;
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            for (int i = 0; i < FftSize; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    (float wCos, float wSin) = StageTwiddles[twiddleOffset + j];
                    int even = i + j;
                    int odd = even + half;

                    float tr = wCos * real[odd] - wSin * imag[odd];
                    float ti = wCos * imag[odd] + wSin * real[odd];

                    real[odd] = real[even] - tr;
                    imag[odd] = imag[even] - ti;
                    real[even] += tr;
                    imag[even] += ti;
                }
            }

            twiddleOffset += half;
        }
    }

    private static float[] BuildHannWindow()
    {
        var w = new float[FftSize];
        for (int n = 0; n < FftSize; n++)
        {
            w[n] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * n / (FftSize - 1)));
        }

        return w;
    }

    private static int[] BuildBitReversalTable()
    {
        var rev = new int[FftSize];
        int bits = 11; // 2^11 = 2048
        for (int i = 0; i < FftSize; i++)
        {
            int x = i;
            int r = 0;
            for (int b = 0; b < bits; b++)
            {
                r = (r << 1) | (x & 1);
                x >>= 1;
            }

            rev[i] = r;
        }

        return rev;
    }

    private static (float Cos, float Sin)[] BuildStageTwiddles()
    {
        // Sum of half-lengths across stages 2, 4, 8, ..., 2048 is FftSize - 1 = 2047
        var twiddles = new (float Cos, float Sin)[FftSize - 1];
        int offset = 0;
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            double angleStep = -2.0 * Math.PI / len;
            for (int j = 0; j < half; j++)
            {
                double angle = angleStep * j;
                twiddles[offset + j] = ((float)Math.Cos(angle), (float)Math.Sin(angle));
            }

            offset += half;
        }

        return twiddles;
    }
}
