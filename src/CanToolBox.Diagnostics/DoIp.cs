using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace CanToolBox.Diagnostics;

/// <summary>Constants and names of Diagnostics over IP (ISO 13400-2).</summary>
public static class DoIp
{
    /// <summary>UDP_DISCOVERY and TCP_DATA.</summary>
    public const int Port = 13400;

    public const byte Version2010 = 0x01;
    public const byte Version2012 = 0x02;
    public const byte Version2019 = 0x03;

    /// <summary>The version a tester may put on a vehicle identification request when it does not know the entity's.</summary>
    public const byte AnyVersion = 0xFF;

    public const int HeaderLength = 8;

    /// <summary>The usual external test equipment address.</summary>
    public const ushort DefaultTesterAddress = 0x0E80;

    // Payload types.
    public const ushort GenericNack = 0x0000;
    public const ushort VehicleIdRequest = 0x0001;
    public const ushort VehicleIdRequestByEid = 0x0002;
    public const ushort VehicleIdRequestByVin = 0x0003;
    public const ushort VehicleAnnouncement = 0x0004;
    public const ushort RoutingActivationRequest = 0x0005;
    public const ushort RoutingActivationResponse = 0x0006;
    public const ushort AliveCheckRequest = 0x0007;
    public const ushort AliveCheckResponse = 0x0008;
    public const ushort EntityStatusRequest = 0x4001;
    public const ushort EntityStatusResponse = 0x4002;
    public const ushort PowerModeRequest = 0x4003;
    public const ushort PowerModeResponse = 0x4004;
    public const ushort DiagnosticMessage = 0x8001;
    public const ushort DiagnosticAck = 0x8002;
    public const ushort DiagnosticNack = 0x8003;

    // Generic header negative acknowledge codes.
    public const byte NackIncorrectPattern = 0x00;
    public const byte NackUnknownPayloadType = 0x01;
    public const byte NackMessageTooLarge = 0x02;
    public const byte NackOutOfMemory = 0x03;
    public const byte NackInvalidPayloadLength = 0x04;

    // Routing activation response codes.
    public const byte RoutingUnknownSource = 0x00;
    public const byte RoutingNoFreeSocket = 0x01;
    public const byte RoutingSourceDiffers = 0x02;
    public const byte RoutingSourceOnOtherSocket = 0x03;
    public const byte RoutingMissingAuthentication = 0x04;
    public const byte RoutingConfirmationRejected = 0x05;
    public const byte RoutingUnsupportedType = 0x06;
    public const byte RoutingTlsRequired = 0x07;
    public const byte RoutingActivated = 0x10;
    public const byte RoutingConfirmationRequired = 0x11;

    // Diagnostic message negative acknowledge codes.
    public const byte DiagInvalidSource = 0x02;
    public const byte DiagUnknownTarget = 0x03;
    public const byte DiagMessageTooLarge = 0x04;
    public const byte DiagOutOfMemory = 0x05;
    public const byte DiagTargetUnreachable = 0x06;
    public const byte DiagUnknownNetwork = 0x07;
    public const byte DiagTransportError = 0x08;

    /// <summary>External test equipment addresses (ISO 13400-2, table of logical addresses).</summary>
    public static bool IsTesterAddress(ushort address) => address is >= 0x0E00 and <= 0x0FFF;

    public static string PayloadTypeName(ushort type) => type switch
    {
        GenericNack => "Generic negative acknowledge",
        VehicleIdRequest => "Vehicle identification request",
        VehicleIdRequestByEid => "Vehicle identification request by EID",
        VehicleIdRequestByVin => "Vehicle identification request by VIN",
        VehicleAnnouncement => "Vehicle announcement",
        RoutingActivationRequest => "Routing activation request",
        RoutingActivationResponse => "Routing activation response",
        AliveCheckRequest => "Alive check request",
        AliveCheckResponse => "Alive check response",
        EntityStatusRequest => "Entity status request",
        EntityStatusResponse => "Entity status response",
        PowerModeRequest => "Power mode request",
        PowerModeResponse => "Power mode response",
        DiagnosticMessage => "Diagnostic message",
        DiagnosticAck => "Diagnostic acknowledge",
        DiagnosticNack => "Diagnostic negative acknowledge",
        _ => $"Payload type 0x{type:X4}",
    };

    public static string GenericNackName(byte code) => code switch
    {
        NackIncorrectPattern => "incorrect header pattern",
        NackUnknownPayloadType => "unknown payload type",
        NackMessageTooLarge => "message too large",
        NackOutOfMemory => "out of memory",
        NackInvalidPayloadLength => "invalid payload length",
        _ => $"code 0x{code:X2}",
    };

    public static string RoutingResponseName(byte code) => code switch
    {
        RoutingUnknownSource => "denied: unknown source address",
        RoutingNoFreeSocket => "denied: all sockets are in use",
        RoutingSourceDiffers => "denied: another source address is active on this connection",
        RoutingSourceOnOtherSocket => "denied: the source address is active on another connection",
        RoutingMissingAuthentication => "denied: authentication missing",
        RoutingConfirmationRejected => "denied: confirmation rejected",
        RoutingUnsupportedType => "denied: unsupported activation type",
        RoutingTlsRequired => "denied: TLS required",
        RoutingActivated => "activated",
        RoutingConfirmationRequired => "activated, confirmation required",
        _ => $"code 0x{code:X2}",
    };

    public static string DiagnosticNackName(byte code) => code switch
    {
        DiagInvalidSource => "invalid source address",
        DiagUnknownTarget => "unknown target address",
        DiagMessageTooLarge => "diagnostic message too large",
        DiagOutOfMemory => "out of memory",
        DiagTargetUnreachable => "target unreachable",
        DiagUnknownNetwork => "unknown network",
        DiagTransportError => "transport protocol error",
        _ => $"code 0x{code:X2}",
    };

    public static string PowerModeName(byte mode) => mode switch
    {
        0 => "not ready",
        1 => "ready",
        2 => "not supported",
        _ => $"0x{mode:X2}",
    };

    public static string ActivationTypeName(byte type) => type switch
    {
        0x00 => "default",
        0x01 => "WWH-OBD",
        0xE0 => "central security",
        _ => $"0x{type:X2}",
    };

    /// <summary>A logical address as "0x0E80".</summary>
    public static string Address(ushort address) => $"0x{address:X4}";

    /// <summary>Parses "1001", "0x1001" or "E80" as a hex logical address.</summary>
    public static ushort ParseAddress(string text, string what = "address")
    {
        ArgumentNullException.ThrowIfNull(text);
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        if (!ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort value)) throw new FormatException($"The {what} '{text}' is not a hex logical address such as 0E80.");
        return value;
    }

    /// <summary>"host", "host:port" or "[v6]:port"; the port is <see cref="Port"/> when not given.</summary>
    public static (string Host, int Port) ParseHost(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string t = text.Trim();
        if (t.Length == 0) throw new FormatException("Type the DoIP entity's address, such as 192.168.0.10 or 127.0.0.1:13400.");
        if (IPEndPoint.TryParse(t, out IPEndPoint? endPoint)) return (endPoint.Address.ToString(), endPoint.Port == 0 ? Port : endPoint.Port);
        int colon = t.LastIndexOf(':');
        if (colon > 0 && !t.Contains(']', StringComparison.Ordinal) && t.IndexOf(':') == colon)
        {
            if (!int.TryParse(t.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535) throw new FormatException($"'{t[(colon + 1)..]}' is not a port number.");
            return (t[..colon], port);
        }

        return (t, Port);
    }
}

/// <summary>A DoIP connection or message that went wrong: refused routing, a negative acknowledge, a closed connection.</summary>
public class DoIpException(string message, Exception? innerException = null) : UdsTransportException(message, innerException);

/// <summary>A DoIP header that could not be taken; <see cref="NackCode"/> is the generic negative acknowledge it calls for.</summary>
public sealed class DoIpHeaderException(byte nackCode, string message) : DoIpException(message)
{
    public byte NackCode { get; } = nackCode;

    /// <summary>After a wrong pattern or a wrong length the stream cannot be trusted any more.</summary>
    public bool MustClose => NackCode is DoIp.NackIncorrectPattern or DoIp.NackInvalidPayloadLength;
}

/// <summary>One DoIP message: the generic header's version and payload type, and the payload.</summary>
public sealed record DoIpMessage(ushort PayloadType, byte[] Payload, byte Version = DoIp.Version2012)
{
    public byte[] ToBytes()
    {
        byte[] bytes = new byte[DoIp.HeaderLength + Payload.Length];
        bytes[0] = Version;
        bytes[1] = (byte)~Version;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), PayloadType);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)Payload.Length);
        Payload.CopyTo(bytes, DoIp.HeaderLength);
        return bytes;
    }

    /// <summary>The source address of a diagnostic message, acknowledge or routing activation request.</summary>
    public ushort SourceAddress => Payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(Payload) : (ushort)0;

    /// <summary>The target address of a diagnostic message or acknowledge.</summary>
    public ushort TargetAddress => Payload.Length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(Payload.AsSpan(2)) : (ushort)0;

    /// <summary>The UDS bytes of a diagnostic message.</summary>
    public ReadOnlySpan<byte> UserData => PayloadType == DoIp.DiagnosticMessage && Payload.Length > 4 ? Payload.AsSpan(4) : [];

    public static DoIpMessage Diagnostic(ushort source, ushort target, ReadOnlySpan<byte> data, byte version = DoIp.Version2012) =>
        new(DoIp.DiagnosticMessage, [.. Addresses(source, target), .. data], version);

    /// <summary>A positive (<paramref name="nackCode"/> null, ack code 0) or negative diagnostic acknowledge.</summary>
    public static DoIpMessage DiagnosticAcknowledge(ushort source, ushort target, byte? nackCode, byte version = DoIp.Version2012) =>
        new(nackCode is null ? DoIp.DiagnosticAck : DoIp.DiagnosticNack, [.. Addresses(source, target), nackCode ?? 0x00], version);

    public static DoIpMessage Nack(byte code, byte version = DoIp.Version2012) => new(DoIp.GenericNack, [code], version);

    public static DoIpMessage RoutingActivation(ushort tester, byte activationType, byte[]? oem = null, byte version = DoIp.Version2012) =>
        new(DoIp.RoutingActivationRequest, [(byte)(tester >> 8), (byte)tester, activationType, 0, 0, 0, 0, .. oem ?? []], version);

    public static DoIpMessage AliveCheckAnswer(ushort tester, byte version = DoIp.Version2012) =>
        new(DoIp.AliveCheckResponse, [(byte)(tester >> 8), (byte)tester], version);

    private static byte[] Addresses(ushort source, ushort target) => [(byte)(source >> 8), (byte)source, (byte)(target >> 8), (byte)target];

    /// <summary>A one-line description for logs, such as "Diagnostic message 0x0E80 → 0x1001: 22 F1 90".</summary>
    public override string ToString()
    {
        string name = DoIp.PayloadTypeName(PayloadType);
        byte[] p = Payload;
        return PayloadType switch
        {
            DoIp.GenericNack when p.Length >= 1 => $"{name}: {DoIp.GenericNackName(p[0])}",
            DoIp.DiagnosticMessage when p.Length >= 4 => $"{name} {DoIp.Address(SourceAddress)} → {DoIp.Address(TargetAddress)}: {Short(p.AsSpan(4))}",
            DoIp.DiagnosticAck when p.Length >= 5 => $"{name} {DoIp.Address(SourceAddress)} → {DoIp.Address(TargetAddress)}",
            DoIp.DiagnosticNack when p.Length >= 5 => $"{name} {DoIp.Address(SourceAddress)} → {DoIp.Address(TargetAddress)}: {DoIp.DiagnosticNackName(p[4])}",
            DoIp.RoutingActivationRequest when p.Length >= 3 => $"{name} from {DoIp.Address(SourceAddress)}, type {DoIp.ActivationTypeName(p[2])}",
            DoIp.RoutingActivationResponse when DoIpRoutingActivation.Parse(this) is { } r => $"{name}: {r}",
            DoIp.AliveCheckResponse when p.Length >= 2 => $"{name} from {DoIp.Address(SourceAddress)}",
            DoIp.PowerModeResponse when p.Length >= 1 => $"{name}: {DoIp.PowerModeName(p[0])}",
            _ when p.Length == 0 => name,
            _ => $"{name}: {Short(p)}",
        };
    }

    private static string Short(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= 32 ? UdsClient.Hex(bytes) : $"{UdsClient.Hex(bytes[..32])} … ({bytes.Length:N0} bytes)";

    /// <summary>
    /// Parses a generic header. Throws <see cref="DoIpHeaderException"/> when the version and its inverse do
    /// not match (<see cref="DoIp.NackIncorrectPattern"/>).
    /// </summary>
    public static (byte Version, ushort PayloadType, uint Length) ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < DoIp.HeaderLength) throw new ArgumentException("A DoIP header is 8 bytes.", nameof(header));
        if ((byte)~header[0] != header[1]) throw new DoIpHeaderException(DoIp.NackIncorrectPattern, $"Not a DoIP header: version 0x{header[0]:X2} and inverse 0x{header[1]:X2} do not match.");
        return (header[0], BinaryPrimitives.ReadUInt16BigEndian(header[2..]), BinaryPrimitives.ReadUInt32BigEndian(header[4..]));
    }

    /// <summary>One whole message from a datagram; null when it is too short or its length disagrees.</summary>
    public static DoIpMessage? FromDatagram(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < DoIp.HeaderLength) return null;
        (byte version, ushort type, uint length) = ParseHeader(datagram);
        if (length != datagram.Length - DoIp.HeaderLength) throw new DoIpHeaderException(DoIp.NackInvalidPayloadLength, $"The datagram holds {datagram.Length - DoIp.HeaderLength} payload bytes, the header says {length}.");
        return new DoIpMessage(type, datagram[DoIp.HeaderLength..].ToArray(), version);
    }

    /// <summary>
    /// Reads the next message from a stream; null when the stream ends before a header starts. A payload longer than
    /// <paramref name="maxPayload"/> is read and dropped, then reported as <see cref="DoIp.NackMessageTooLarge"/>.
    /// </summary>
    public static async Task<DoIpMessage?> ReadAsync(Stream stream, uint maxPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[DoIp.HeaderLength];
        if (!await FillAsync(stream, header, allowEndAtStart: true, cancellationToken).ConfigureAwait(false)) return null;
        (byte version, ushort type, uint length) = ParseHeader(header);
        if (length > maxPayload)
        {
            byte[] skip = new byte[64 * 1024];
            for (long left = length; left > 0;)
            {
                int take = (int)Math.Min(left, skip.Length);
                await FillAsync(stream, skip.AsMemory(0, take), allowEndAtStart: false, cancellationToken).ConfigureAwait(false);
                left -= take;
            }

            throw new DoIpHeaderException(DoIp.NackMessageTooLarge, $"A {DoIp.PayloadTypeName(type)} of {length:N0} bytes is more than the {maxPayload:N0} taken.");
        }

        byte[] payload = new byte[length];
        await FillAsync(stream, payload, allowEndAtStart: false, cancellationToken).ConfigureAwait(false);
        return new DoIpMessage(type, payload, version);
    }

    private static async Task<bool> FillAsync(Stream stream, Memory<byte> buffer, bool allowEndAtStart, CancellationToken ct)
    {
        int at = 0;
        while (at < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[at..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (at == 0 && allowEndAtStart) return false;
                throw new DoIpException("The connection closed in the middle of a DoIP message.");
            }

            at += n;
        }

        return true;
    }
}

/// <summary>A vehicle announcement or vehicle identification response: who answered and where.</summary>
public sealed record DoIpEntity(IPEndPoint EndPoint, string Vin, ushort LogicalAddress, byte[] Eid, byte[] Gid, byte FurtherAction, byte? SyncStatus, byte Version)
{
    /// <summary>The EID as "00:1A:2B:3C:4D:5E" (usually a MAC address).</summary>
    public string EidText => string.Join(':', Eid.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public string GidText => string.Join(':', Gid.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public string FurtherActionText => FurtherAction switch
    {
        0x00 => "none",
        0x10 => "routing activation for central security",
        _ => $"0x{FurtherAction:X2}",
    };

    public override string ToString() => $"{EndPoint.Address} logical address {DoIp.Address(LogicalAddress)}, VIN {Vin}, EID {EidText}";

    public static byte[] Payload(string vin, ushort logicalAddress, byte[] eid, byte[] gid, byte furtherAction = 0, byte? syncStatus = null)
    {
        ArgumentNullException.ThrowIfNull(vin);
        ArgumentNullException.ThrowIfNull(eid);
        ArgumentNullException.ThrowIfNull(gid);
        if (eid.Length != 6 || gid.Length != 6) throw new ArgumentException("EID and GID are 6 bytes each.");
        byte[] vinBytes = Encoding.ASCII.GetBytes(vin.PadRight(17, '\0')[..17]);
        return [.. vinBytes, (byte)(logicalAddress >> 8), (byte)logicalAddress, .. eid, .. gid, furtherAction, .. syncStatus is { } s ? new[] { s } : []];
    }

    /// <summary>Reads an announcement; null when the message is not one or too short.</summary>
    public static DoIpEntity? Parse(IPEndPoint from, DoIpMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] p = message.Payload;
        if (message.PayloadType != DoIp.VehicleAnnouncement || p.Length < 32) return null;
        string vin = Encoding.ASCII.GetString(p, 0, 17).TrimEnd('\0', ' ');
        return new DoIpEntity(from, vin, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(17)), p[19..25], p[25..31], p[31], p.Length >= 33 ? p[32] : null, message.Version);
    }
}

/// <summary>The answer to a routing activation request.</summary>
public sealed record DoIpRoutingActivation(ushort TesterAddress, ushort EntityAddress, byte Code)
{
    public bool IsActivated => Code is DoIp.RoutingActivated or DoIp.RoutingConfirmationRequired;

    public override string ToString() => $"{DoIp.RoutingResponseName(Code)} (tester {DoIp.Address(TesterAddress)}, entity {DoIp.Address(EntityAddress)})";

    public static DoIpRoutingActivation? Parse(DoIpMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] p = message.Payload;
        if (message.PayloadType != DoIp.RoutingActivationResponse || p.Length < 9) return null;
        return new DoIpRoutingActivation(BinaryPrimitives.ReadUInt16BigEndian(p), BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)), p[4]);
    }

    public DoIpMessage ToMessage(byte version = DoIp.Version2012) =>
        new(DoIp.RoutingActivationResponse, [(byte)(TesterAddress >> 8), (byte)TesterAddress, (byte)(EntityAddress >> 8), (byte)EntityAddress, Code, 0, 0, 0, 0], version);
}

/// <summary>The answer to an entity status request.</summary>
public sealed record DoIpEntityStatus(bool IsGateway, int MaxSockets, int OpenSockets, uint? MaxDataSize)
{
    public override string ToString() =>
        $"{(IsGateway ? "gateway" : "node")}, {OpenSockets} of {MaxSockets} connections open" + (MaxDataSize is { } m ? $", messages up to {m:N0} bytes" : string.Empty);

    public static DoIpEntityStatus? Parse(DoIpMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] p = message.Payload;
        if (message.PayloadType != DoIp.EntityStatusResponse || p.Length < 3) return null;
        return new DoIpEntityStatus(p[0] == 0, p[1], p[2], p.Length >= 7 ? BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(3)) : null);
    }

    public DoIpMessage ToMessage(byte version = DoIp.Version2012)
    {
        byte[] p = [IsGateway ? (byte)0 : (byte)1, (byte)MaxSockets, (byte)OpenSockets, 0, 0, 0, 0];
        if (MaxDataSize is { } m) BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(3), m);
        return new DoIpMessage(DoIp.EntityStatusResponse, MaxDataSize is null ? p[..3] : p, version);
    }
}
