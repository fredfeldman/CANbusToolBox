using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Network;

/// <summary>
/// cannelloni over UDP: frames from a Linux SocketCAN interface packed into datagrams. Each datagram has a
/// 5-byte header (version 2, op code 0 = data, sequence number, frame count big-endian) followed by frames:
/// the SocketCAN <c>can_id</c> (big-endian, with the EFF 0x80000000 and RTR 0x40000000 flags), the length
/// (with 0x80 set for CAN FD), for CAN FD a flags byte (0x01 BRS, 0x02 ESI), then the data.
/// </summary>
public sealed class CannelloniChannel : BusChannelBase
{
    internal const byte Version = 2;
    internal const byte OpData = 0;
    internal const int HeaderSize = 5;
    internal const uint EffFlag = 0x8000_0000;
    internal const uint RtrFlag = 0x4000_0000;
    internal const uint ErrFlag = 0x2000_0000;
    internal const byte FdLengthFlag = 0x80;
    internal const byte FdBrs = 0x01;
    internal const byte FdEsi = 0x02;

    private readonly UdpClient _udp;
    private readonly IPEndPoint _remote;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sendLock = new();
    private Task? _receiveLoop;
    private byte _sequence;

    private CannelloniChannel(DeviceInfo device, BusConfig config, UdpClient udp, IPEndPoint remote)
        : base(device, config)
    {
        _udp = udp;
        _remote = remote;
    }

    /// <summary>Datagrams that were not cannelloni data packets.</summary>
    public long BadPackets { get; private set; }

    internal static async Task<CannelloniChannel> OpenAsync(DeviceInfo device, BusConfig config, NetworkEndpoint endpoint, CancellationToken ct)
    {
        IPAddress address = IPAddress.TryParse(endpoint.Host, out IPAddress? parsed)
            ? parsed
            : (await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
              ?? throw new IOException($"Cannot find the address of '{endpoint.Host}'.");
        var udp = new UdpClient(address.AddressFamily);
        try
        {
            udp.Client.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, endpoint.LocalPort));
        }
        catch (SocketException ex)
        {
            udp.Dispose();
            throw new IOException($"Cannot listen on UDP port {endpoint.LocalPort}: {ex.Message}", ex);
        }

        IgnoreConnectionResets(udp.Client);
        var channel = new CannelloniChannel(device, config, udp, new IPEndPoint(address, endpoint.Port));
        channel.UpdateStatus(s => s with { State = BusState.ErrorActive });
        channel._receiveLoop = Task.Run(channel.ReceiveLoopAsync);
        return channel;
    }

    protected override ValueTask SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        byte[] packet;
        lock (_sendLock) packet = BuildPacket(_sequence++, [frame]);
        _udp.Send(packet, packet.Length, _remote);
        if (Config.ReceiveOwnMessages)
        {
            Publish(frame with { Direction = FrameDirection.TxEcho, TimestampNs = HostClock.NowNs, TimestampSource = TimestampSource.Host });
        }

        return ValueTask.CompletedTask;
    }

    protected override async ValueTask CloseCoreAsync()
    {
        _stop.Cancel();
        _udp.Dispose();
        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException or SocketException)
            {
                // Closing the socket ends the loop this way.
            }
        }

        _stop.Dispose();
    }

    internal static byte[] BuildPacket(byte sequence, IReadOnlyList<CanFrame> frames)
    {
        int size = HeaderSize + frames.Sum(f => 5 + (f.Format == FrameFormat.Fd ? 1 : 0) + f.Length);
        byte[] packet = new byte[size];
        packet[0] = Version;
        packet[1] = OpData;
        packet[2] = sequence;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(3), (ushort)frames.Count);
        int pos = HeaderSize;
        foreach (CanFrame f in frames)
        {
            if (f.Format is not (FrameFormat.Classic or FrameFormat.Fd) || f.IsError)
            {
                throw new NotSupportedException("cannelloni carries Classic CAN and CAN FD data and remote frames only.");
            }

            uint canId = f.Id | (f.IsExtended ? EffFlag : 0) | (f.IsRemote ? RtrFlag : 0);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(pos), canId);
            pos += 4;
            bool fd = f.Format == FrameFormat.Fd;
            // SocketCAN keeps the DLC in len for remote frames and the byte count otherwise.
            int len = f.IsRemote ? Math.Min(f.Dlc, 8) : f.Length;
            packet[pos++] = (byte)(len | (fd ? FdLengthFlag : 0));
            if (fd) packet[pos++] = (byte)((f.BitRateSwitch ? FdBrs : 0) | (f.ErrorStateIndicator ? FdEsi : 0));
            f.Data.Span.CopyTo(packet.AsSpan(pos));
            pos += f.Length;
        }

        return packet;
    }

    /// <summary>The frames in a data packet; null when it is not a version 2 data packet or is cut short.</summary>
    internal static List<CanFrame>? ParsePacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderSize || packet[0] != Version || packet[1] != OpData) return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet[3..]);
        var frames = new List<CanFrame>(count);
        int pos = HeaderSize;
        for (int i = 0; i < count; i++)
        {
            if (pos + 5 > packet.Length) return null;
            uint canId = BinaryPrimitives.ReadUInt32BigEndian(packet[pos..]);
            byte lenByte = packet[pos + 4];
            pos += 5;
            bool fd = (lenByte & FdLengthFlag) != 0;
            int len = lenByte & 0x7F;
            byte fdFlags = 0;
            if (fd)
            {
                if (pos >= packet.Length) return null;
                fdFlags = packet[pos++];
            }

            bool extended = (canId & EffFlag) != 0;
            bool remote = !fd && (canId & RtrFlag) != 0;
            int dataLength = remote ? 0 : len;
            if (pos + dataLength > packet.Length || len > (fd ? CanFrame.MaxFdLength : 15)) return null;
            ReadOnlySpan<byte> data = packet.Slice(pos, dataLength);
            pos += dataLength;
            if ((canId & ErrFlag) != 0)
            {
                frames.Add(CanErrorInfo.FromSocketCan(canId, data[..Math.Min(8, data.Length)]).ToFrame());
                continue;
            }

            uint id = canId & (extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId);
            frames.Add(fd
                ? WireFrame.FromLength(id, extended, false, true, (fdFlags & FdBrs) != 0, (fdFlags & FdEsi) != 0, len, data)
                : WireFrame.FromLength(id, extended, remote, false, false, false, Math.Min(len, 8), data));
        }

        return frames;
    }

    /// <summary>Socket errors in a row (with growing pauses, about 5 s in all) after which the channel gives up.</summary>
    internal const int MaxReceiveFailures = 10;

    /// <summary>
    /// Windows reports an ICMP "port unreachable" for an earlier send as an error on the next receive, over and
    /// over while the far end is not listening yet. Turn that off (SIO_UDP_CONNRESET), so a receive error is real.
    /// </summary>
    private static void IgnoreConnectionResets(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        try
        {
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // Not available: such errors are then skipped in the receive loop.
        }
    }

    private async Task ReceiveLoopAsync()
    {
        CancellationToken ct = _stop.Token;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue; // ICMP port unreachable from the far end; keep listening
            }
            catch (SocketException)
            {
                // A persistent error would spin this loop: pause a little longer each time, then give up.
                if (++failures >= MaxReceiveFailures)
                {
                    if (!IsDisposed) UpdateStatus(s => s with { State = BusState.Stopped, AdapterErrors = s.AdapterErrors + 1 });
                    break;
                }

                CountAdapterError();
                try
                {
                    await Task.Delay(Math.Min(1000, 10 << failures), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            try
            {
                Handle(result);
            }
            catch (Exception)
            {
                // A failing status subscriber must not end the receive loop.
                CountAdapterError();
            }
        }
    }

    private void Handle(UdpReceiveResult result)
    {
        if (!result.RemoteEndPoint.Address.Equals(_remote.Address) && !IPAddress.IsLoopback(_remote.Address)) return;
        List<CanFrame>? frames = ParsePacket(result.Buffer);
        if (frames is null)
        {
            BadPackets++;
            CountAdapterError();
            return;
        }

        long now = HostClock.NowNs;
        foreach (CanFrame frame in frames) Publish(frame with { TimestampNs = now, TimestampSource = TimestampSource.Host });
    }
}
