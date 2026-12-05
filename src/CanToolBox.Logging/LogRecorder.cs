using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>
/// Records frames to a log file. Frames are queued and written on a background task,
/// so a slow disk never holds up the dispatcher. Add it to a <see cref="FrameDispatcher"/> as a sink.
/// </summary>
public sealed class LogRecorder : IFrameSink, IAsyncDisposable
{
    /// <summary>Frames that may wait for the disk before new ones are dropped and counted.</summary>
    public const int QueueCapacity = 1_000_000;

    private readonly ILogWriter _writer;
    private readonly Channel<CanFrame> _queue;
    private readonly Task _writerTask;
    private long _dropped;
    private long _queued;

    public LogRecorder(ILogWriter writer, string path, FrameFilter? filter = null)
    {
        _writer = writer;
        Path = path;
        Filter = filter ?? FrameFilter.All;
        _queue = Channel.CreateBounded<CanFrame>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    /// <summary>Starts recording to <paramref name="path"/>; the format follows the file extension.</summary>
    public static LogRecorder Start(string path, FrameFilter? filter = null) =>
        new(LogFormats.CreateWriter(path, LogWriterOptions.Now()), path, filter);

    public string Path { get; }

    public FrameFilter Filter { get; }

    /// <summary>Frames handed to the recorder that passed the filter.</summary>
    public long Recorded => Interlocked.Read(ref _queued);

    /// <summary>Frames written to the file so far.</summary>
    public long Written => _writer.Written;

    /// <summary>Frames the format cannot hold.</summary>
    public long Skipped => _writer.Skipped;

    /// <summary>Frames lost because the disk could not keep up.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Set when writing failed; recording has then stopped.</summary>
    public Exception? Error { get; private set; }

    public void OnFrame(CanFrame frame)
    {
        if (!Filter.Matches(frame)) return;
        if (_queue.Writer.TryWrite(frame)) Interlocked.Increment(ref _queued);
        else Interlocked.Increment(ref _dropped);
    }

    /// <summary>Writes everything queued, then closes the file.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (CanFrame frame in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Error is null) _writer.Write(frame);
            }
        }
        catch (Exception ex)
        {
            // Whatever went wrong, stop taking frames so they are not queued for a writer that is gone.
            Error = ex;
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out _)) Interlocked.Increment(ref _dropped);
        }
        finally
        {
            try
            {
                _writer.Dispose();
            }
            catch (Exception ex)
            {
                Error ??= ex;
            }
        }
    }
}
