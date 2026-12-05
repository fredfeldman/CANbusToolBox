using CanToolBox.Core;

namespace CanToolBox.Adapters.Plin;

/// <summary>
/// An open PLIN channel. As master (the default) it sends what the tool sends: a LIN frame with data is
/// published by the master, a LIN header asks a slave to answer. Listen-only opens the hardware as a slave
/// that only receives. Every ID is set to "subscriber, automatic length" so all traffic is reported.
/// </summary>
public sealed class PlinChannel : BusChannelBase
{
    private const string ClientName = "CANbus Tool Box";

    private readonly ushort _hardware;
    private readonly byte _client;
    private readonly HardwareClock _clock = new(1000); // PLIN timestamps are microseconds
    private readonly Thread _reader;
    private volatile bool _stop;

    private PlinChannel(ushort hardware, byte client, DeviceInfo device, BusConfig config)
        : base(device, config)
    {
        _hardware = hardware;
        _client = client;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"PLIN {hardware} reader", Priority = ThreadPriority.AboveNormal };
    }

    public bool IsMaster => !Config.ListenOnly;

    internal static PlinChannel Open(ushort hardware, DeviceInfo device, BusConfig config)
    {
        if (config.NominalBitrate is < 1_000 or > 20_000) throw new ArgumentException($"{config.NominalBitrate} baud is not a LIN baud rate (1000–20000).", nameof(config));
        Check(PlinNative.RegisterClient(ClientName, 0, out byte client), "register a PLIN client");
        try
        {
            Check(PlinNative.ConnectClient(client, hardware), "connect to the LIN channel");
            byte mode = config.ListenOnly ? PlinNative.ModeSlave : PlinNative.ModeMaster;
            Check(PlinNative.InitializeHardware(client, hardware, mode, (ushort)config.NominalBitrate), "initialize the LIN channel");
            for (byte id = 0; id <= CanFrame.MaxLinId; id++)
            {
                var entry = new PlinNative.LinFrameEntry
                {
                    FrameId = id,
                    Length = 8,
                    Direction = PlinNative.DirSubscriberAutoLength,
                    ChecksumType = LinBus.AlwaysClassic(id) ? PlinNative.ChecksumClassic : PlinNative.ChecksumAuto,
                };
                PlinNative.SetFrameEntry(client, hardware, ref entry); // not allowed for every ID on every device; the rest still work
            }

            Check(PlinNative.SetClientFilter(client, hardware, ulong.MaxValue), "set the receive filter");
            var channel = new PlinChannel(hardware, client, device, config);
            channel.UpdateStatus(s => s with { State = BusState.ErrorActive });
            channel._reader.Start();
            return channel;
        }
        catch
        {
            PlinNative.DisconnectClient(client, hardware);
            PlinNative.RemoveClient(client);
            throw;
        }
    }

    protected override unsafe ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        if (!IsMaster) throw new InvalidOperationException("Only a LIN master can send; the channel was opened listen-only (as a slave).");
        var msg = new PlinNative.LinMsg
        {
            FrameId = LinBus.ProtectedId(frame.Id),
            Length = (byte)(frame.IsRemote ? Math.Max(frame.Dlc, 1) : frame.Length),
            Direction = frame.IsRemote ? PlinNative.DirSubscriberAutoLength : PlinNative.DirPublisher,
            ChecksumType = frame.Flags.HasFlag(FrameFlags.LinClassicChecksum) ? PlinNative.ChecksumClassic : PlinNative.ChecksumEnhanced,
        };
        ReadOnlySpan<byte> data = frame.Data.Span;
        for (int i = 0; i < data.Length; i++) msg.Data[i] = data[i];
        if (!frame.IsRemote) Check(PlinNative.CalculateChecksum(ref msg), "calculate the checksum");
        Check(PlinNative.Write(_client, _hardware, ref msg), "send the LIN frame");
        // The hardware reports the frame itself once it is on the bus (as a published frame), so no echo here.
        return ValueTask.CompletedTask;
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop = true;

        // The client is a number the API checks on every call, so it is released even if the reader is late.
        await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        PlinNative.DisconnectClient(_client, _hardware);
        PlinNative.RemoveClient(_client);
    }

    private void ReadLoop()
    {
        while (!_stop)
        {
            try
            {
                ReadOnce();
            }
            catch (Exception)
            {
                // Never let a bad message or a failing subscriber end the reader, and with it the process.
                CountAdapterError();
                Thread.Sleep(10);
            }
        }
    }

    private void ReadOnce()
    {
        int status = PlinNative.Read(_client, out PlinNative.LinRcvMsg msg);
        if (status == PlinNative.ErrRcvQueueEmpty)
        {
            Thread.Sleep(1);
            return;
        }

        if (status != PlinNative.Ok)
        {
            CountAdapterError();
            Thread.Sleep(10);
            return;
        }

        if (msg.HardwareHandle != _hardware) return;
        if (msg.Type is PlinNative.MsgOverrun or PlinNative.MsgQueueOverrun or PlinNative.MsgClientQueueOverrun)
        {
            CountDroppedFrames();
            return;
        }

        if (msg.Type != PlinNative.MsgStandard) return;
        if (DirectionOf(msg.Direction, Config.ReceiveOwnMessages) is not FrameDirection direction) return;
        if (ToFrame(msg) is not CanFrame frame) return;
        long now = HostClock.NowNs;
        Publish(frame with
        {
            TimestampNs = _clock.ToHostNs(msg.TimeStamp, now),
            TimestampSource = TimestampSource.Hardware,
            Direction = direction,
        });
    }

    /// <summary>
    /// Frames this channel published itself come back as publisher-direction messages: they are the
    /// channel's own transmissions, kept only when <see cref="BusConfig.ReceiveOwnMessages"/> is on.
    /// </summary>
    internal static FrameDirection? DirectionOf(byte direction, bool receiveOwnMessages) =>
        direction == PlinNative.DirPublisher
            ? receiveOwnMessages ? FrameDirection.TxEcho : null
            : FrameDirection.Rx;

    internal static unsafe CanFrame? ToFrame(in PlinNative.LinRcvMsg msg)
    {
        uint id = msg.FrameId & 0x3Fu;
        int errors = msg.ErrorFlags;
        if (errors != 0)
        {
            LinError kind = (errors & (PlinNative.ErrSlaveNotResponding | PlinNative.ErrTimeout)) != 0 ? LinError.NoResponse
                : (errors & PlinNative.ErrChecksum) != 0 ? LinError.Checksum
                : (errors & (PlinNative.ErrIdParityBit0 | PlinNative.ErrIdParityBit1)) != 0 ? LinError.Parity
                : (errors & PlinNative.ErrInconsistentSync) != 0 ? LinError.Sync
                : (errors & (PlinNative.ErrGroundShort | PlinNative.ErrVbatShort | PlinNative.ErrOtherResponse)) != 0 ? LinError.Bit
                : (errors & PlinNative.ErrSlotDelay) != 0 ? LinError.IncompleteResponse
                : LinError.Other;
            return CanFrame.LinErrorFrame(id, kind);
        }

        int length = Math.Min((int)msg.Length, 8);
        byte[] data = new byte[length];
        fixed (byte* p = msg.Data)
        {
            for (int i = 0; i < length; i++) data[i] = p[i];
        }

        return CanFrame.Lin(id, data, msg.ChecksumType == PlinNative.ChecksumClassic);
    }

    private static void Check(int status, string what)
    {
        if (status != PlinNative.Ok) throw new InvalidOperationException($"Could not {what}: {PlinNative.ErrorText(status)}");
    }
}
