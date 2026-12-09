using ListenSphere.Audio.Abstractions;
using System.Runtime.InteropServices;

namespace ListenSphere.Audio.Engine;

public sealed record RemoteMixerStatistics(
    long MixedFrames,
    long StreamUnderflows,
    long StreamOverflows,
    long ClippedSamples,
    int ActiveStreams,
    int BufferedFrames);

public readonly record struct RemoteMixerStreamStatistics(
    int TargetStartupFrames, int BufferedFrames, long Underflows, long ConcealedFrames = 0, long TrimmedFrames = 0);

/// <summary>
/// Aligns independent remote streams to a fixed playback clock and mixes Float32 PCM.
/// </summary>
public sealed class RemotePcmMixer(
    int frameBytes,
    int startupFrames = 2,
    int maximumFrames = 12,
    bool hardClipOutput = true, IPlayoutClock? playoutClock = null)
{
    private readonly object gate = new();
    private readonly IPlayoutClock clock = playoutClock ?? new StopwatchPlayoutClock();
    private readonly Dictionary<Guid, StreamBuffer> streams = [];
    private long mixedFrames;
    private long streamUnderflows;
    private long streamOverflows;
    private long clippedSamples;

    public RemoteMixerStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                return new RemoteMixerStatistics(
                    mixedFrames,
                    streamUnderflows,
                    streamOverflows,
                    clippedSamples,
                    streams.Count,
                    streams.Values.Sum(stream => stream.Adaptive?.BufferedFrames ?? stream.Frames.Count));
            }
        }
    }

    public RemoteMixerStreamStatistics GetStreamStatistics(Guid sessionId)
    {
        lock (gate)
        {
            return streams.TryGetValue(sessionId, out StreamBuffer? stream)
                ? new RemoteMixerStreamStatistics(
                    stream.Adaptive?.TargetStartupFrames ?? stream.StartupFrames,
                    stream.Adaptive?.BufferedFrames ?? stream.Frames.Count,
                    stream.Underflows,
                    stream.Adaptive?.ConcealedFrames ?? 0,
                    stream.Adaptive?.TrimmedFrames ?? 0)
                : default;
        }
    }

    public void RegisterStream(Guid sessionId, int? preferredStartupFrames = null, int? maximumAdaptiveStartupFrames = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(sessionId, Guid.Empty);
        int requestedStartup = Math.Clamp(
            preferredStartupFrames ?? startupFrames,
            1,
            maximumFrames);
        lock (gate)
        {
            if (streams.TryGetValue(sessionId, out StreamBuffer? existing))
            {
                if (requestedStartup > existing.StartupFrames)
                {
                    existing.StartupFrames = requestedStartup;
                    if (existing.Adaptive is not null) existing.Adaptive.StartupFrames = requestedStartup;
                    if (existing.Frames.Count < requestedStartup)
                    {
                        existing.Started = false;
                    }
                }
                return;
            }

            int adaptiveLimit = Math.Clamp(maximumAdaptiveStartupFrames ?? requestedStartup, requestedStartup, maximumFrames);
            streams.Add(sessionId, new StreamBuffer(requestedStartup, adaptiveLimit));
        }
    }

    public void RemoveStream(Guid sessionId)
    {
        lock (gate)
        {
            streams.Remove(sessionId);
        }
    }

    public void Enqueue(Guid sessionId, byte[] pcm) => EnqueueCore(sessionId, pcm, null);

    /// <summary>Enables per-source clock correction for timestamped remote audio.</summary>
    public void Enqueue(Guid sessionId, byte[] pcm, ulong timestamp) => EnqueueCore(sessionId, pcm, timestamp);

    private void EnqueueCore(Guid sessionId, byte[] pcm, ulong? timestamp)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length != frameBytes)
        {
            throw new ArgumentException($"Expected exactly {frameBytes} PCM bytes.", nameof(pcm));
        }

        lock (gate)
        {
            if (!streams.TryGetValue(sessionId, out StreamBuffer? stream))
            {
                stream = new StreamBuffer(startupFrames, startupFrames);
                streams.Add(sessionId, stream);
            }

            if (timestamp.HasValue)
            {
                stream.Adaptive ??= new AdaptivePcmStreamBuffer(frameBytes, stream.StartupFrames,
                    maximumFrames, clock, stream.MaximumAdaptiveStartupFrames);
                streamOverflows += stream.Adaptive.Enqueue(pcm, timestamp.Value);
                return;
            }

            while (stream.Frames.Count >= maximumFrames)
            {
                stream.Frames.Dequeue();
                streamOverflows++;
            }

            stream.Frames.Enqueue(pcm);
            if (!stream.Started && stream.Frames.Count >= stream.StartupFrames)
            {
                stream.Started = true;
            }
        }
    }

    public bool TryMixNext(Span<byte> output)
    {
        if (output.Length != frameBytes || output.Length % sizeof(float) != 0)
        {
            throw new ArgumentException($"Expected exactly {frameBytes} PCM bytes.", nameof(output));
        }

        lock (gate)
        {
            output.Clear();
            Span<float> mixed = MemoryMarshal.Cast<byte, float>(output);
            var mixedAny = false;
            foreach (StreamBuffer stream in streams.Values)
            {
                byte[]? frame;
                if (stream.Adaptive is { } adaptive)
                {
                    bool hasAudio = adaptive.TryRead(out bool underflow);
                    if (underflow)
                    {
                        streamUnderflows++;
                        stream.Underflows++;
                    }
                    if (!hasAudio) continue;
                    frame = adaptive.Output;
                }
                else
                {
                    if (!stream.Started) continue;
                    if (!stream.Frames.TryDequeue(out frame))
                    {
                        streamUnderflows++;
                        stream.Underflows++;
                        stream.Started = false;
                        continue;
                    }
                }
                mixedAny = true;
                ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(frame);
                for (var index = 0; index < mixed.Length; index++)
                {
                    float sample = float.IsFinite(samples[index]) ? samples[index] : 0f;
                    mixed[index] += sample;
                }
            }

            if (!mixedAny)
            {
                return false;
            }

            for (var index = 0; index < mixed.Length; index++)
            {
                if (mixed[index] > 1f)
                {
                    clippedSamples++;
                    if (hardClipOutput)
                    {
                        mixed[index] = 1f;
                    }
                }
                else if (mixed[index] < -1f)
                {
                    clippedSamples++;
                    if (hardClipOutput)
                    {
                        mixed[index] = -1f;
                    }
                }
            }

            mixedFrames++;
            return true;
        }
    }

    private sealed class StreamBuffer(int startupFrames, int maximumAdaptiveStartupFrames)
    {
        public Queue<byte[]> Frames { get; } = [];
        public AdaptivePcmStreamBuffer? Adaptive { get; set; }
        public int StartupFrames { get; set; } = startupFrames;
        public int MaximumAdaptiveStartupFrames { get; } = maximumAdaptiveStartupFrames;
        public long Underflows { get; set; }
        public bool Started { get; set; }
    }
}
