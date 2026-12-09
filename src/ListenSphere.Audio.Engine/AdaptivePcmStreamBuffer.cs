using ListenSphere.Audio.Abstractions;
using System.Runtime.InteropServices;

namespace ListenSphere.Audio.Engine;

/// <summary>Per-remote-source owned PCM ring, ahead of mixing. No borrowed input survives Enqueue.</summary>
internal sealed class AdaptivePcmStreamBuffer
{
    private static readonly TimeSpan StablePlaybackInterval = TimeSpan.FromSeconds(30);
    private const int StartupStepFrames = 2;
    private const int MaximumConcealmentFrames = 2;
    private const int BurstHeadroomFrames = 4;
    private const int TransitionSamples = 96; // 2 ms at 48 kHz
    private const int StereoSampleBytes = 2 * sizeof(float);
    private readonly int frameBytes;
    private readonly int maximumAdaptiveStartupFrames;
    private readonly IPlayoutClock clock;
    private readonly byte[] ring, scratch;
    private readonly IAdaptiveAudioResampler resampler = new AdaptiveLinearResampler();
    private readonly AdaptivePlaybackController controller;
    private readonly PlayoutJitterEstimator? jitter;
    private int read, count, startupFrames;
    private int consecutiveConcealments;
    private bool fadeNextFrame;
    private float tailLeft, tailRight;
    private TimeSpan? stableSince;
    public byte[] Output { get; }
    public bool Started { get; private set; }
    public int BufferedFrames => (count + frameBytes - 1) / frameBytes;
    public int TargetStartupFrames { get; private set; }
    public long ConcealedFrames { get; private set; }
    public long TrimmedFrames { get; private set; }
    public int StartupFrames
    {
        get => startupFrames;
        set
        {
            startupFrames = value;
            SetTarget(Math.Max(value, TargetStartupFrames));
            if (count < value * frameBytes - 8) Started = false;
        }
    }

    public AdaptivePcmStreamBuffer(int frameBytes, int startupFrames, int maximumFrames,
        IPlayoutClock clock, int maximumAdaptiveStartupFrames)
    {
        if (frameBytes % 8 != 0) throw new ArgumentException("Float32 stereo frames required.");
        this.frameBytes = frameBytes; this.clock = clock; this.startupFrames = startupFrames;
        this.maximumAdaptiveStartupFrames = maximumAdaptiveStartupFrames;
        if (maximumAdaptiveStartupFrames > startupFrames)
            jitter = new PlayoutJitterEstimator(frameBytes / StereoSampleBytes);
        TargetStartupFrames = startupFrames;
        ring = new byte[checked(frameBytes * maximumFrames + resampler.GetMaximumOutputBytes(frameBytes) - frameBytes)];
        Output = new byte[frameBytes]; scratch = new byte[resampler.GetMaximumOutputBytes(frameBytes)];
        controller = new AdaptivePlaybackController(Math.Max(0, startupFrames - 1) * frameBytes / 384);
    }

    public int Enqueue(ReadOnlySpan<byte> pcm, ulong timestamp)
    {
        long discontinuities = controller.ClockDiscontinuities;
        TimeSpan arrival = clock.Elapsed;
        controller.ObserveClock(timestamp, arrival);
        if (controller.ClockDiscontinuities != discontinuities)
        {
            read = count = 0; Started = false; resampler.Reset();
            stableSince = null;
            consecutiveConcealments = 0;
            tailLeft = tailRight = 0;
            fadeNextFrame = jitter is not null;
            jitter?.Reset();
            controller.Reset(); controller.ObserveClock(timestamp, arrival);
        }
        if (jitter is not null)
        {
            jitter.Observe(timestamp, arrival);
            int recommendedFrames = Math.Min(maximumAdaptiveStartupFrames, jitter.RecommendedFrames);
            if (Started && recommendedFrames > TargetStartupFrames)
            {
                SetTarget(recommendedFrames);
                stableSince = null;
            }
        }
        if (Started) resampler.Ratio = controller.GetResamplingRatio(count / 384d, frameBytes / 384000d);
        int written = resampler.Convert(pcm, scratch);
        int dropped = 0;
        int limit = jitter is null ? ring.Length :
            Math.Min(ring.Length, (TargetStartupFrames + BurstHeadroomFrames) * frameBytes);
        while (count + written > limit)
        {
            int discard = Math.Min(count, frameBytes);
            read = (read + discard) % ring.Length; count -= discard; dropped++;
            if (discard == 0) throw new InvalidOperationException("PCM ring is smaller than one converted frame.");
        }
        if (jitter is not null && dropped > 0)
        {
            TrimmedFrames += dropped;
            fadeNextFrame |= Started;
        }
        int write = (read + count) % ring.Length;
        int first = Math.Min(written, ring.Length - write);
        scratch.AsSpan(0, first).CopyTo(ring.AsSpan(write));
        scratch.AsSpan(first, written - first).CopyTo(ring);
        count += written;
        if (!Started && count >= Math.Max(frameBytes, TargetStartupFrames * frameBytes - 8)) Started = true;
        return dropped;
    }

    public bool TryRead(out bool underflow)
    {
        underflow = false;
        if (!Started) return false;
        if (count < frameBytes)
        {
            underflow = consecutiveConcealments == 0;
            stableSince = null;
            if (jitter is not null && consecutiveConcealments < MaximumConcealmentFrames)
            {
                ConcealFrame();
                return true;
            }

            Started = false;
            consecutiveConcealments = 0;
            if (TargetStartupFrames < maximumAdaptiveStartupFrames)
            {
                SetTarget(Math.Min(maximumAdaptiveStartupFrames, TargetStartupFrames + StartupStepFrames));
            }
            return false;
        }
        ReadBufferedBytes(Output);
        if (jitter is not null)
        {
            consecutiveConcealments = 0;
            Span<float> output = MemoryMarshal.Cast<byte, float>(Output.AsSpan());
            if (fadeNextFrame)
            {
                BlendFromTail(output);
                fadeNextFrame = false;
            }
            tailLeft = output[^2];
            tailRight = output[^1];
        }
        if (TargetStartupFrames > startupFrames)
        {
            TimeSpan now = clock.Elapsed;
            stableSince ??= now;
            if (now - stableSince.Value >= StablePlaybackInterval)
            {
                // Let the existing resampler settle towards the lower target without pausing playback.
                int minimum = Math.Max(startupFrames, jitter?.RecommendedFrames ?? 0);
                if (TargetStartupFrames > minimum)
                    SetTarget(Math.Max(minimum, TargetStartupFrames - StartupStepFrames));
                stableSince = now;
            }
        }
        return true;
    }

    private void ConcealFrame()
    {
        int available = count;
        ReadBufferedBytes(Output.AsSpan(0, available));
        Span<float> output = MemoryMarshal.Cast<byte, float>(Output.AsSpan());
        int realSamples = available / sizeof(float);
        if (realSamples >= 2)
        {
            tailLeft = output[realSamples - 2];
            tailRight = output[realSamples - 1];
        }
        Span<float> missing = output[realSamples..];
        missing.Clear();
        BlendFromTail(missing);
        tailLeft = output[^2];
        tailRight = output[^1];
        fadeNextFrame = true;
        consecutiveConcealments++;
        ConcealedFrames++;
    }

    private void BlendFromTail(Span<float> output)
    {
        int fadeSamples = Math.Min(TransitionSamples, frameBytes / StereoSampleBytes);
        int samples = Math.Min(fadeSamples, output.Length / 2);
        for (int i = 0; i < samples; i++)
        {
            int index = i * 2;
            float weight = (i + 1f) / fadeSamples;
            output[index] = tailLeft * (1 - weight) + output[index] * weight;
            output[index + 1] = tailRight * (1 - weight) + output[index + 1] * weight;
        }
    }

    private void ReadBufferedBytes(Span<byte> destination)
    {
        int length = destination.Length;
        int first = Math.Min(length, ring.Length - read);
        ring.AsSpan(read, first).CopyTo(destination);
        ring.AsSpan(0, length - first).CopyTo(destination[first..]);
        read = (read + length) % ring.Length;
        count -= length;
    }

    private void SetTarget(int frames)
    {
        TargetStartupFrames = frames;
        controller.SetTargetMilliseconds((frames - 1) * frameBytes / 384);
    }
}
