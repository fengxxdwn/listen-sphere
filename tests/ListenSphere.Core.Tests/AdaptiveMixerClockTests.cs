using ListenSphere.Audio.Abstractions;
using ListenSphere.Audio.Engine;
using System.Runtime.InteropServices;
using Xunit;

namespace ListenSphere.Core.Tests;

[Collection("Audio performance")]
public sealed class AdaptiveMixerClockTests
{
    [Fact]
    public void ShortBluetoothGap_PreservesPartialAudioAndResumesWithoutRebuffering()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, playoutClock: clock);
        Guid session = Guid.NewGuid();
        mixer.RegisterStream(session, preferredStartupFrames: 2, maximumAdaptiveStartupFrames: 4);
        byte[] input = ConstantFrame(0.5f);
        byte[] output = new byte[3840];
        mixer.Enqueue(session, input, 0);
        clock.Elapsed += TimeSpan.FromMilliseconds(10);
        mixer.Enqueue(session, input, 480);

        Assert.True(mixer.TryMixNext(output));
        clock.Elapsed += TimeSpan.FromMilliseconds(10);
        Assert.True(mixer.TryMixNext(output));
        Assert.Equal(0.5f, MemoryMarshal.Cast<byte, float>(output)[100]);
        clock.Elapsed += TimeSpan.FromMilliseconds(10);
        Assert.True(mixer.TryMixNext(output));
        Assert.Equal(0f, MemoryMarshal.Cast<byte, float>(output)[300]);

        clock.Elapsed += TimeSpan.FromMilliseconds(10);
        mixer.Enqueue(session, input, 1_440);
        Assert.True(mixer.TryMixNext(output));
        Assert.InRange(MemoryMarshal.Cast<byte, float>(output)[0], 0f, 0.02f);
        Assert.Equal(0.5f, MemoryMarshal.Cast<byte, float>(output)[300]);
        RemoteMixerStreamStatistics stats = mixer.GetStreamStatistics(session);
        Assert.Equal(2, stats.TargetStartupFrames);
        Assert.Equal(1, stats.Underflows);
        Assert.Equal(2, stats.ConcealedFrames);
    }

    [Fact]
    public void BluetoothBurst_LimitsBacklogAndKeepsLatestAudio()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, maximumFrames: 30, playoutClock: clock);
        Guid session = Guid.NewGuid();
        mixer.RegisterStream(session, preferredStartupFrames: 12, maximumAdaptiveStartupFrames: 18);
        byte[] old = ConstantFrame(0.1f);
        byte[] latest = ConstantFrame(0.5f);
        byte[] output = new byte[3840];

        for (ulong i = 0; i < 30; i++)
            mixer.Enqueue(session, i < 14 ? old : latest, i * 480);

        RemoteMixerStreamStatistics stats = mixer.GetStreamStatistics(session);
        Assert.Equal(16, stats.BufferedFrames);
        Assert.Equal(14, stats.TrimmedFrames);
        Assert.True(mixer.TryMixNext(output));
        Assert.Equal(0.5f, MemoryMarshal.Cast<byte, float>(output)[300]);
    }

    [Fact]
    public void ArrivalVariation_CanRaiseBluetoothTargetBeforeTheFirstUnderflow()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, maximumFrames: 30, playoutClock: clock);
        Guid session = Guid.NewGuid();
        mixer.RegisterStream(session, preferredStartupFrames: 12, maximumAdaptiveStartupFrames: 18);
        byte[] input = new byte[3840];

        for (int i = 0; i < 50; i++)
        {
            clock.Elapsed = TimeSpan.FromMilliseconds(i * 10 + (i >= 30 ? 140 : 0));
            mixer.Enqueue(session, input, (ulong)i * 480);
        }

        RemoteMixerStreamStatistics stats = mixer.GetStreamStatistics(session);
        Assert.Equal(16, stats.TargetStartupFrames);
        Assert.Equal(0, stats.Underflows);
        Assert.InRange(stats.BufferedFrames, 1, 20);
    }

    [Fact]
    public void AdaptiveStartup_IncreasesOnlyForTheAffectedStreamAndReturnsToBaseline()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, startupFrames: 6, maximumFrames: 30, playoutClock: clock);
        Guid bluetooth = Guid.NewGuid();
        Guid network = Guid.NewGuid();
        mixer.RegisterStream(bluetooth, preferredStartupFrames: 12, maximumAdaptiveStartupFrames: 18);
        mixer.RegisterStream(network);
        byte[] input = new byte[3840];
        byte[] output = new byte[3840];
        ulong timestamp = 0;

        for (int targetFrames = 12; targetFrames <= 18; targetFrames += 2)
        {
            for (int i = 0; i < targetFrames - 2; i++)
            {
                QueueFrame();
                Assert.False(mixer.TryMixNext(output));
            }
            QueueFrame();
            QueueFrame();
            Assert.True(mixer.TryMixNext(output));
            while (mixer.TryMixNext(output)) clock.Elapsed += TimeSpan.FromMilliseconds(10);

            Assert.Equal(Math.Min(18, targetFrames + 2), mixer.GetStreamStatistics(bluetooth).TargetStartupFrames);
            Assert.Equal(6, mixer.GetStreamStatistics(network).TargetStartupFrames);
        }

        for (int i = 0; i < 18; i++) QueueFrame();
        Assert.True(mixer.TryMixNext(output));
        for (int targetFrames = 16; targetFrames >= 12; targetFrames -= 2)
        {
            for (int tick = 0; tick < 3_000; tick++)
            {
                QueueFrame();
                Assert.True(mixer.TryMixNext(output));
            }
            Assert.Equal(targetFrames, mixer.GetStreamStatistics(bluetooth).TargetStartupFrames);
        }
        Assert.Equal(4, mixer.GetStreamStatistics(bluetooth).Underflows);
        Assert.Equal(0, mixer.GetStreamStatistics(network).Underflows);

        void QueueFrame()
        {
            clock.Elapsed += TimeSpan.FromMilliseconds(10);
            mixer.Enqueue(bluetooth, input, timestamp);
            timestamp += 480;
        }
    }

    [Fact]
    public void FourIndependentSources_TwoHoursOfPcm_StayBounded()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, startupFrames: 6, maximumFrames: 24, playoutClock: clock);
        int[] ppms = [-300, -100, 100, 300];
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var sent = new int[4];
        byte[] input = new byte[3840], output = new byte[3840];
        for (int source = 0; source < 4; source++)
        {
            mixer.RegisterStream(ids[source]);
            for (int i = 0; i < 6; i++) mixer.Enqueue(ids[source], input, (ulong)sent[source]++ * 480);
        }
        for (int tick = 1; tick <= 720000; tick++)
        {
            clock.Elapsed = TimeSpan.FromMilliseconds(tick * 10);
            for (int source = 0; source < 4; source++)
            {
                int due = 6 + (int)Math.Floor(tick * (1 + ppms[source] / 1_000_000d) + Math.Sin(tick * .137 + source) * .3);
                while (sent[source] < due) mixer.Enqueue(ids[source], input, (ulong)sent[source]++ * 480);
            }
            Assert.True(mixer.TryMixNext(output));
            if (tick % 6000 == 0) Assert.InRange(mixer.Statistics.BufferedFrames, 8, 40);
        }
        Assert.Equal(0, mixer.Statistics.StreamOverflows);
        Assert.Equal(0, mixer.Statistics.StreamUnderflows);
        Assert.Equal(720000, mixer.Statistics.MixedFrames);
    }

    [Fact]
    public void TimestampedMixer_AfterWarmup_DoesNotAllocatePerFrame()
    {
        var clock = new VirtualClock();
        var mixer = new RemotePcmMixer(3840, playoutClock: clock);
        Guid id = Guid.NewGuid();
        byte[] pcm = new byte[3840], output = new byte[3840];
        mixer.Enqueue(id, pcm, 0);
        for (int i = 1; i <= 10000; i++)
        { clock.Elapsed = TimeSpan.FromMilliseconds(i * 10); mixer.Enqueue(id, pcm, (ulong)i * 480); mixer.TryMixNext(output); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 10001; i <= 20000; i++)
        { clock.Elapsed = TimeSpan.FromMilliseconds(i * 10); mixer.Enqueue(id, pcm, (ulong)i * 480); mixer.TryMixNext(output); }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private sealed class VirtualClock : IPlayoutClock { public TimeSpan Elapsed { get; set; } }

    private static byte[] ConstantFrame(float value)
    {
        byte[] frame = new byte[3840];
        MemoryMarshal.Cast<byte, float>(frame.AsSpan()).Fill(value);
        return frame;
    }
}
