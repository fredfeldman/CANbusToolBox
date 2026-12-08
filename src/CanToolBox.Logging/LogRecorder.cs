using System.Threading.Channels;
using CanToolBox.Core;

namespace CanToolBox.Logging;

/// <summary>Where a recording is.</summary>
public enum RecorderState
{
    /// <summary>Waiting for the start trigger; the pre-trigger buffer is filling.</summary>
    Waiting,

    /// <summary>Writing frames.</summary>
    Recording,

    /// <summary>The stop trigger has fired; writing on until the post-trigger time is up.</summary>
    PostTrigger,

    /// <summary>The stop trigger ended the recording and it does not re-arm.</summary>
    Stopped,
}

/// <summary>
/// Records frames to a log file. Frames are queued and written on a background task,
/// so a slow disk never holds up the dispatcher. Add it to a <see cref="FrameDispatcher"/> as a sink.
/// With <see cref="RecordingOptions"/> it can wait for a start trigger (keeping the traffic just before it),
/// stop on a trigger, re-arm, and split the recording into numbered files by size or time.
/// </summary>
public sealed class LogRecorder : IFrameSink, IAsyncDisposable
{
    /// <summary>Frames that may wait for the disk before new ones are dropped and counted.</summary>
    public const int QueueCapacity = 1_000_000;

    /// <summary>The most frames the pre-trigger buffer holds, whatever its time span.</summary>
    public const int PreTriggerCapacity = 2_000_000;

    private readonly Channel<Entry> _queue;
    private Task _writerTask = Task.CompletedTask;
    private readonly Func<string, LogWriterOptions, Part> _open;
    private readonly Func<long> _clock;
    private readonly Timer? _ticker;
    private readonly bool _seesEveryFrame;
    private readonly Queue<CanFrame> _ring = new();
    private readonly List<string> _files = [];
    private long _dropped;
    private long _queued;
    private long _writtenClosed;
    private long _skippedClosed;
    private int _triggers;
    private volatile int _state;
    private volatile string? _currentFile;

    // Owned by the writer task once it runs.
    private Part? _part;
    private long _partStartNs;
    private long _postEndNs;
    private int _nextNumber = 1;

    /// <summary>Records every frame that passes <paramref name="filter"/> to an open writer.</summary>
    public LogRecorder(ILogWriter writer, string path, FrameFilter? filter = null)
        : this(path, RecordingOptions.Plain with { Filter = filter ?? FrameFilter.All }, (_, _) => throw new InvalidOperationException("The recording has one file."), () => HostClock.NowNs, autoTick: false)
    {
        _part = new Part(writer, () => 0);
        AddFile(path);
        StartWriter();
    }

    private LogRecorder(string path, RecordingOptions options, Func<string, LogWriterOptions, Part> open, Func<long> clock, bool autoTick)
    {
        Path = path;
        Options = options;
        _open = open;
        _clock = clock;
        _seesEveryFrame = options.HasTriggers;
        _state = (int)(options.Start is null ? RecorderState.Recording : RecorderState.Waiting);
        _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        if (autoTick && (options.PostTrigger > TimeSpan.Zero || options.SplitAfter is not null))
        {
            _ticker = new Timer(_ => Tick(_clock()), null, 250, 250);
        }
    }

    /// <summary>Starts recording to <paramref name="path"/>; the format follows the file extension.</summary>
    public static LogRecorder Start(string path, FrameFilter? filter = null) =>
        Start(path, RecordingOptions.Plain with { Filter = filter ?? FrameFilter.All });

    /// <summary>
    /// Starts a recording. With several files (split or re-armed) they are named after <paramref name="path"/> with
    /// _001, _002 … before the extension, skipping names already taken. Without a start trigger the first file is created
    /// at once, so a path that cannot be written to throws here.
    /// </summary>
    public static LogRecorder Start(string path, RecordingOptions options) => Start(path, options, OpenFile, () => HostClock.NowNs, autoTick: true);

    internal static LogRecorder Start(string path, RecordingOptions options, Func<string, LogWriterOptions, Part> open, Func<long> clock, bool autoTick)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.SplitBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(options), options.SplitBytes, "The split size must be above 0 bytes.");
        if (options.SplitAfter is { } after && after <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), after, "The split time must be above 0.");
        LogFormats.ForPath(path); // a known format, or NotSupportedException
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (dir is not null && !Directory.Exists(dir)) throw new DirectoryNotFoundException($"The folder {dir} does not exist.");

        var recorder = new LogRecorder(path, options, open, clock, autoTick);
        try
        {
            if (options.Start is null)
            {
                // The file's start and the split timer read the same clock.
                long now = clock();
                recorder.OpenPart(now, new LogWriterOptions(DateTimeOffset.Now, now));
            }
        }
        catch
        {
            recorder._ticker?.Dispose();
            throw;
        }

        recorder.StartWriter();
        return recorder;
    }

    /// <summary>The path chosen; with several files, the name they are numbered after.</summary>
    public string Path { get; }

    public RecordingOptions Options { get; }

    public FrameFilter Filter => Options.Filter;

    public RecorderState State => (RecorderState)_state;

    /// <summary>The file being written, or null between files and while waiting for the trigger.</summary>
    public string? CurrentFile => _currentFile;

    /// <summary>Every file created so far, in order.</summary>
    public IReadOnlyList<string> Files
    {
        get
        {
            lock (_files) return [.. _files];
        }
    }

    /// <summary>How often a start or stop trigger has fired.</summary>
    public int Triggers => Volatile.Read(ref _triggers);

    /// <summary>Frames handed to the recorder that passed the filter.</summary>
    public long Recorded => Interlocked.Read(ref _queued);

    /// <summary>Frames written to the files so far.</summary>
    public long Written => Interlocked.Read(ref _writtenClosed) + (Volatile.Read(ref _part)?.Writer.Written ?? 0);

    /// <summary>Frames the format cannot hold.</summary>
    public long Skipped => Interlocked.Read(ref _skippedClosed) + (Volatile.Read(ref _part)?.Writer.Skipped ?? 0);

    /// <summary>Frames lost because the disk could not keep up.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Set when writing failed; recording has then stopped.</summary>
    public Exception? Error { get; private set; }

    public void OnFrame(CanFrame frame)
    {
        bool keep = Filter.Matches(frame);
        if (!keep && !_seesEveryFrame) return;
        if (_state == (int)RecorderState.Stopped && Error is null) return;
        if (_queue.Writer.TryWrite(new Entry(frame, keep, 0)))
        {
            if (keep) Interlocked.Increment(ref _queued);
        }
        else if (keep)
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>Lets the recorder act on the time when no frames arrive: end the post-trigger time, or a file at its split time.</summary>
    internal void Tick(long nowNs) => _queue.Writer.TryWrite(new Entry(null, false, nowNs));

    /// <summary>Writes everything queued, then closes the file.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_ticker is not null) await _ticker.DisposeAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);
    }

    private void StartWriter() => _writerTask = Task.Run(WriteLoopAsync);

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (Entry entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Error is not null) continue;
                if (entry.Frame is { } frame) Handle(frame, entry.Keep);
                else OnTick(entry.NowNs);
            }
        }
        catch (Exception ex)
        {
            // Whatever went wrong, stop taking frames so they are not queued for a writer that is gone.
            Error = ex;
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out Entry e))
            {
                if (e.Keep) Interlocked.Increment(ref _dropped);
            }
        }
        finally
        {
            try
            {
                ClosePart();
            }
            catch (Exception ex)
            {
                Error ??= ex;
            }

            _ring.Clear();
        }
    }

    private void Handle(CanFrame frame, bool keep)
    {
        switch (State)
        {
            case RecorderState.Waiting:
                if (Options.Start!.Matches(frame))
                {
                    Interlocked.Increment(ref _triggers);
                    _state = (int)RecorderState.Recording;
                    while (_ring.TryDequeue(out CanFrame? before)) Write(before);
                    if (keep) Write(frame);
                    return;
                }

                if (keep && Options.PreTrigger > TimeSpan.Zero)
                {
                    _ring.Enqueue(frame);
                    long oldest = frame.TimestampNs - Ns(Options.PreTrigger);
                    while (_ring.Count > PreTriggerCapacity || _ring.Peek().TimestampNs < oldest) _ring.Dequeue();
                }

                return;

            case RecorderState.Recording:
                if (keep) Write(frame);
                if (Options.Stop?.Matches(frame) == true)
                {
                    Interlocked.Increment(ref _triggers);
                    if (Options.PostTrigger > TimeSpan.Zero)
                    {
                        _postEndNs = frame.TimestampNs + Ns(Options.PostTrigger);
                        _state = (int)RecorderState.PostTrigger;
                    }
                    else
                    {
                        EndRun();
                    }
                }

                return;

            case RecorderState.PostTrigger:
                if (frame.TimestampNs > _postEndNs)
                {
                    EndRun();
                    if (State == RecorderState.Waiting) Handle(frame, keep);
                    return;
                }

                if (keep) Write(frame);
                return;

            default:
                return;
        }
    }

    private void OnTick(long nowNs)
    {
        if (State == RecorderState.PostTrigger && nowNs > _postEndNs) EndRun();
        else if (_part is not null && Options.SplitAfter is { } t && nowNs - _partStartNs >= Ns(t)) ClosePart();
    }

    private void Write(CanFrame frame)
    {
        if (_part is null)
        {
            OpenPart(frame.TimestampNs, null);
        }
        else if (Options.SplitAfter is { } t && frame.TimestampNs - _partStartNs >= Ns(t))
        {
            ClosePart();
            OpenPart(frame.TimestampNs, null);
        }

        _part!.Writer.Write(frame);
        if (Options.SplitBytes is { } bytes && _part.Length() >= bytes) ClosePart();
    }

    /// <summary>The stop trigger's work is done: close the file and wait for the next start, or stop.</summary>
    private void EndRun()
    {
        ClosePart();
        _state = (int)(Options.Rearm && Options.Start is not null ? RecorderState.Waiting : RecorderState.Stopped);
    }

    private void OpenPart(long startNs, LogWriterOptions? writerOptions)
    {
        // A file that starts with the pre-trigger traffic or after a split is timed from its first frame.
        writerOptions ??= new LogWriterOptions(HostClock.OriginWallClock.AddTicks(startNs / 100), startNs);
        string path = NextPath();
        Part part = _open(path, writerOptions);
        _partStartNs = startNs;
        AddFile(path);
        _currentFile = path;
        Volatile.Write(ref _part, part);
    }

    private void ClosePart()
    {
        if (_part is not { } part) return;
        long written = part.Writer.Written;
        long skipped = part.Writer.Skipped;
        Volatile.Write(ref _part, null);
        _currentFile = null;
        Interlocked.Add(ref _writtenClosed, written);
        Interlocked.Add(ref _skippedClosed, skipped);
        part.Writer.Dispose();
    }

    private string NextPath()
    {
        if (!Options.MakesSeveralFiles) return Path;
        while (true)
        {
            string candidate = NumberedPath(Path, _nextNumber++);
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>trace.blf, 7 → trace_007.blf.</summary>
    public static string NumberedPath(string path, int number)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string ext = System.IO.Path.GetExtension(path);
        return System.IO.Path.Combine(dir, $"{name}_{number:000}{ext}");
    }

    private void AddFile(string path)
    {
        lock (_files) _files.Add(path);
    }

    private static long Ns(TimeSpan t) => t.Ticks * 100;

    private static Part OpenFile(string path, LogWriterOptions options)
    {
        LogFormat format = LogFormats.ForPath(path);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        try
        {
            return new Part(format.CreateWriter(stream, options), () => stream.Position);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>One open file: its writer, and how many bytes it has taken so far.</summary>
    internal sealed record Part(ILogWriter Writer, Func<long> Length);

    private readonly record struct Entry(CanFrame? Frame, bool Keep, long NowNs);
}
