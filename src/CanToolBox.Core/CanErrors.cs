using System.Globalization;

namespace CanToolBox.Core;

/// <summary>What kind of CAN error a controller saw (ISO 11898-1 error types).</summary>
public enum CanErrorType : byte
{
    /// <summary>The adapter did not say.</summary>
    Unknown = 0,

    /// <summary>A sent bit read back with the other level; the controller did not say which.</summary>
    Bit = 1,

    /// <summary>Sent a dominant (0) bit and read back recessive.</summary>
    Bit0 = 2,

    /// <summary>Sent a recessive (1) bit and read back dominant, outside arbitration.</summary>
    Bit1 = 3,

    /// <summary>Six equal bits in a row where a stuff bit was due.</summary>
    Stuff = 4,

    /// <summary>A fixed-form bit (delimiter, EOF) had the wrong level.</summary>
    Form = 5,

    /// <summary>The CRC did not match.</summary>
    Crc = 6,

    /// <summary>No node acknowledged a frame this node sent.</summary>
    Ack = 7,

    /// <summary>An overload frame.</summary>
    Overload = 8,

    /// <summary>A protocol error of another kind.</summary>
    Other = 9,
}

/// <summary>
/// Where in the frame an error was seen. The values are the SJA1000 error-capture codes, which SocketCAN
/// (<c>CAN_ERR_PROT_LOC_*</c>) and PCAN use too.
/// </summary>
public enum CanErrorPosition : byte
{
    Unknown = 0x00,
    StartOfFrame = 0x03,
    Id28To21 = 0x02,
    Id20To18 = 0x06,
    Srr = 0x04,
    Ide = 0x05,
    Id17To13 = 0x07,
    Id12To5 = 0x0F,
    Id4To0 = 0x0E,
    Rtr = 0x0C,
    Reserved1 = 0x0D,
    Reserved0 = 0x09,
    Dlc = 0x0B,
    Data = 0x0A,
    CrcSequence = 0x08,
    CrcDelimiter = 0x18,
    AckSlot = 0x19,
    AckDelimiter = 0x1B,
    EndOfFrame = 0x1A,
    Intermission = 0x12,
    ActiveErrorFlag = 0x11,
    PassiveErrorFlag = 0x16,
    DominantBitsTolerance = 0x13,
    ErrorDelimiter = 0x17,
    OverloadFlag = 0x1C,
}

/// <summary>Which part of a frame an error position belongs to, for counting.</summary>
public enum CanFrameField : byte
{
    Unknown,
    Arbitration,
    Control,
    Data,
    Crc,
    Ack,
    EndOfFrame,
    ErrorOrOverload,
}

/// <summary>
/// The decoded content of a CAN error frame: type, position, whether this node was sending, and the error
/// counters when the adapter reported them.
/// </summary>
/// <remarks>
/// Adapters turn their own error reports into this and send it as the payload of
/// <see cref="CanFrame.ErrorFrame"/>, so every adapter and every log format carries the same 8 bytes:
/// a marker (0xEC), type, position, flags (bit 0 receiving, bit 1 sending, bit 2 TEC present, bit 3 REC present),
/// TEC, REC and two zero bytes. Payloads without the marker (older logs, other tools) decode as
/// <see cref="CanErrorType.Unknown"/>.
/// </remarks>
public readonly record struct CanErrorInfo(
    CanErrorType Type,
    CanErrorPosition Position = CanErrorPosition.Unknown,
    bool? Transmitting = null,
    int? TransmitErrorCounter = null,
    int? ReceiveErrorCounter = null)
{
    public const byte Marker = 0xEC;
    public const int PayloadLength = 8;

    private const byte FlagReceiving = 0x01;
    private const byte FlagTransmitting = 0x02;
    private const byte FlagTec = 0x04;
    private const byte FlagRec = 0x08;

    public CanFrameField Field => FieldOf(Position);

    /// <summary>The payload <see cref="CanFrame.ErrorFrame"/> carries for this error.</summary>
    public byte[] ToPayload()
    {
        byte flags = Transmitting switch { true => FlagTransmitting, false => FlagReceiving, null => 0 };
        if (TransmitErrorCounter is not null) flags |= FlagTec;
        if (ReceiveErrorCounter is not null) flags |= FlagRec;
        return
        [
            Marker, (byte)Type, (byte)Position, flags,
            (byte)Math.Clamp(TransmitErrorCounter ?? 0, 0, 255), (byte)Math.Clamp(ReceiveErrorCounter ?? 0, 0, 255), 0, 0,
        ];
    }

    public CanFrame ToFrame() => CanFrame.ErrorFrame(ToPayload());

    /// <summary>True when <paramref name="payload"/> is in this record's layout, not raw adapter bytes.</summary>
    public static bool IsEncoded(ReadOnlySpan<byte> payload) => payload.Length >= PayloadLength && payload[0] == Marker;

    /// <summary>The text for an error frame's data: the decoded error, or the raw bytes when they are not in this layout.</summary>
    public static string Describe(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (IsEncoded(frame.Data.Span)) return FromPayload(frame.Data.Span).ToString();
        return frame.Length == 0 ? TypeName(CanErrorType.Unknown) : frame.DataText();
    }

    /// <summary>Decodes a CAN error frame; null for anything else, including LIN errors.</summary>
    public static CanErrorInfo? FromFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.IsError || frame.IsLin) return null;
        return FromPayload(frame.Data.Span);
    }

    /// <summary>Decodes an error-frame payload; one without the marker gives <see cref="CanErrorType.Unknown"/>.</summary>
    public static CanErrorInfo FromPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < PayloadLength || payload[0] != Marker) return new CanErrorInfo(CanErrorType.Unknown);
        byte flags = payload[3];
        CanErrorType type = Enum.IsDefined((CanErrorType)payload[1]) ? (CanErrorType)payload[1] : CanErrorType.Unknown;
        CanErrorPosition position = Enum.IsDefined((CanErrorPosition)payload[2]) ? (CanErrorPosition)payload[2] : CanErrorPosition.Unknown;
        bool? transmitting = (flags & FlagTransmitting) != 0 ? true : (flags & FlagReceiving) != 0 ? false : null;
        return new CanErrorInfo(type, position, transmitting,
            (flags & FlagTec) != 0 ? payload[4] : null,
            (flags & FlagRec) != 0 ? payload[5] : null);
    }

    // SocketCAN (linux/can/error.h): class bits in the CAN ID, details in the 8 data bytes.
    private const uint SocketCanAck = 0x020;
    private const uint SocketCanCounters = 0x200;
    private const byte ProtBit = 0x01, ProtForm = 0x02, ProtStuff = 0x04, ProtBit0 = 0x08, ProtBit1 = 0x10, ProtOverload = 0x20, ProtTx = 0x80;

    /// <summary>
    /// A SocketCAN error frame, as gs_usb devices and cannelloni send it: <paramref name="canIdClass"/> is the
    /// class bits of the CAN ID, <paramref name="data"/> the 8 data bytes.
    /// </summary>
    public static CanErrorInfo FromSocketCan(uint canIdClass, ReadOnlySpan<byte> data)
    {
        byte prot = data.Length > 2 ? data[2] : (byte)0;
        CanErrorPosition position = data.Length > 3 && Enum.IsDefined((CanErrorPosition)data[3]) ? (CanErrorPosition)data[3] : CanErrorPosition.Unknown;
        CanErrorType type;
        if ((prot & ProtBit0) != 0) type = CanErrorType.Bit0;
        else if ((prot & ProtBit1) != 0) type = CanErrorType.Bit1;
        else if ((prot & ProtBit) != 0) type = CanErrorType.Bit;
        else if ((prot & ProtStuff) != 0) type = CanErrorType.Stuff;
        else if ((prot & ProtForm) != 0) type = CanErrorType.Form;
        else if ((prot & ProtOverload) != 0) type = CanErrorType.Overload;
        else if ((canIdClass & SocketCanAck) != 0) type = CanErrorType.Ack;
        else if (position is CanErrorPosition.CrcSequence) type = CanErrorType.Crc; // SocketCAN has no CRC type: the location says it
        else type = prot != 0 ? CanErrorType.Other : CanErrorType.Unknown;

        if (type == CanErrorType.Ack && position == CanErrorPosition.Unknown) position = CanErrorPosition.AckSlot;
        bool? transmitting = (prot & ProtTx) != 0 ? true : type == CanErrorType.Ack ? true : prot != 0 ? false : null;
        bool counters = (canIdClass & SocketCanCounters) != 0 && data.Length >= 8;
        return new CanErrorInfo(type, position, transmitting, counters ? data[6] : null, counters ? data[7] : null);
    }

    /// <summary>
    /// A PCAN-Basic error frame: the ID is the type (1 bit, 2 form, 4 stuff, 8 other), DATA[0] the direction
    /// (0 sending, 1 receiving), DATA[1] the position code, DATA[2] the REC and DATA[3] the TEC.
    /// </summary>
    public static CanErrorInfo FromPcan(uint id, ReadOnlySpan<byte> data)
    {
        CanErrorType type = id switch
        {
            1 => CanErrorType.Bit,
            2 => CanErrorType.Form,
            4 => CanErrorType.Stuff,
            8 => CanErrorType.Other,
            _ => CanErrorType.Unknown,
        };
        CanErrorPosition position = data.Length > 1 && Enum.IsDefined((CanErrorPosition)data[1]) ? (CanErrorPosition)data[1] : CanErrorPosition.Unknown;
        if (type == CanErrorType.Other && position == CanErrorPosition.CrcSequence) type = CanErrorType.Crc;
        if (type == CanErrorType.Other && position is CanErrorPosition.AckSlot) type = CanErrorType.Ack;
        bool? transmitting = data.Length > 0 ? data[0] == 0 : null;
        return new CanErrorInfo(type, position, transmitting, data.Length > 3 ? data[3] : null, data.Length > 2 ? data[2] : null);
    }

    /// <summary>A Vector XL error code (<c>XL_CAN_ERRC_*</c>): 1 bit, 2 form, 3 stuff, 4 other, 5 CRC, 6 ACK, 7 NACK, 8 overload.</summary>
    public static CanErrorInfo FromVector(byte errorCode) => new(errorCode switch
    {
        1 => CanErrorType.Bit,
        2 => CanErrorType.Form,
        3 => CanErrorType.Stuff,
        4 => CanErrorType.Other,
        5 => CanErrorType.Crc,
        6 or 7 => CanErrorType.Ack,
        8 => CanErrorType.Overload,
        _ => CanErrorType.Unknown,
    }, errorCode is 6 or 7 ? CanErrorPosition.AckSlot : CanErrorPosition.Unknown, errorCode is 6 or 7 ? true : null);

    public static CanFrameField FieldOf(CanErrorPosition position) => position switch
    {
        CanErrorPosition.StartOfFrame or CanErrorPosition.Id28To21 or CanErrorPosition.Id20To18 or CanErrorPosition.Srr
            or CanErrorPosition.Ide or CanErrorPosition.Id17To13 or CanErrorPosition.Id12To5 or CanErrorPosition.Id4To0
            or CanErrorPosition.Rtr => CanFrameField.Arbitration,
        CanErrorPosition.Reserved1 or CanErrorPosition.Reserved0 or CanErrorPosition.Dlc => CanFrameField.Control,
        CanErrorPosition.Data => CanFrameField.Data,
        CanErrorPosition.CrcSequence or CanErrorPosition.CrcDelimiter => CanFrameField.Crc,
        CanErrorPosition.AckSlot or CanErrorPosition.AckDelimiter => CanFrameField.Ack,
        CanErrorPosition.EndOfFrame or CanErrorPosition.Intermission => CanFrameField.EndOfFrame,
        CanErrorPosition.ActiveErrorFlag or CanErrorPosition.PassiveErrorFlag or CanErrorPosition.DominantBitsTolerance
            or CanErrorPosition.ErrorDelimiter or CanErrorPosition.OverloadFlag => CanFrameField.ErrorOrOverload,
        _ => CanFrameField.Unknown,
    };

    public static string TypeName(CanErrorType type) => type switch
    {
        CanErrorType.Bit => "Bit error",
        CanErrorType.Bit0 => "Bit error (dominant)",
        CanErrorType.Bit1 => "Bit error (recessive)",
        CanErrorType.Stuff => "Stuff error",
        CanErrorType.Form => "Form error",
        CanErrorType.Crc => "CRC error",
        CanErrorType.Ack => "ACK error",
        CanErrorType.Overload => "Overload",
        CanErrorType.Other => "Other error",
        _ => "Unknown error",
    };

    public static string PositionName(CanErrorPosition position) => position switch
    {
        CanErrorPosition.StartOfFrame => "start of frame",
        CanErrorPosition.Id28To21 => "ID bits 28–21",
        CanErrorPosition.Id20To18 => "ID bits 20–18",
        CanErrorPosition.Srr => "SRR bit",
        CanErrorPosition.Ide => "IDE bit",
        CanErrorPosition.Id17To13 => "ID bits 17–13",
        CanErrorPosition.Id12To5 => "ID bits 12–5",
        CanErrorPosition.Id4To0 => "ID bits 4–0",
        CanErrorPosition.Rtr => "RTR bit",
        CanErrorPosition.Reserved1 => "reserved bit 1",
        CanErrorPosition.Reserved0 => "reserved bit 0",
        CanErrorPosition.Dlc => "DLC",
        CanErrorPosition.Data => "data field",
        CanErrorPosition.CrcSequence => "CRC sequence",
        CanErrorPosition.CrcDelimiter => "CRC delimiter",
        CanErrorPosition.AckSlot => "ACK slot",
        CanErrorPosition.AckDelimiter => "ACK delimiter",
        CanErrorPosition.EndOfFrame => "end of frame",
        CanErrorPosition.Intermission => "intermission",
        CanErrorPosition.ActiveErrorFlag => "active error flag",
        CanErrorPosition.PassiveErrorFlag => "passive error flag",
        CanErrorPosition.DominantBitsTolerance => "after an error flag",
        CanErrorPosition.ErrorDelimiter => "error delimiter",
        CanErrorPosition.OverloadFlag => "overload flag",
        _ => "unknown position",
    };

    public static string FieldName(CanFrameField field) => field switch
    {
        CanFrameField.Arbitration => "Arbitration (SOF, ID, RTR)",
        CanFrameField.Control => "Control (DLC)",
        CanFrameField.Data => "Data",
        CanFrameField.Crc => "CRC",
        CanFrameField.Ack => "ACK",
        CanFrameField.EndOfFrame => "End of frame",
        CanFrameField.ErrorOrOverload => "Error or overload frame",
        _ => "Unknown",
    };

    /// <summary>One line for the trace, such as "Stuff error in data field, receiving, TEC 0 REC 8".</summary>
    public override string ToString()
    {
        string text = TypeName(Type);
        if (Position != CanErrorPosition.Unknown) text += " in " + PositionName(Position);
        if (Transmitting is bool tx) text += tx ? ", sending" : ", receiving";
        if (TransmitErrorCounter is int tec) text += string.Create(CultureInfo.InvariantCulture, $", TEC {tec}");
        if (ReceiveErrorCounter is int rec) text += string.Create(CultureInfo.InvariantCulture, $", REC {rec}");
        return text;
    }
}
