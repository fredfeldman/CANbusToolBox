using CanToolBox.Core;
using Microsoft.Win32.SafeHandles;

namespace CanToolBox.Adapters.Kvaser;

/// <summary>
/// An open CANlib channel. One handle is shared by the reader thread and senders, with every call
/// made under a lock; the reader sleeps on the driver's receive event.
/// </summary>
public sealed class KvaserChannel : BusChannelBase
{
    private const int StatusPollMs = 250;

    private readonly int _handle;
    private readonly object _lock = new();
    private readonly HardwareClock _clock = new(1000, 32); // microsecond timer in a 32-bit field
    private readonly DriverEvent _received;
    private readonly Thread _reader;
    private volatile bool _stop;

    private KvaserChannel(int handle, nint eventHandle, DeviceInfo device, BusConfig config)
        : base(device, config)
    {
        _handle = handle;
        _received = new DriverEvent(eventHandle);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Kvaser {device.DeviceId} reader", Priority = ThreadPriority.AboveNormal };
    }

    internal static unsafe KvaserChannel Open(int channel, DeviceInfo device, BusConfig config)
    {
        if (config.XlEnabled) throw new NotSupportedException("Kvaser interfaces do not support CAN XL yet.");
        if (config.FdEnabled && !device.Capabilities.SupportsFd) throw new NotSupportedException($"{device.DisplayName} does not support CAN FD.");

        int flags = KvaserNative.OpenAcceptVirtual | (config.FdEnabled ? KvaserNative.OpenCanFd : 0);
        int handle = KvaserNative.OpenChannel(channel, flags);
        if (handle < 0) throw new IOException($"CANlib could not open {device.DisplayName}: {KvaserNative.ErrorText(handle)}");

        try
        {
            (int freq, uint tseg1, uint tseg2, uint sjw) = KvaserTiming.Nominal(config);
            Check(KvaserNative.SetBusParams(handle, freq, tseg1, tseg2, sjw, 1, 0), "set the bitrate");
            if (config.FdEnabled)
            {
                (int dFreq, uint dTseg1, uint dTseg2, uint dSjw) = KvaserTiming.Data(config);
                Check(KvaserNative.SetBusParamsFd(handle, dFreq, dTseg1, dTseg2, dSjw), "set the data bitrate");
            }

            Check(KvaserNative.SetBusOutputControl(handle, config.ListenOnly ? KvaserNative.DriverSilent : KvaserNative.DriverNormal), "set the output mode");

            uint scale = 1; // timestamps in microseconds
            Check(KvaserNative.IoCtl(handle, KvaserNative.IoctlSetTimerScale, &scale, sizeof(uint)), "set the timer resolution");
            uint txAck = config.ReceiveOwnMessages ? 1u : 0u;
            Check(KvaserNative.IoCtl(handle, KvaserNative.IoctlSetTxAck, &txAck, sizeof(uint)), "set transmit acknowledgements");

            nint eventHandle = 0;
            Check(KvaserNative.IoCtl(handle, KvaserNative.IoctlGetEventHandle, &eventHandle, (uint)sizeof(nint)), "get the receive event");

            var result = new KvaserChannel(handle, eventHandle, device, config);
            Check(KvaserNative.BusOn(handle), "go bus on");
            result.UpdateStatus(s => s with { State = BusState.ErrorActive });
            result._reader.Start();
            return result;
        }
        catch
        {
            KvaserNative.Close(handle);
            throw;
        }
    }

    protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        (int id, uint dlc, uint flags) = ToNative(frame);
        byte[] data = frame.Data.ToArray();
        for (int attempt = 0; ; attempt++)
        {
            int status = WriteOnce(id, data, dlc, flags);
            if (status == KvaserNative.Ok) return;
            if (status != KvaserNative.ErrTxBufferOverflow || attempt >= 100)
            {
                throw new IOException($"Kvaser could not send: {KvaserNative.ErrorText(status)}");
            }

            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
    }

    private unsafe int WriteOnce(int id, byte[] data, uint dlc, uint flags)
    {
        lock (_lock)
        {
            fixed (byte* p = data)
            {
                return KvaserNative.Write(_handle, id, p, dlc, flags);
            }
        }
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop = true;
        bool joined = await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        bool release = joined && SendsDrained;
        lock (_lock)
        {
            KvaserNative.BusOff(_handle);

            // canClose also closes the event handle the reader waits on, and the handle number can be handed out
            // again: when the reader or a send may still use them, leave them open rather than free them under it.
            if (release) KvaserNative.Close(_handle);
        }

        if (release) _received.Dispose();
    }

    private void ReadLoop()
    {
        long nextStatusPoll = 0;
        byte[] buffer = new byte[64];
        while (!_stop)
        {
            try
            {
                _received.WaitOne(100);
                if (_stop) break;
                Drain(buffer);

                long now = Environment.TickCount64;
                if (now >= nextStatusPoll)
                {
                    nextStatusPoll = now + StatusPollMs;
                    PollStatus();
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

    private unsafe void Drain(byte[] buffer)
    {
        while (!_stop)
        {
            int status;
            int id;
            uint dlc, flags, time;
            lock (_lock)
            {
                fixed (byte* p = buffer)
                {
                    status = KvaserNative.Read(_handle, out id, p, out dlc, out flags, out time);
                }
            }

            if (status == KvaserNative.ErrNoMsg) return;
            if (status != KvaserNative.Ok)
            {
                UpdateStatus(s => s with { AdapterErrors = s.AdapterErrors + 1 });
                return;
            }

            if ((flags & KvaserNative.MsgErrOverrun) != 0) CountDroppedFrames();
            CanFrame? frame = FromNative(id, dlc, flags, buffer);
            if (frame is null) continue;
            if (frame.Direction == FrameDirection.TxEcho && !Config.ReceiveOwnMessages) continue;
            Publish(frame with { TimestampNs = _clock.ToHostNs(time, HostClock.NowNs), TimestampSource = TimestampSource.Hardware });
        }
    }

    private void PollStatus()
    {
        uint flags, tec, rec;
        int s1, s2;
        lock (_lock)
        {
            s1 = KvaserNative.ReadStatus(_handle, out flags);
            s2 = KvaserNative.ReadErrorCounters(_handle, out tec, out rec, out _);
        }

        if (s1 != KvaserNative.Ok) return;
        BusState state = StateOf(flags);
        int? t = s2 == KvaserNative.Ok ? (int)tec : null;
        int? r = s2 == KvaserNative.Ok ? (int)rec : null;
        BusStatus current = Status;
        if (current.State != state || current.TransmitErrorCounter != t || current.ReceiveErrorCounter != r)
        {
            UpdateStatus(s => s with { State = state, TransmitErrorCounter = t, ReceiveErrorCounter = r });
        }
    }

    /// <summary>Turns a CANlib message into a frame (no timestamp); null for messages that are not frames.</summary>
    internal static CanFrame? FromNative(int id, uint dlc, uint flags, ReadOnlySpan<byte> data)
    {
        if ((flags & KvaserNative.MsgErrorFrame) != 0) return CanFrame.ErrorFrame();
        if ((flags & KvaserNative.MsgTxRq) != 0) return null; // "queued for sending" notices; the TXACK follows
        bool extended = (flags & KvaserNative.MsgExt) != 0;
        bool fd = (flags & KvaserNative.FdMsgFdf) != 0;

        // CANlib gives FD lengths in bytes and Classic lengths as the DLC.
        CanFrame frame = fd
            ? WireFrame.FromLength((uint)id, extended, false, true, (flags & KvaserNative.FdMsgBrs) != 0, (flags & KvaserNative.FdMsgEsi) != 0, (int)dlc, data)
            : WireFrame.FromFields((uint)id, extended, (flags & KvaserNative.MsgRtr) != 0, false, false, false, (int)Math.Min(dlc, 15), data);
        return (flags & KvaserNative.MsgTxAck) != 0 ? frame with { Direction = FrameDirection.TxEcho } : frame;
    }

    internal static (int Id, uint Dlc, uint Flags) ToNative(CanFrame frame)
    {
        uint flags = frame.IsExtended ? KvaserNative.MsgExt : KvaserNative.MsgStd;
        if (frame.IsRemote) flags |= KvaserNative.MsgRtr;
        uint dlc;
        if (frame.Format == FrameFormat.Fd)
        {
            flags |= KvaserNative.FdMsgFdf;
            if (frame.BitRateSwitch) flags |= KvaserNative.FdMsgBrs;
            dlc = (uint)frame.Length;
        }
        else
        {
            dlc = (uint)Math.Min(frame.Dlc, 8); // DLC 9–15 needs canOPEN_ACCEPT_LARGE_DLC, which is not used
        }

        return ((int)frame.Id, dlc, flags);
    }

    internal static BusState StateOf(uint flags) =>
        (flags & KvaserNative.StatBusOff) != 0 ? BusState.BusOff
        : (flags & KvaserNative.StatErrorPassive) != 0 ? BusState.ErrorPassive
        : (flags & KvaserNative.StatErrorWarning) != 0 ? BusState.ErrorWarning
        : BusState.ErrorActive;

    private static void Check(int status, string what)
    {
        if (status != KvaserNative.Ok) throw new IOException($"Kvaser could not {what}: {KvaserNative.ErrorText(status)}");
    }

    /// <summary>Waits on the driver's own event; CANlib owns and closes the handle.</summary>
    private sealed class DriverEvent : WaitHandle
    {
        public DriverEvent(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
    }
}
