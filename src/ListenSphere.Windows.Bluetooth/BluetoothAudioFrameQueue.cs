using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace ListenSphere.Windows.Bluetooth;

internal sealed class BluetoothAudioFrameQueue(int capacityPerSession)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, LinkedListNode<PendingFrames>> sessions = [];
    private readonly LinkedList<PendingFrames> readySessions = [];
    private readonly Channel<bool> framesAvailable = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Enqueue(BluetoothPcm16Frame frame, BluetoothSessionMonitor monitor)
    {
        lock (gate)
        {
            if (!sessions.TryGetValue(frame.SessionId, out LinkedListNode<PendingFrames>? node))
            {
                node = new(new PendingFrames(monitor));
                sessions.Add(frame.SessionId, node);
            }

            PendingFrames pending = node.Value;
            if (pending.Frames.Count == capacityPerSession)
            {
                pending.Frames.Dequeue();
                pending.Monitor.RecordQueueDrop();
            }

            pending.Frames.Enqueue(frame);
            pending.Monitor.SetQueueDepth(pending.Frames.Count);
            if (node.List is null)
            {
                readySessions.AddLast(node);
                framesAvailable.Writer.TryWrite(true);
            }
        }
    }

    public void RemoveSession(Guid sessionId)
    {
        lock (gate)
        {
            if (sessions.Remove(sessionId, out LinkedListNode<PendingFrames>? node))
            {
                if (node.List is not null) readySessions.Remove(node);
                node.Value.Monitor.SetQueueDepth(0);
            }
        }
    }

    public async IAsyncEnumerable<BluetoothPcm16Frame> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDequeue(out BluetoothPcm16Frame? frame))
            {
                yield return frame;
                continue;
            }

            if (!await framesAvailable.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                yield break;
            }

            framesAvailable.Reader.TryRead(out _);
        }
    }

    public void Complete() => framesAvailable.Writer.TryComplete();

    private bool TryDequeue([NotNullWhen(true)] out BluetoothPcm16Frame? frame)
    {
        lock (gate)
        {
            if (readySessions.First is not { } node)
            {
                frame = null;
                return false;
            }

            readySessions.RemoveFirst();
            PendingFrames pending = node.Value;
            frame = pending.Frames.Dequeue();
            pending.Monitor.SetQueueDepth(pending.Frames.Count);
            if (pending.Frames.Count > 0)
            {
                // Give every other ready session a turn before taking another frame from this one.
                readySessions.AddLast(node);
            }

            return true;
        }
    }

    private sealed class PendingFrames(BluetoothSessionMonitor monitor)
    {
        public BluetoothSessionMonitor Monitor { get; } = monitor;
        public Queue<BluetoothPcm16Frame> Frames { get; } = new();
    }
}
