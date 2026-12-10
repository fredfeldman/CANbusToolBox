using CanToolBox.Core;
using Microsoft.Win32.SafeHandles;

namespace CanToolBox.Adapters.Vector;

/// <summary>
/// An open XL channel. A CAN FD bus uses interface version 4 (XLcanRxEvent/XLcanTxEvent), a Classic
/// bus version 3 (XLevent). When another application already set the channel up, it is opened
/// without init access and keeps that application's bitrate.
/// </summary>
public sealed class VectorChannel : BusChannelBase
{
    private const int ChipStatePollMs = 500;

    /// <summary>Kvaser and Vector FD controllers run at 80 MHz; Vector takes the bitrate and segment lengths in time quanta.</summary>
    internal static readonly BitTimingConstraints FdNominal = new(80_000_000, 1, 256, 1, 63, 1, 32, 32);

    internal static readonly BitTimingConstraints FdData = new(80_000_000, 1, 256, 1, 31, 1, 16, 16);

    private readonly int _port;
    private readonly ulong _mask;
    private readonly bool _v4;
    private readonly HardwareClock _clock = new(1); // nanoseconds
    private readonly DriverEvent _notify;
    private readonly Thread _reader;
    private readonly object _txLock = new();
    private volatile bool _stop;

    private VectorChannel(int port, ulong mask, bool v4, bool initAccess, nint notifyHandle, DeviceInfo device, BusConfig config)
        : base(device, config)
    {
        _port = port;
        _mask = mask;
        _v4 = v4;
        HasInitAccess = initAccess;
        _notify = new DriverEvent(notifyHandle);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Vector {device.DeviceId} reader", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>False when another application owns the channel's settings; the bitrate is then theirs.</summary>
    public bool HasInitAccess { get; }

    /// <summary>The nominal bitrate the channel really runs at: the configured one, or the owner's when <see cref="HasInitAccess"/> is false (null if the driver did not say).</summary>
    public int? ActualNominalBitrate { get; private init; }

    /// <summary>The CAN FD data bitrate the channel really runs at; null for Classic CAN or when the driver did not say.</summary>
    public int? ActualDataBitrate { get; private init; }

    internal static VectorChannel Open(ulong mask, DeviceInfo device, BusConfig config)
    {
        if (config.XlEnabled) throw new NotSupportedException("CAN XL on Vector interfaces is not supported yet.");
        if (config.FdEnabled && !device.Capabilities.SupportsFd) throw new NotSupportedException($"{device.DisplayName} does not support CAN FD.");

        bool v4 = config.FdEnabled; // Classic CAN uses version 3 even on FD hardware, so the controller stays in Classic mode
        VectorAdapter.Check(VectorNative.OpenDriver(), "open the driver");
        int port = -1;
        try
        {
            // The receive queue is in bytes for interface version 4 and must be a power of two from 8192 to 524288
            // (vxlapi.h / XL Driver Library manual, xlOpenPort); for version 3 it is in events (a power of two).
            ulong permission = mask; // ask for init access
            VectorAdapter.Check(VectorNative.OpenPort(out port, VectorAdapter.ApplicationName, mask, ref permission,
                v4 ? 1u << 19 : 1u << 14, v4 ? VectorNative.InterfaceVersionV4 : VectorNative.InterfaceVersionV3, VectorNative.BusTypeCan), "open the channel");
            bool init = (permission & mask) != 0;
            int? actualNominal = config.NominalBitrate;
            int? actualData = config.FdEnabled ? config.DataBitrate : null;

            if (init)
            {
                if (v4)
                {
                    VectorNative.CanFdConf conf = FdConfiguration(config);
                    VectorAdapter.Check(VectorNative.CanFdSetConfiguration(port, mask, conf), "set the bitrates");
                }
                else
                {
                    VectorAdapter.Check(VectorNative.CanSetChannelBitrate(port, mask, (uint)config.NominalBitrate), "set the bitrate");
                }

                VectorAdapter.Check(VectorNative.CanSetChannelOutput(port, mask, config.ListenOnly ? VectorNative.OutputModeSilent : VectorNative.OutputModeNormal), "set the output mode");
            }
            else
            {
                if (config.ListenOnly)
                {
                    throw new IOException("Another application controls this channel, so it cannot be switched to listen-only.");
                }

                VectorNative.ChannelConfig? owner = null;
                try
                {
                    owner = VectorAdapter.ReadChannelsWithDriverOpen().FirstOrDefault(c => c.ChannelMask == mask);
                }
                catch (IOException)
                {
                    // Not readable: OwnerSettings decides whether that matters.
                }

                (actualNominal, actualData) = OwnerSettings(owner, config);
            }

            VectorAdapter.Check(VectorNative.CanSetChannelMode(port, mask, config.ReceiveOwnMessages ? 1 : 0, 0), "set transmit reporting");
            VectorAdapter.Check(VectorNative.SetNotification(port, out nint notify, 1), "set the receive event");
            var channel = new VectorChannel(port, mask, v4, init, notify, device, config)
            {
                ActualNominalBitrate = actualNominal,
                ActualDataBitrate = actualData,
            };
            VectorAdapter.Check(VectorNative.ActivateChannel(port, mask, VectorNative.BusTypeCan, VectorNative.ActivateResetClock), "activate the channel");
            channel.UpdateStatus(s => s with { State = BusState.ErrorActive });
            channel._reader.Start();
            return channel;
        }
        catch
        {
            if (port >= 0) VectorNative.ClosePort(port);
            VectorNative.CloseDriver();
            throw;
        }
    }

    /// <summary>
    /// Without init access the channel runs as its owner set it up. When CAN FD was asked for, that must be an FD
    /// setup, which only the driver's channel list can confirm; the bitrates reported are the owner's.
    /// </summary>
    /// <exception cref="IOException">CAN FD was asked for and the owner runs the channel as Classic CAN, or it cannot be told.</exception>
    internal static (int? Nominal, int? Data) OwnerSettings(VectorNative.ChannelConfig? owner, BusConfig config)
    {
        bool known = owner is { BusParamsType: VectorNative.BusTypeCan };
        if (config.FdEnabled)
        {
            if (!known)
            {
                throw new IOException("Another application owns this channel and its CAN FD setting cannot be read, so CAN FD cannot be confirmed. Close that application, or open the channel as Classic CAN.");
            }

            if (!owner!.IsFd)
            {
                throw new IOException("Another application owns this channel and runs it as Classic CAN, so CAN FD cannot be used. Close that application, or open the channel as Classic CAN.");
            }
        }

        int? nominal = known && owner!.Bitrate > 0 ? (int)owner.Bitrate : null;
        int? data = known && owner!.IsFd && owner.DataBitrate > 0 ? (int)owner.DataBitrate : null;
        return (nominal, data);
    }

    /// <summary>XLcanFdConf for a configuration. A Classic-only bus on an FD channel uses the nominal timing for both phases.</summary>
    internal static VectorNative.CanFdConf FdConfiguration(BusConfig config)
    {
        BitTimingSegments n = config.NominalSegments
            ?? BitTimingCalculator.Calculate(FdNominal, config.NominalBitrate, config.NominalSamplePoint, 0.005)
            ?? throw new NotSupportedException($"Vector cannot run at {config.NominalBitrate} bit/s.");
        int dataRate = config.FdEnabled ? config.DataBitrate : config.NominalBitrate;
        BitTimingSegments d = !config.FdEnabled ? Clamp(n)
            : config.DataSegments
              ?? BitTimingCalculator.Calculate(FdData, dataRate, config.DataSamplePoint, 0.005)
              ?? throw new NotSupportedException($"Vector cannot run the data phase at {dataRate} bit/s.");
        return new VectorNative.CanFdConf
        {
            ArbitrationBitRate = (uint)config.NominalBitrate,
            SjwAbr = (uint)n.Sjw,
            Tseg1Abr = (uint)n.Tseg1,
            Tseg2Abr = (uint)n.Tseg2,
            DataBitRate = (uint)dataRate,
            SjwDbr = (uint)d.Sjw,
            Tseg1Dbr = (uint)d.Tseg1,
            Tseg2Dbr = (uint)d.Tseg2,
        };

        // Without FD the data phase is never used, but the driver still wants values in range.
        static BitTimingSegments Clamp(BitTimingSegments s) =>
            new(s.Brp, Math.Min(s.Tseg1, FdData.Tseg1Max), Math.Min(s.Tseg2, FdData.Tseg2Max), Math.Min(s.Sjw, FdData.SjwMax));
    }

    protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            short status = Transmit(frame);
            if (status == VectorNative.Success) return;
            if (status != VectorNative.ErrQueueIsFull || attempt >= 100)
            {
                throw new IOException($"Vector could not send: {VectorNative.ErrorText(status)}");
            }

            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
    }

    private short Transmit(CanFrame frame)
    {
        lock (_txLock)
        {
            if (_v4)
            {
                VectorNative.CanTxEvent ev = ToTxEvent(frame);
                return VectorNative.CanTransmitEx(_port, _mask, 1, out _, ref ev);
            }

            VectorNative.Event classic = ToEvent(frame);
            uint count = 1;
            return VectorNative.CanTransmit(_port, _mask, ref count, ref classic);
        }
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop = true;
        bool joined = await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        VectorNative.DeactivateChannel(_port, _mask);

        // Closing the port also closes the notification event the reader waits on, and the port handle can be
        // handed out again: when the reader or a send may still use them, leave them open rather than free them under it.
        if (joined && SendsDrained)
        {
            VectorNative.ClosePort(_port);
            VectorNative.CloseDriver();
            _notify.Dispose();
        }
    }

    private void ReadLoop()
    {
        long nextChipPoll = 0;
        while (!_stop)
        {
            try
            {
                _notify.WaitOne(100);
                if (_stop) break;
                if (_v4) DrainV4();
                else DrainV3();

                long now = Environment.TickCount64;
                if (now >= nextChipPoll)
                {
                    nextChipPoll = now + ChipStatePollMs;
                    VectorNative.CanRequestChipState(_port, _mask); // answered by a chip-state event
                }
            }
            catch (Exception)
            {
                // Never let a bad event or a failing subscriber end the reader, and with it the process.
                CountAdapterError();
                Thread.Sleep(10);
            }
        }
    }

    private void DrainV4()
    {
        while (!_stop)
        {
            short status = VectorNative.CanReceive(_port, out VectorNative.CanRxEvent ev);
            if (status == VectorNative.ErrQueueIsEmpty) return;
            if (status != VectorNative.Success)
            {
                UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                return;
            }

            if ((ev.FlagsChip & VectorNative.CanQueueOverflow) != 0) CountDroppedFrames(); // the driver lost events before this one

            switch (ev.Tag)
            {
                case VectorNative.TagCanChipState:
                    ApplyChipState(ev.ChipBusStatus, ev.ChipTxErrorCounter, ev.ChipRxErrorCounter);
                    break;
                case VectorNative.TagTxError:
                    UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                    break;
                default:
                    if (FromRxEvent(ev) is { } frame) Publish(Stamp(frame, ev.TimeStamp));
                    break;
            }
        }
    }

    private void DrainV3()
    {
        while (!_stop)
        {
            uint count = 1;
            short status = VectorNative.Receive(_port, ref count, out VectorNative.Event ev);
            if (status == VectorNative.ErrQueueIsEmpty) return;
            if (status != VectorNative.Success)
            {
                UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                return;
            }

            if (ev.Tag == VectorNative.TagChipState)
            {
                ApplyChipState(ev.ChipBusStatus, ev.ChipTxErrorCounter, ev.ChipRxErrorCounter);
                continue;
            }

            if ((ev.MsgFlags & VectorNative.MsgFlagOverrun) != 0) CountDroppedFrames();
            if (FromEvent(ev) is { } frame) Publish(Stamp(frame, ev.TimeStamp));
        }
    }

    private CanFrame Stamp(CanFrame frame, ulong timeNs) =>
        frame with { TimestampNs = _clock.ToHostNs(timeNs, HostClock.NowNs), TimestampSource = TimestampSource.Hardware };

    private void ApplyChipState(byte busStatus, byte tec, byte rec)
    {
        BusState state = StateOf(busStatus);
        BusStatus current = Status;
        if (current.State != state || current.TransmitErrorCounter != tec || current.ReceiveErrorCounter != rec)
        {
            UpdateStatus(s => s with { State = state, TransmitErrorCounter = tec, ReceiveErrorCounter = rec });
        }
    }

    /// <summary>A frame from an interface-version-4 event, or null for events that are not frames.</summary>
    internal static CanFrame? FromRxEvent(in VectorNative.CanRxEvent ev)
    {
        switch (ev.Tag)
        {
            case VectorNative.TagRxError:
                return CanErrorInfo.FromVector(ev.ErrorCode).ToFrame();
            case VectorNative.TagRxOk or VectorNative.TagTxOk:
                uint flags = ev.MsgFlags;
                if ((flags & VectorNative.RxFlagEf) != 0) return CanFrame.ErrorFrame();
                ReadOnlySpan<byte> data = ev.Data;
                CanFrame frame = WireFrame.FromFields(ev.CanId & 0x1FFF_FFFF, (ev.CanId & VectorNative.ExtMsgId) != 0,
                    (flags & VectorNative.RxFlagRtr) != 0, (flags & VectorNative.RxFlagEdl) != 0,
                    (flags & VectorNative.RxFlagBrs) != 0, (flags & VectorNative.RxFlagEsi) != 0, ev.Dlc, data);
                return ev.Tag == VectorNative.TagTxOk ? frame with { Direction = FrameDirection.TxEcho } : frame;
            default:
                return null;
        }
    }

    /// <summary>A frame from an interface-version-3 event, or null for events that are not frames.</summary>
    internal static CanFrame? FromEvent(in VectorNative.Event ev)
    {
        if (ev.Tag != VectorNative.TagReceiveMsg) return null;
        ushort flags = ev.MsgFlags;
        if ((flags & VectorNative.MsgFlagTxRequest) != 0) return null;
        if ((flags & VectorNative.MsgFlagErrorFrame) != 0) return CanFrame.ErrorFrame();
        ReadOnlySpan<byte> data = ev.MsgData;
        CanFrame frame = WireFrame.FromFields(ev.MsgId & 0x1FFF_FFFF, (ev.MsgId & VectorNative.ExtMsgId) != 0,
            (flags & VectorNative.MsgFlagRemoteFrame) != 0, false, false, false, ev.MsgDlc, data);
        return (flags & VectorNative.MsgFlagTxCompleted) != 0 ? frame with { Direction = FrameDirection.TxEcho } : frame;
    }

    internal static VectorNative.CanTxEvent ToTxEvent(CanFrame frame)
    {
        uint flags = 0;
        if (frame.Format == FrameFormat.Fd)
        {
            flags |= VectorNative.TxFlagEdl;
            if (frame.BitRateSwitch) flags |= VectorNative.TxFlagBrs;
        }

        if (frame.IsRemote) flags |= VectorNative.TxFlagRtr;
        var ev = new VectorNative.CanTxEvent
        {
            Tag = VectorNative.TagTxMsg,
            TransId = 0xFFFF,
            CanId = frame.Id | (frame.IsExtended ? VectorNative.ExtMsgId : 0),
            MsgFlags = flags,
            Dlc = (byte)frame.Dlc,
        };
        frame.Data.Span.CopyTo(ev.Data);
        return ev;
    }

    internal static VectorNative.Event ToEvent(CanFrame frame)
    {
        var ev = new VectorNative.Event
        {
            Tag = VectorNative.TagTransmitMsg,
            MsgId = frame.Id | (frame.IsExtended ? VectorNative.ExtMsgId : 0),
            MsgFlags = frame.IsRemote ? VectorNative.MsgFlagRemoteFrame : (ushort)0,
            MsgDlc = (ushort)frame.Dlc,
        };
        frame.Data.Span.CopyTo(ev.MsgData);
        return ev;
    }

    internal static BusState StateOf(byte busStatus) =>
        (busStatus & VectorNative.ChipStatBusOff) != 0 ? BusState.BusOff
        : (busStatus & VectorNative.ChipStatErrorPassive) != 0 ? BusState.ErrorPassive
        : (busStatus & VectorNative.ChipStatErrorWarning) != 0 ? BusState.ErrorWarning
        : BusState.ErrorActive;

    /// <summary>Waits on the driver's notification event; the driver owns the handle.</summary>
    private sealed class DriverEvent : WaitHandle
    {
        public DriverEvent(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
    }
}
