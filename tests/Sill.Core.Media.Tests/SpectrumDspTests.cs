#nullable enable
using System;
using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class SpectrumDspTests
{
    private const int SampleRate = 48_000;

    [Theory]
    [InlineData(90f, 0)]    // 45-140 Hz -> B0
    [InlineData(250f, 1)]   // 140-400 Hz -> B1
    [InlineData(750f, 2)]   // 400-1200 Hz -> B2
    [InlineData(2200f, 3)]  // 1200-3600 Hz -> B3
    [InlineData(6500f, 4)]  // 3600-12000 Hz -> B4
    public void HannFft_MapsSineFrequenciesToCorrectPerceptualLogBand(float frequencyHz, int expectedPeakBand)
    {
        var dsp = new SpectrumDsp();
        float[] samples = GenerateSine(frequencyHz, amplitude: 0.75f, SpectrumDsp.FftSize, SampleRate);

        dsp.ComputeRawBands(samples, SampleRate, bandCount: 5, out Span<float> bands);

        int actualMaxIndex = 0;
        float maxVal = bands[0];
        for (int i = 1; i < 5; i++)
        {
            if (bands[i] > maxVal)
            {
                maxVal = bands[i];
                actualMaxIndex = i;
            }
        }

        Assert.Equal(expectedPeakBand, actualMaxIndex);
        Assert.True(maxVal > 0.65f, $"Expected strong response in band {expectedPeakBand}, got {maxVal:F3}");

        // Non-adjacent bands must stay quiet (clean Hann sidelobe suppression)
        for (int i = 0; i < 5; i++)
        {
            if (Math.Abs(i - expectedPeakBand) >= 2)
            {
                Assert.True(bands[i] < 0.15f, $"Unexpected spectral leakage in band {i}: {bands[i]:F3}");
            }
        }
    }

    [Fact]
    public void EnvelopeSmoother_HasFast20msAttackAndGentle150msRelease()
    {
        var dsp = new SpectrumDsp();
        float[] loudBass = GenerateSine(95f, amplitude: 0.85f, SpectrumDsp.FftSize, SampleRate);

        // Single 20ms step on loud signal should reach > 60% of target (1 - e^-1 ≈ 0.632)
        SpectrumFrame attackFrame = dsp.ProcessWindow(loudBass, SampleRate, bandCount: 5, dtSeconds: 0.020f);
        Assert.True(attackFrame.B0 > 0.50f, $"20ms attack too slow: {attackFrame.B0:F3}");

        // Saturate envelope fully
        SpectrumFrame peakFrame = attackFrame;
        for (int i = 0; i < 6; i++)
        {
            peakFrame = dsp.ProcessWindow(loudBass, SampleRate, bandCount: 5, dtSeconds: 0.020f);
        }

        // Single 20ms decay step should retain ~87% (e^(-20/150) ≈ 0.875) -> asymmetric slow release!
        SpectrumFrame releaseStep1 = dsp.DecaySilence(bandCount: 5, dtSeconds: 0.020f);
        Assert.InRange(releaseStep1.B0 / peakFrame.B0, 0.82f, 0.92f);

        // Extended silence decays cleanly to exact 0.0f
        SpectrumFrame settled = releaseStep1;
        for (int i = 0; i < 40; i++)
        {
            settled = dsp.DecaySilence(bandCount: 5, dtSeconds: 0.050f);
        }

        Assert.Equal(0f, settled.B0);
        Assert.Equal(0f, settled.B1);
        Assert.Equal(0f, settled.B2);
        Assert.Equal(0f, settled.B3);
        Assert.Equal(0f, settled.B4);
    }

    [Fact]
    public void RingBuffer_HandlesWraparoundAndHopGatingCleanly()
    {
        var ring = new SpscFloatRingBuffer(2048);
        float[] window = new float[2048];
        float[] hopChunk = new float[512];

        // Less than 2048 samples written -> cannot read full window yet
        for (int i = 0; i < 3; i++)
        {
            Array.Fill(hopChunk, i + 1f);
            ring.Write(hopChunk);
            Assert.False(ring.TryReadSlidingWindow(window, hopLength: 512));
        }

        // 4th chunk reaches 2048 -> window available!
        Array.Fill(hopChunk, 4f);
        ring.Write(hopChunk);
        Assert.True(ring.TryReadSlidingWindow(window, hopLength: 512));
        Assert.Equal(1f, window[0]);
        Assert.Equal(4f, window[2047]);

        // Immediate second read without new hop returns false
        Assert.False(ring.TryReadSlidingWindow(window, hopLength: 512));

        // Write 512 more samples wrapping around buffer boundary -> sliding window shifts cleanly!
        Array.Fill(hopChunk, 5f);
        ring.Write(hopChunk);
        Assert.True(ring.TryReadSlidingWindow(window, hopLength: 512));
        Assert.Equal(2f, window[0]);
        Assert.Equal(5f, window[2047]);
    }

    [Fact]
    public async System.Threading.Tasks.Task RingBuffer_SeqlockPreventsTornReadsUnderConcurrentWraparound()
    {
        var ring = new SpscFloatRingBuffer(2048);
        using var cts = new System.Threading.CancellationTokenSource();

        var producer = System.Threading.Tasks.Task.Run(() =>
        {
            float[] chunk = new float[337]; // Prime chunk size forcing non-aligned wraparounds
            int seq = 0;
            while (!cts.IsCancellationRequested)
            {
                for (int i = 0; i < chunk.Length; i++)
                {
                    chunk[i] = seq;
                    seq = (seq + 1) & 0xFFFF; // Keep exact integer precision inside 24-bit IEEE-754 float mantissa
                }

                ring.Write(chunk);
            }
        });

        float[] window = new float[2048];
        int verifiedWindows = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (verifiedWindows < 40 && sw.ElapsedMilliseconds < 1500)
        {
            if (ring.TryReadSlidingWindow(window, hopLength: 256))
            {
                for (int i = 1; i < window.Length; i++)
                {
                    // Every adjacent sample in a 2048-sample snapshot must be strictly consecutive mod 65536 (never torn!)
                    int step = (((int)window[i] - (int)window[i - 1]) & 0xFFFF);
                    Assert.Equal(1, step);
                }

                verifiedWindows++;
            }
        }

        cts.Cancel();
        await producer;
        Assert.True(verifiedWindows > 0);
    }

    private static float[] GenerateSine(float frequencyHz, float amplitude, int count, int sampleRate)
    {
        var buf = new float[count];
        double step = 2.0 * Math.PI * frequencyHz / sampleRate;
        for (int i = 0; i < count; i++)
        {
            buf[i] = amplitude * (float)Math.Sin(step * i);
        }

        return buf;
    }
}
