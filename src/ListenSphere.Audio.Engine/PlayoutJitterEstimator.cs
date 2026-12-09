namespace ListenSphere.Audio.Engine;

/// <summary>Estimates how much recent arrival variation the playout buffer needs to absorb.</summary>
internal sealed class PlayoutJitterEstimator(int frameSamples)
{
    private const int WindowSize = 50;
    private const int MarginFrames = 2;
    private readonly double[] offsets = new double[WindowSize];
    private TimeSpan origin;
    private ulong originTimestamp;
    private int count;

    public int RecommendedFrames { get; private set; }

    public void Observe(ulong timestamp, TimeSpan arrival)
    {
        if (count == 0 || timestamp < originTimestamp)
        {
            origin = arrival;
            originTimestamp = timestamp;
            count = 0;
        }

        double frameDurationMs = frameSamples / 48d;
        offsets[count++] = (arrival - origin).TotalMilliseconds - (timestamp - originTimestamp) / 48d;
        if (count < offsets.Length) return;

        // A percentile range avoids treating an isolated stall as the steady buffer requirement.
        offsets.AsSpan().Sort();
        double variation = offsets[47] - offsets[5];
        RecommendedFrames = (int)Math.Ceiling(variation / frameDurationMs) + MarginFrames;
        count = 0;
    }

    public void Reset()
    {
        count = 0;
        RecommendedFrames = 0;
    }
}
