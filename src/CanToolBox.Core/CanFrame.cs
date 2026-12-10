using System.Text;

namespace CanToolBox.Core;

/// <summary>
/// One frame on a CAN bus: Classic CAN, CAN FD or CAN XL.
/// </summary>
/// <remarks>
/// <para>The frame content (format, ID, flags, DLC, payload, XL fields) is checked once when the frame
/// is built and cannot change afterwards. Metadata (channel, direction, timestamp) is init-only and can
/// be changed with a <c>with</c> expression.</para>
/// <para>The payload is not copied. Do not change the bytes behind <see cref="Data"/> after building a frame.</para>
/// <para>Equality compares the payload by reference, not by content; use <see cref="ContentEquals"/> to compare content.</para>
/// </remarks>
public sealed record CanFrame
{
    public const uint MaxStandardId = 0x7FF;
    public const uint MaxExtendedId = 0x1FFF_FFFF;
    public const uint MaxXlPriorityId = 0x7FF;
    public const int MaxClassicLength = 8;
    public const int MaxFdLength = 64;
    public const int MaxXlLength = 2048;
    public const uint MaxLinId = 0x3F;
    public const int MaxLinLength = 8;

    private CanFrame(FrameFormat format, uint id, FrameFlags flags, int dlc, ReadOnlyMemory<byte> data, XlFields xl)
    {
        Format = format;
        Id = id;
        Flags = flags;
        Dlc = dlc;
        Data = data;
        Xl = xl;
    }

    public FrameFormat Format { get; }

    /// <summary>The identifier: 11 or 29 bits for Classic/FD, the 11-bit priority ID for XL.</summary>
    public uint Id { get; }

    public FrameFlags Flags { get; }

    /// <summary>The DLC field as sent on the bus. See <see cref="Core.Dlc"/> for its meaning per format.</summary>
    public int Dlc { get; }

    /// <summary>The payload. Empty for remote frames.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>CAN XL header fields; default for Classic and FD frames.</summary>
    public XlFields Xl { get; }

    /// <summary>Logical channel number (1-based, as in "CAN1").</summary>
    public int Channel { get; init; } = 1;

    public FrameDirection Direction { get; init; } = FrameDirection.Rx;

    /// <summary>Time in nanoseconds on the <see cref="HostClock"/> time base.</summary>
    public long TimestampNs { get; init; }

    public TimestampSource TimestampSource { get; init; } = TimestampSource.Host;

    public bool IsExtended => (Flags & FrameFlags.Extended) != 0;
    public bool IsRemote => (Flags & FrameFlags.Remote) != 0;
    public bool IsError => (Flags & FrameFlags.Error) != 0;
    public bool BitRateSwitch => (Flags & FrameFlags.BitRateSwitch) != 0;
    public bool ErrorStateIndicator => (Flags & FrameFlags.ErrorStateIndicator) != 0;
    public int Length => Data.Length;
    public bool IsLin => Format == FrameFormat.Lin;

    /// <summary>A Classic or FD frame: what CAN protocols such as ISO-TP, J1939 and CANopen run on.</summary>
    public bool IsCanData => Format is FrameFormat.Classic or FrameFormat.Fd && !IsError && !IsRemote;

    /// <summary>A Classic CAN data frame.</summary>
    /// <param name="dlc">Optional DLC of 9–15, allowed only with 8 data bytes; otherwise the DLC equals the length.</param>
    public static CanFrame Classic(uint id, ReadOnlyMemory<byte> data, bool extended = false, int? dlc = null)
    {
        CheckId(id, extended);
        if (data.Length > MaxClassicLength)
        {
            throw new ArgumentException($"A Classic CAN frame carries at most {MaxClassicLength} bytes, not {data.Length}.", nameof(data));
        }

        int actualDlc = data.Length;
        if (dlc is int requested && requested != data.Length)
        {
            if (data.Length != MaxClassicLength || requested is < 9 or > 15)
            {
                throw new ArgumentOutOfRangeException(nameof(dlc), requested, "A DLC that differs from the length must be 9–15 with 8 data bytes.");
            }

            actualDlc = requested;
        }

        return new CanFrame(FrameFormat.Classic, id, extended ? FrameFlags.Extended : FrameFlags.None, actualDlc, data, default);
    }

    /// <summary>A Classic CAN remote frame (RTR). The DLC is sent but no data.</summary>
    public static CanFrame Remote(uint id, int dlc = 0, bool extended = false)
    {
        CheckId(id, extended);
        ArgumentOutOfRangeException.ThrowIfNegative(dlc);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dlc, 15);
        FrameFlags flags = FrameFlags.Remote | (extended ? FrameFlags.Extended : FrameFlags.None);
        return new CanFrame(FrameFormat.Classic, id, flags, dlc, ReadOnlyMemory<byte>.Empty, default);
    }

    /// <summary>A CAN FD frame. The length must be one of 0–8, 12, 16, 20, 24, 32, 48 or 64; see <see cref="PadFd"/>.</summary>
    public static CanFrame Fd(uint id, ReadOnlyMemory<byte> data, bool extended = false, bool bitRateSwitch = true, bool errorStateIndicator = false)
    {
        CheckId(id, extended);
        if (!Core.Dlc.IsValidFdLength(data.Length))
        {
            throw new ArgumentException($"{data.Length} bytes is not a valid CAN FD length; pad it with CanFrame.PadFd.", nameof(data));
        }

        FrameFlags flags = FrameFlags.None;
        if (extended) flags |= FrameFlags.Extended;
        if (bitRateSwitch) flags |= FrameFlags.BitRateSwitch;
        if (errorStateIndicator) flags |= FrameFlags.ErrorStateIndicator;
        return new CanFrame(FrameFormat.Fd, id, flags, Core.Dlc.FromLength(data.Length, FrameFormat.Fd), data, default);
    }

    /// <summary>A CAN XL frame with 1–2048 data bytes.</summary>
    public static CanFrame XlFrame(uint priorityId, ReadOnlyMemory<byte> data, XlFields fields, bool simpleExtendedContent = false)
    {
        if (priorityId > MaxXlPriorityId)
        {
            throw new ArgumentOutOfRangeException(nameof(priorityId), priorityId, "A CAN XL priority ID has 11 bits.");
        }

        if (data.Length is < 1 or > MaxXlLength)
        {
            throw new ArgumentException($"A CAN XL frame carries 1–{MaxXlLength} bytes, not {data.Length}.", nameof(data));
        }

        FrameFlags flags = simpleExtendedContent ? FrameFlags.SimpleExtendedContent : FrameFlags.None;
        return new CanFrame(FrameFormat.Xl, priorityId, flags, data.Length - 1, data, fields);
    }

    /// <summary>A LIN frame: header and response with 0–8 data bytes.</summary>
    /// <param name="classicChecksum">The response uses the LIN 1.x classic checksum. IDs 0x3C–0x3F always do.</param>
    public static CanFrame Lin(uint id, ReadOnlyMemory<byte> data, bool classicChecksum = false)
    {
        CheckLinId(id);
        if (data.Length > MaxLinLength)
        {
            throw new ArgumentException($"A LIN frame carries at most {MaxLinLength} bytes, not {data.Length}.", nameof(data));
        }

        FrameFlags flags = classicChecksum || LinBus.AlwaysClassic(id) ? FrameFlags.LinClassicChecksum : FrameFlags.None;
        return new CanFrame(FrameFormat.Lin, id, flags, data.Length, data, default);
    }

    /// <summary>A LIN header without a response: the master asks a slave to answer.</summary>
    /// <param name="expectedLength">How many bytes the answer should have, when known (0 = unknown).</param>
    public static CanFrame LinHeader(uint id, int expectedLength = 0)
    {
        CheckLinId(id);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expectedLength, MaxLinLength);
        return new CanFrame(FrameFormat.Lin, id, FrameFlags.Remote, expectedLength, ReadOnlyMemory<byte>.Empty, default);
    }

    /// <summary>A LIN error (no response, bad checksum, …) for the frame with this ID; the payload is the <see cref="LinError"/> code.</summary>
    public static CanFrame LinErrorFrame(uint id, LinError error)
    {
        CheckLinId(id);
        return new CanFrame(FrameFormat.Lin, id, FrameFlags.Error, 1, new[] { (byte)error }, default);
    }

    /// <summary>What went wrong, for a LIN error frame.</summary>
    public LinError LinErrorKind => IsLin && IsError && Length > 0 ? (LinError)Data.Span[0] : LinError.None;

    /// <summary>A bus-error report. The payload holds adapter-specific error details, if any.</summary>
    public static CanFrame ErrorFrame(ReadOnlyMemory<byte> details = default)
    {
        int length = Math.Min(details.Length, MaxClassicLength);
        return new CanFrame(FrameFormat.Classic, 0, FrameFlags.Error, length, details[..length], default);
    }

    /// <summary>Copies <paramref name="data"/> into a new buffer padded up to the next valid CAN FD length.</summary>
    public static byte[] PadFd(ReadOnlySpan<byte> data, byte padding = 0x00)
    {
        byte[] buffer = new byte[Core.Dlc.RoundUpFdLength(data.Length)];
        data.CopyTo(buffer);
        buffer.AsSpan(data.Length).Fill(padding);
        return buffer;
    }

    /// <summary>True when both frames have the same content, ignoring metadata.</summary>
    public bool ContentEquals(CanFrame? other)
    {
        return other is not null
            && Format == other.Format
            && Id == other.Id
            && Flags == other.Flags
            && Dlc == other.Dlc
            && Xl == other.Xl
            && Data.Span.SequenceEqual(other.Data.Span);
    }

    /// <summary>The ID as hex: 3 digits for 11-bit IDs, 8 digits for 29-bit IDs.</summary>
    public string IdText => IsLin ? Id.ToString("X2") : IsExtended ? Id.ToString("X8") : Id.ToString("X3");

    /// <summary>The payload as space-separated hex bytes.</summary>
    public string DataText(int maxBytes = int.MaxValue)
    {
        ReadOnlySpan<byte> span = Data.Span;
        int count = Math.Min(span.Length, maxBytes);
        var sb = new StringBuilder(count * 3 + 1);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(span[i].ToString("X2"));
        }

        if (count < span.Length) sb.Append(" …");
        return sb.ToString();
    }

    public override string ToString()
    {
        if (IsLin && IsError) return $"LIN {Id:X2} ERROR {LinErrorKind}";
        if (IsError) return $"ERROR {CanErrorInfo.Describe(this)}";
        return Format switch
        {
            FrameFormat.Xl => $"XL {Id:X3} SDT={Xl.Sdt:X2} VCID={Xl.Vcid:X2} AF={Xl.AcceptanceField:X8} [{Length}] {DataText(16)}",
            _ => CandumpText.Format(this),
        };
    }

    private static void CheckLinId(uint id)
    {
        if (id > MaxLinId) throw new ArgumentOutOfRangeException(nameof(id), id, "A LIN ID has 6 bits (0–0x3F).");
    }

    private static void CheckId(uint id, bool extended)
    {
        uint max = extended ? MaxExtendedId : MaxStandardId;
        if (id > max)
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, $"An {(extended ? "29" : "11")}-bit ID must be at most 0x{max:X}.");
        }
    }
}
