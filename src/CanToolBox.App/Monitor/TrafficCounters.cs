using CanToolBox.Core;

namespace CanToolBox.App.Monitor;

/// <summary>Counts received, sent and error frames. Thread-safe.</summary>
public sealed class TrafficCounters : IFrameSink
{
    private long _rx;
    private long _tx;
    private long _errors;

    public long Rx => Interlocked.Read(ref _rx);

    public long Tx => Interlocked.Read(ref _tx);

    public long Errors => Interlocked.Read(ref _errors);

    public void OnFrame(CanFrame frame)
    {
        if (frame.IsError) Interlocked.Increment(ref _errors);
        else if (frame.Direction == FrameDirection.Rx) Interlocked.Increment(ref _rx);
        else Interlocked.Increment(ref _tx);
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _rx, 0);
        Interlocked.Exchange(ref _tx, 0);
        Interlocked.Exchange(ref _errors, 0);
    }
}
