namespace CanToolBox.Core;

/// <summary>Receives every frame from every attached channel. Called from background threads; must be quick and thread-safe.</summary>
public interface IFrameSink
{
    void OnFrame(CanFrame frame);
}

/// <summary>
/// Reads the receive queue of each attached channel and hands every frame to all sinks
/// (trace, logger, decoder, scripts). One background loop runs per channel.
/// </summary>
public sealed class FrameDispatcher : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<IBusChannel, (Task Loop, CancellationTokenSource Cts)> _channels = [];
    private IFrameSink[] _sinks = [];

    /// <summary>Raised when a sink throws. The frame still reaches the other sinks.</summary>
    public event EventHandler<Exception>? SinkFailed;

    public void AddSink(IFrameSink sink)
    {
        lock (_lock) _sinks = [.. _sinks, sink];
    }

    public void RemoveSink(IFrameSink sink)
    {
        lock (_lock) _sinks = _sinks.Where(s => !ReferenceEquals(s, sink)).ToArray();
    }

    /// <summary>Starts dispatching frames from <paramref name="channel"/>.</summary>
    public void Attach(IBusChannel channel)
    {
        lock (_lock)
        {
            if (_channels.ContainsKey(channel)) return;
            var cts = new CancellationTokenSource();
            Task loop = Task.Run(() => RunAsync(channel, cts.Token));
            _channels.Add(channel, (loop, cts));
        }
    }

    /// <summary>Stops dispatching from <paramref name="channel"/>. Does not close it.</summary>
    public async Task DetachAsync(IBusChannel channel)
    {
        (Task Loop, CancellationTokenSource Cts) entry;
        lock (_lock)
        {
            if (!_channels.Remove(channel, out entry)) return;
        }

        await entry.Cts.CancelAsync().ConfigureAwait(false);
        await entry.Loop.ConfigureAwait(false);
        entry.Cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        IBusChannel[] channels;
        lock (_lock) channels = [.. _channels.Keys];
        foreach (IBusChannel channel in channels)
        {
            await DetachAsync(channel).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(IBusChannel channel, CancellationToken cancellationToken)
    {
        try
        {
            var reader = channel.Received;
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out CanFrame? frame))
                {
                    IFrameSink[] sinks = Volatile.Read(ref _sinks);
                    foreach (IFrameSink sink in sinks)
                    {
                        try
                        {
                            sink.OnFrame(frame);
                        }
                        catch (Exception ex)
                        {
                            SinkFailed?.Invoke(this, ex);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
