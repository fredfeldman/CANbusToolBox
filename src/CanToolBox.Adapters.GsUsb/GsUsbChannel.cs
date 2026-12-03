using System.Collections.Concurrent;
using CanToolBox.Core;

namespace CanToolBox.Adapters.GsUsb;

/// <summary>
/// An open gs_usb channel. Each frame sent carries an echo ID; the device hands the frame back with
/// that ID once it has gone out, which frees the slot. At most <see cref="MaxInFlight"/> frames wait at a
/// time, the same as the Linux driver. One channel per device can be open at a time.
/// </summary>
public sealed class GsUsbChannel : BusChannelBase
{
    public const int MaxInFlight = 10;

    private readonly GsUsbDevice _device;
    private readonly byte _channel;
    private readonly bool _timestamps;
    private readonly HardwareClock _clock = new(1000, 32); // 32-bit microsecond counter
    private readonly SemaphoreSlim _slots = new(MaxInFlight, MaxInFlight);
    private readonly ConcurrentQueue<uint> _freeIds = new(Enumerable.Range(0, MaxInFlight).Select(i => (uint)i));
    private readonly ConcurrentDictionary<uint, bool> _inFlight = new();
    private readonly object _writeLock = new();
    private readonly Thread _reader;
    private volatile bool _stop;

    private GsUsbChannel(GsUsbDevice device, byte channel, bool timestamps, DeviceInfo info, BusConfig config)
        : base(info, config)
    {
        _device = device;
        _channel = channel;
        _timestamps = timestamps;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"gs_usb CAN{channel + 1} reader", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Firmware version from the device configuration.</summary>
    public uint FirmwareVersion { get; private set; }

    internal static GsUsbChannel Open(string path, byte channel, DeviceInfo info, BusConfig config)
    {
        if (config.XlEnabled) throw new NotSupportedException("gs_usb adapters do not support CAN XL.");
        if (GsUsbAdapter.OpenDevices.ContainsKey(path)) throw new InvalidOperationException("A channel of this adapter is already open; one at a time is supported.");

        GsUsbDevice device = GsUsbDevice.Open(path);
        try
        {
            device.ControlOut(GsUsbProtocol.ReqHostFormat, 1, GsUsbProtocol.UInt32(GsUsbProtocol.HostFormatMagic));
            GsUsbProtocol.DeviceConfig dc = GsUsbProtocol.ParseDeviceConfig(device.ControlIn(GsUsbProtocol.ReqDeviceConfig, 1, 12));
            if (channel >= dc.ChannelCount) throw new IOException($"The adapter has {dc.ChannelCount} channel(s), not {channel + 1}.");

            GsUsbProtocol.BtConst bt = GsUsbProtocol.ParseBtConst(device.ControlIn(GsUsbProtocol.ReqBtConst, channel, 40));
            if (config.FdEnabled)
            {
                if ((bt.Features & GsUsbProtocol.FeatureFd) == 0) throw new NotSupportedException($"{info.DisplayName} does not support CAN FD.");
                if ((bt.Features & GsUsbProtocol.FeatureBtConstExt) != 0)
                {
                    bt = GsUsbProtocol.ParseBtConst(device.ControlIn(GsUsbProtocol.ReqBtConstExt, channel, 72));
                }
            }

            if (config.ListenOnly && (bt.Features & GsUsbProtocol.FeatureListenOnly) == 0)
            {
                throw new NotSupportedException($"{info.DisplayName} has no listen-only mode.");
            }

            // Stop the channel first, in case an earlier session left it running.
            device.ControlOut(GsUsbProtocol.ReqMode, channel, GsUsbProtocol.Mode(GsUsbProtocol.ModeReset, 0));

            BitTimingSegments nominal = GsUsbProtocol.Segments(bt.Nominal, bt.NominalBrpInc, config.NominalBitrate, config.NominalSamplePoint, config.NominalSegments, "nominal");
            device.ControlOut(GsUsbProtocol.ReqBitTiming, channel, GsUsbProtocol.BitTiming(nominal));
            if (config.FdEnabled)
            {
                BitTimingConstraints dataLimits = bt.Data ?? bt.Nominal;
                BitTimingSegments data = GsUsbProtocol.Segments(dataLimits, bt.DataBrpInc, config.DataBitrate, config.DataSamplePoint, config.DataSegments, "data");
                device.ControlOut(GsUsbProtocol.ReqDataBitTiming, channel, GsUsbProtocol.BitTiming(data));
            }

            if (config.Termination is bool on && (bt.Features & GsUsbProtocol.FeatureTermination) != 0)
            {
                device.ControlOut(GsUsbProtocol.ReqSetTermination, channel, GsUsbProtocol.UInt32(on ? 1u : 0u));
            }

            bool timestamps = (bt.Features & GsUsbProtocol.FeatureHwTimestamp) != 0;
            uint flags = 0;
            if (timestamps) flags |= GsUsbProtocol.FeatureHwTimestamp;
            if (config.FdEnabled) flags |= GsUsbProtocol.FeatureFd;
            if (config.ListenOnly) flags |= GsUsbProtocol.FeatureListenOnly;
            if ((bt.Features & GsUsbProtocol.FeatureBerrReporting) != 0) flags |= GsUsbProtocol.FeatureBerrReporting;

            device.SetTimeout(device.InPipe, 200);
            device.SetTimeout(device.OutPipe, 1000);
            device.ControlOut(GsUsbProtocol.ReqMode, channel, GsUsbProtocol.Mode(GsUsbProtocol.ModeStart, flags));

            var result = new GsUsbChannel(device, channel, timestamps, info, config) { FirmwareVersion = dc.SoftwareVersion };
            GsUsbAdapter.OpenDevices[path] = [info];
            result.UpdateStatus(s => s with { State = BusState.ErrorActive });
            result._reader.Start();
            return result;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    protected override async ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("The adapter's transmit queue is full: frames are not going out (no other node acknowledging, or bus off).");
        }

        if (!_freeIds.TryDequeue(out uint echoId))
        {
            _slots.Release();
            throw new InvalidOperationException("No free echo ID.");
        }

        _inFlight[echoId] = true;
        try
        {
            byte[] transfer = GsUsbProtocol.EncodeFrame(frame, echoId, _channel);
            lock (_writeLock) _device.Write(transfer);
        }
        catch
        {
            ReleaseSlot(echoId);
            throw;
        }
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop = true;
        await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        try
        {
            _device.ControlOut(GsUsbProtocol.ReqMode, _channel, GsUsbProtocol.Mode(GsUsbProtocol.ModeReset, 0));
        }
        catch (IOException)
        {
            // Unplugged: nothing to stop.
        }

        _device.Dispose();
        GsUsbAdapter.OpenDevices.TryRemove(_device.Path, out _);
        _slots.Dispose();
    }

    private void ReleaseSlot(uint echoId)
    {
        if (_inFlight.TryRemove(echoId, out _))
        {
            _freeIds.Enqueue(echoId);
            _slots.Release();
        }
    }

    private void ReadLoop()
    {
        byte[] buffer = new byte[512]; // a multiple of the 64-byte packet size, larger than any frame
        while (!_stop)
        {
            int length;
            try
            {
                length = _device.Read(buffer);
            }
            catch (IOException)
            {
                if (_stop) return;
                UpdateStatus(s => s with { State = BusState.Stopped, AdapterErrors = s.AdapterErrors + 1 });
                return; // the device is gone
            }

            if (length == 0) continue;
            GsUsbProtocol.Received? r = GsUsbProtocol.DecodeFrame(buffer.AsSpan(0, length), _timestamps);
            if (r is null || r.Channel != _channel) continue;
            Handle(r);
        }
    }

    private void Handle(GsUsbProtocol.Received r)
    {
        if (r.EchoId is uint echo) ReleaseSlot(echo);
        if (r.Overflow) UpdateStatus(s => s with { DroppedFrames = s.DroppedFrames + 1 });
        if (r.State is not null || r.Tec is not null)
        {
            UpdateStatus(s => s with
            {
                State = r.State ?? s.State,
                TransmitErrorCounter = r.Tec ?? s.TransmitErrorCounter,
                ReceiveErrorCounter = r.Rec ?? s.ReceiveErrorCounter,
            });
        }

        if (r.Frame is not { } frame) return;
        if (frame.Direction == FrameDirection.TxEcho && !Config.ReceiveOwnMessages) return;
        long now = HostClock.NowNs;
        Publish(r.TimestampMicros is uint ts
            ? frame with { TimestampNs = _clock.ToHostNs(ts, now), TimestampSource = TimestampSource.Hardware }
            : frame with { TimestampNs = now, TimestampSource = TimestampSource.Host });
    }
}
