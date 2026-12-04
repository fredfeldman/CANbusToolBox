namespace CanToolBox.Core;

/// <summary>What went wrong on a LIN bus, carried in a LIN error frame.</summary>
public enum LinError : byte
{
    None = 0,

    /// <summary>The header went out but no slave answered.</summary>
    NoResponse = 1,

    /// <summary>The response checksum did not match.</summary>
    Checksum = 2,

    /// <summary>The protected ID's parity bits were wrong.</summary>
    Parity = 3,

    /// <summary>The sync byte (0x55) was not seen or the timing was off.</summary>
    Sync = 4,

    /// <summary>A bit read back differed from the bit sent (collision or short).</summary>
    Bit = 5,

    /// <summary>The response was cut off or too slow.</summary>
    IncompleteResponse = 6,

    /// <summary>Some other error the adapter reported.</summary>
    Other = 0xFF,
}

/// <summary>LIN arithmetic: protected IDs, checksums and the usual baud rates.</summary>
public static class LinBus
{
    /// <summary>Baud rates LIN networks use; 19200 is the most common.</summary>
    public static IReadOnlyList<int> Bitrates { get; } = [2_400, 9_600, 10_417, 19_200, 20_000];

    /// <summary>The master request (0x3C) and slave response (0x3D) diagnostic frames.</summary>
    public const uint MasterRequestId = 0x3C;
    public const uint SlaveResponseId = 0x3D;

    /// <summary>IDs 0x3C–0x3F always use the classic checksum.</summary>
    public static bool AlwaysClassic(uint id) => id >= MasterRequestId;

    /// <summary>The ID with its two parity bits, as sent in the header.</summary>
    public static byte ProtectedId(uint id)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(id, CanFrame.MaxLinId);
        int b(int n) => (int)(id >> n) & 1;
        int p0 = b(0) ^ b(1) ^ b(2) ^ b(4);
        int p1 = 1 ^ b(1) ^ b(3) ^ b(4) ^ b(5);
        return (byte)(id | (uint)(p0 << 6) | (uint)(p1 << 7));
    }

    /// <summary>The 6-bit ID in a protected ID, or null when its parity is wrong.</summary>
    public static uint? IdFromProtected(byte protectedId)
    {
        uint id = protectedId & 0x3Fu;
        return ProtectedId(id) == protectedId ? id : null;
    }

    /// <summary>The checksum byte: the inverted sum with carry of the data, plus the protected ID for the enhanced checksum.</summary>
    public static byte Checksum(uint id, ReadOnlySpan<byte> data, bool classic)
    {
        int sum = classic || AlwaysClassic(id) ? 0 : ProtectedId(id);
        foreach (byte value in data)
        {
            sum += value;
            if (sum > 0xFF) sum -= 0xFF;
        }

        return (byte)~sum;
    }

    /// <summary>The checksum of a LIN data frame.</summary>
    public static byte Checksum(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Checksum(frame.Id, frame.Data.Span, (frame.Flags & FrameFlags.LinClassicChecksum) != 0);
    }
}
