using System.Diagnostics;
using ListenSphere.Protocol;
using ListenSphere.Windows.Bluetooth;
using Xunit;

namespace ListenSphere.Windows.TechnicalTests;

public sealed class BluetoothQualityTests
{
    [Fact]
    public async Task AudioQueue_OverflowStaysWithinSessionAndReadySessionsTakeTurns()
    {
        var queue = new BluetoothAudioFrameQueue(capacityPerSession: 2);
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        var firstMonitor = new BluetoothSessionMonitor(first, AudioCodec.ImaAdpcm, 1, 480);
        var secondMonitor = new BluetoothSessionMonitor(second, AudioCodec.ImaAdpcm, 1, 480);

        queue.Enqueue(Frame(first, 0), firstMonitor);
        queue.Enqueue(Frame(second, 0), secondMonitor);
        queue.Enqueue(Frame(first, 480), firstMonitor);
        queue.Enqueue(Frame(first, 960), firstMonitor);
        queue.Enqueue(Frame(second, 480), secondMonitor);
        queue.Complete();

        Assert.Equal(1, firstMonitor.GetStatistics().QueueDrops);
        Assert.Equal(0, secondMonitor.GetStatistics().QueueDrops);
        Assert.Equal(2, firstMonitor.GetStatistics().QueueDepth);
        Assert.Equal(2, secondMonitor.GetStatistics().QueueDepth);
        var received = new List<(Guid Session, ulong Timestamp)>();
        await foreach (BluetoothPcm16Frame frame in queue.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            received.Add((frame.SessionId, frame.Timestamp));
        }

        Assert.Equal([(first, 480UL), (second, 0UL), (first, 960UL), (second, 480UL)], received);
        Assert.Equal(0, firstMonitor.GetStatistics().QueueDepth);
        Assert.Equal(0, secondMonitor.GetStatistics().QueueDepth);
    }

    [Fact]
    public async Task AudioQueue_RemovingSessionDiscardsOnlyItsPendingFrames()
    {
        var queue = new BluetoothAudioFrameQueue(capacityPerSession: 2);
        Guid disconnected = Guid.NewGuid();
        Guid active = Guid.NewGuid();
        var disconnectedMonitor = new BluetoothSessionMonitor(disconnected, AudioCodec.ImaAdpcm, 1, 480);
        var activeMonitor = new BluetoothSessionMonitor(active, AudioCodec.ImaAdpcm, 1, 480);
        queue.Enqueue(Frame(disconnected, 0), disconnectedMonitor);
        queue.Enqueue(Frame(active, 480), activeMonitor);
        queue.RemoveSession(disconnected);
        queue.Complete();

        var received = new List<BluetoothPcm16Frame>();
        await foreach (BluetoothPcm16Frame frame in queue.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            received.Add(frame);
        }

        Assert.Equal(active, Assert.Single(received).SessionId);
        Assert.Equal(0, disconnectedMonitor.GetStatistics().QueueDepth);
        Assert.Equal(0, disconnectedMonitor.GetStatistics().QueueDrops);
    }

    [Fact]
    public void TimestampTracker_DetectsMissingFrameAndArrivalJitter()
    {
        var tracker = new BluetoothTimestampQualityTracker(480);
        long tenMilliseconds = Stopwatch.Frequency / 100;

        tracker.Observe(0, 0);
        tracker.Observe(480, tenMilliseconds);
        tracker.Observe(1_440, tenMilliseconds * 2);
        tracker.Observe(1_920, tenMilliseconds * 7);

        Assert.Equal(1, tracker.TimestampGaps);
        Assert.True(tracker.EstimatedJitterMilliseconds > 0);
        Assert.InRange(tracker.EstimatedJitterMilliseconds, 0, 10);
        Assert.Equal(1, tracker.LateArrivals);
        Assert.Equal(50d, tracker.MaximumArrivalIntervalMilliseconds, precision: 1);
    }

    private static BluetoothPcm16Frame Frame(Guid sessionId, ulong timestamp) =>
        new(sessionId, sessionId, timestamp, AudioCodec.ImaAdpcm, 1, []);
}
