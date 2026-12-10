using CanToolBox.Core;

namespace CanToolBox.Adapters.Pcan;

/// <summary>An open PCAN channel. Frames are read on a dedicated thread that wakes on the driver's receive event.</summary>
public sealed class PcanChannel : BusChannelBase
{
    private const int StatusPollMs = 250;

    private readonly ushort _handle;
    private readonly bool _fd;
    private readonly AutoResetEvent _received = new(false);
    private readonly HardwareClock _clock = new(1000); // PCAN timestamps are microseconds
    private readonly Thread _reader;
    private volatile bool _stop;
    private bool _hardwareEcho;

    private PcanChannel(ushort handle, DeviceInfo device, BusConfig config)
        : base(device, config)
    {
        _handle = handle;
        _fd = config.FdEnabled;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"PCAN 0x{handle:X} reader", Priority = ThreadPriority.AboveNormal };
    }

    public string? ApiVersion { get; private set; }

    internal static PcanChannel Open(ushort handle, DeviceInfo device, BusConfig config)
    {
        if (config.XlEnabled) throw new NotSupportedException("PCAN interfaces do not support CAN XL.");
        if (config.FdEnabled && !device.Capabilities.SupportsFd) throw new NotSupportedException($"{device.DisplayName} does not support CAN FD.");

        // Listen-only has to be chosen before the channel is initialized.
        Check(PcanNative.SetUInt32(handle, PcanNative.ParamListenOnly, config.ListenOnly ? PcanNative.ParameterOn : PcanNative.ParameterOff), "set listen-only mode");

        uint status = config.FdEnabled
            ? PcanNative.InitializeFd(handle, PcanTiming.FdBitrate(config))
            : PcanNative.Initialize(handle, PcanTiming.Btr0Btr1(config), 0, 0, 0);
        Check(status, "open the channel");

        var channel = new PcanChannel(handle, device, config);
        try
        {
            channel.Start();
        }
        catch
        {
            PcanNative.Uninitialize(handle);
            channel._received.Dispose();
            throw;
        }

        return channel;
    }

    private void Start()
    {
        ApiVersion = PcanNative.GetString(PcanNative.NoneBus, PcanNative.ParamApiVersion);
        PcanNative.SetUInt32(_handle, PcanNative.ParamAllowErrorFrames, PcanNative.ParameterOn); // not every device has it
        if (Config.ReceiveOwnMessages)
        {
            // Echo frames come from the device once the frame is on the bus; older drivers lack them.
            _hardwareEcho = PcanNative.SetUInt32(_handle, PcanNative.ParamAllowEchoFrames, PcanNative.ParameterOn) == PcanNative.Ok;
        }

        // PCAN-Basic takes the event handle as a 32-bit value, even in 64-bit processes.
        uint eventHandle = (uint)_received.SafeWaitHandle.DangerousGetHandle().ToInt64();
        Check(PcanNative.SetUInt32(_handle, PcanNative.ParamReceiveEvent, eventHandle), "set the receive event");
        UpdateStatus(s => s with { State = BusState.ErrorActive });
        _reader.Start();
    }

    protected override ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken) => SendWithRetryAsync(frame, cancellationToken);

    private async ValueTask SendWithRetryAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            uint status = Write(frame);
            if (status == PcanNative.Ok) break;
            bool full = (status & (PcanNative.XmtFull | PcanNative.QXmtFull)) != 0;
            if (!full || attempt >= 100) throw new IOException($"PCAN could not send: {PcanNative.ErrorText(status)}");
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }

        if (Config.ReceiveOwnMessages && !_hardwareEcho)
        {
            Publish(frame with { Direction = FrameDirection.TxEcho, TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
        }
    }

    private uint Write(CanFrame frame)
    {
        if (_fd)
        {
            PcanNative.MsgFd fd = ToNativeFd(frame);
            return PcanNative.WriteFd(_handle, fd);
        }

        PcanNative.Msg msg = ToNative(frame);
        return PcanNative.Write(_handle, msg);
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop = true;
        _received.Set();
        bool joined = await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);

        // The channel handle is only a number: calls on it after this fail cleanly, so it is always released.
        PcanNative.Uninitialize(_handle);

        // A reader that did not stop may still wait on the event; leak it rather than free a handle in use.
        if (joined) _received.Dispose();
    }

    private void ReadLoop()
    {
        long nextStatusPoll = 0;
        while (!_stop)
        {
            try
            {
                _received.WaitOne(100);
                if (_stop) break;
                Drain();

                long now = Environment.TickCount64;
                if (now >= nextStatusPoll)
                {
                    nextStatusPoll = now + StatusPollMs;
                    BusState state = StateOf(PcanNative.GetStatus(_handle));
                    if (Status.State != state) UpdateStatus(s => s with { State = state });
                }
            }
            catch (Exception)
            {
                // Never let a bad message or a failing subscriber end the reader, and with it the process.
                CountAdapterError();
                Thread.Sleep(10);
            }
        }
    }

    private void Drain()
    {
        while (!_stop)
        {
            uint status;
            CanFrame? frame;
            if (_fd)
            {
                status = PcanNative.ReadFd(_handle, out PcanNative.MsgFd msg, out ulong micros);
                frame = status == PcanNative.Ok ? FromNative(msg, micros) : null;
            }
            else
            {
                status = PcanNative.Read(_handle, out PcanNative.Msg msg, out PcanNative.Timestamp ts);
                frame = status == PcanNative.Ok ? FromNative(msg, ts.TotalMicroseconds) : null;
            }

            if ((status & PcanNative.QRcvEmpty) != 0) return;
            if ((status & (PcanNative.Overrun | PcanNative.QOverrun)) != 0)
            {
                CountDroppedFrames();
            }

            if (frame is null)
            {
                const uint busStates = PcanNative.BusLight | PcanNative.BusHeavy | PcanNative.BusPassive | PcanNative.BusOff;
                if ((status & busStates) != 0)
                {
                    // The bus state stays in every read result until it changes, so reading again would spin:
                    // note the state and wait for the next receive event instead.
                    BusState state = StateOf(status);
                    if (Status.State != state) UpdateStatus(s => s with { State = state });
                    return;
                }

                if (status != PcanNative.Ok && (status & (PcanNative.Overrun | PcanNative.QOverrun)) == 0)
                {
                    CountAdapterError();
                    return;
                }

                continue; // a status message was taken from the queue, or an overrun was reported once: read on
            }

            if (frame.Direction == FrameDirection.TxEcho && !Config.ReceiveOwnMessages) continue;
            Publish(frame);
        }
    }

    private CanFrame? FromNative(PcanNative.Msg msg, ulong micros)
    {
        ReadOnlySpan<byte> data = msg.Data;
        return Convert(msg.Id, msg.MsgType, Math.Min((int)msg.Len, 8), data, micros, fd: false);
    }

    private CanFrame? FromNative(PcanNative.MsgFd msg, ulong micros)
    {
        ReadOnlySpan<byte> data = msg.Data;
        return Convert(msg.Id, msg.MsgType, msg.Dlc, data, micros, fd: true);
    }

    private CanFrame? Convert(uint id, byte type, int dlc, ReadOnlySpan<byte> data, ulong micros, bool fd)
    {
        if ((type & PcanNative.MsgStatus) != 0) return null; // bus state changes; polled with CAN_GetStatus instead
        CanFrame frame = MapMessage(id, type, dlc, data, fd);
        return frame with
        {
            TimestampNs = _clock.ToHostNs(micros, HostClock.NowNs),
            TimestampSource = TimestampSource.Hardware,
        };
    }

    /// <summary>Turns a PCAN message into a frame (no timestamp). <paramref name="dlc"/> is LEN for Classic and the DLC code for FD.</summary>
    internal static CanFrame MapMessage(uint id, byte type, int dlc, ReadOnlySpan<byte> data, bool fdChannel)
    {
        if ((type & PcanNative.MsgErrFrame) != 0)
        {
            // PCAN error frames carry the error type in the ID, and direction, position and counters in the payload.
            return CanErrorInfo.FromPcan(id, data[..Math.Min(Math.Min(8, data.Length), Math.Max(0, fdChannel ? Dlc.ToLength(dlc, FrameFormat.Fd) : dlc))]).ToFrame();
        }

        bool extended = (type & PcanNative.MsgExtended) != 0;
        bool fd = (type & PcanNative.MsgFdFlag) != 0;
        CanFrame frame = WireFrame.FromFields(id, extended, (type & PcanNative.MsgRtr) != 0, fd,
            (type & PcanNative.MsgBrs) != 0, (type & PcanNative.MsgEsi) != 0, dlc, data);
        return (type & PcanNative.MsgEcho) != 0 ? frame with { Direction = FrameDirection.TxEcho } : frame;
    }

    internal static PcanNative.Msg ToNative(CanFrame frame)
    {
        var msg = new PcanNative.Msg
        {
            Id = frame.Id,
            MsgType = TypeOf(frame),
            Len = (byte)Math.Min(frame.Dlc, 8),
        };
        frame.Data.Span.CopyTo(msg.Data);
        return msg;
    }

    internal static PcanNative.MsgFd ToNativeFd(CanFrame frame)
    {
        var msg = new PcanNative.MsgFd
        {
            Id = frame.Id,
            MsgType = TypeOf(frame),
            Dlc = (byte)frame.Dlc,
        };
        frame.Data.Span.CopyTo(msg.Data);
        return msg;
    }

    private static byte TypeOf(CanFrame frame)
    {
        byte type = frame.IsExtended ? PcanNative.MsgExtended : PcanNative.MsgStandard;
        if (frame.IsRemote) type |= PcanNative.MsgRtr;
        if (frame.Format == FrameFormat.Fd)
        {
            type |= PcanNative.MsgFdFlag;
            if (frame.BitRateSwitch) type |= PcanNative.MsgBrs;
            if (frame.ErrorStateIndicator) type |= PcanNative.MsgEsi;
        }

        return type;
    }

    internal static BusState StateOf(uint status) =>
        (status & PcanNative.BusOff) != 0 ? BusState.BusOff
        : (status & PcanNative.BusPassive) != 0 ? BusState.ErrorPassive
        : (status & (PcanNative.BusHeavy | PcanNative.BusLight)) != 0 ? BusState.ErrorWarning
        : BusState.ErrorActive;

    private static void Check(uint status, string what)
    {
        if (status != PcanNative.Ok) throw new IOException($"PCAN could not {what}: {PcanNative.ErrorText(status)}");
    }
}
