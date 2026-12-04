namespace CanToolBox.Core;

/// <summary>Which CAN protocol generation a frame belongs to.</summary>
public enum FrameFormat : byte
{
    /// <summary>Classic CAN (CAN 2.0A / 2.0B, "CAN CC"), up to 8 data bytes.</summary>
    Classic = 0,

    /// <summary>CAN FD, up to 64 data bytes, optional bit-rate switch.</summary>
    Fd = 1,

    /// <summary>CAN XL, 1 to 2048 data bytes, 11-bit priority ID plus SDT/VCID/AF fields.</summary>
    Xl = 2,

    /// <summary>A LIN frame (ISO 17987 / LIN 2.x): 6-bit ID, 0 to 8 data bytes. Carried on LIN channels only.</summary>
    Lin = 3,
}

[Flags]
public enum FrameFlags : ushort
{
    None = 0,

    /// <summary>29-bit identifier (Classic and FD only).</summary>
    Extended = 1 << 0,

    /// <summary>Remote transmission request (Classic only).</summary>
    Remote = 1 << 1,

    /// <summary>CAN FD bit-rate switch.</summary>
    BitRateSwitch = 1 << 2,

    /// <summary>CAN FD error state indicator (transmitter was error-passive).</summary>
    ErrorStateIndicator = 1 << 3,

    /// <summary>The frame reports a bus error rather than carrying data.</summary>
    Error = 1 << 4,

    /// <summary>CAN XL simple extended content flag.</summary>
    SimpleExtendedContent = 1 << 5,

    /// <summary>LIN frame protected by the classic checksum (data only, LIN 1.x) instead of the enhanced one.</summary>
    LinClassicChecksum = 1 << 6,
}

public enum FrameDirection : byte
{
    /// <summary>Received from the bus.</summary>
    Rx = 0,

    /// <summary>Transmitted by this tool, reported before the adapter confirmed it.</summary>
    Tx = 1,

    /// <summary>Transmitted by this tool and confirmed by the adapter (echo / tx-complete).</summary>
    TxEcho = 2,
}

public enum TimestampSource : byte
{
    /// <summary>Taken from <see cref="HostClock"/> when the host saw the frame.</summary>
    Host = 0,

    /// <summary>Taken by the adapter hardware, converted to the <see cref="HostClock"/> time base.</summary>
    Hardware = 1,
}

/// <summary>CAN XL header fields that have no equivalent in Classic or FD frames.</summary>
/// <param name="Sdt">SDU type: what kind of content the payload holds.</param>
/// <param name="Vcid">Virtual CAN network ID.</param>
/// <param name="AcceptanceField">32-bit acceptance field.</param>
public readonly record struct XlFields(byte Sdt, byte Vcid, uint AcceptanceField);
