namespace CanToolBox.Core;

/// <summary>Conversions between the DLC field and the real payload length.</summary>
public static class Dlc
{
    private static readonly int[] FdLengths = [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64];

    /// <summary>Payload length for a DLC value.</summary>
    /// <remarks>
    /// Classic CAN: DLC 9–15 still means 8 bytes. CAN FD: DLC 9–15 map to 12–64 bytes.
    /// CAN XL: the 11-bit DLC field holds length − 1.
    /// </remarks>
    public static int ToLength(int dlc, FrameFormat format)
    {
        return format switch
        {
            FrameFormat.Classic when dlc is >= 0 and <= 15 => Math.Min(dlc, 8),
            FrameFormat.Fd when dlc is >= 0 and <= 15 => FdLengths[dlc],
            FrameFormat.Xl when dlc is >= 0 and <= 2047 => dlc + 1,
            FrameFormat.Lin when dlc is >= 0 and <= 8 => dlc,
            _ => throw new ArgumentOutOfRangeException(nameof(dlc), dlc, $"Invalid DLC for {format}."),
        };
    }

    /// <summary>DLC value for an exact payload length.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length cannot be expressed exactly in that format.</exception>
    public static int FromLength(int length, FrameFormat format)
    {
        switch (format)
        {
            case FrameFormat.Classic or FrameFormat.Lin when length is >= 0 and <= 8:
                return length;
            case FrameFormat.Fd:
                int index = Array.IndexOf(FdLengths, length);
                if (index >= 0)
                {
                    return index;
                }

                break;
            case FrameFormat.Xl when length is >= 1 and <= CanFrame.MaxXlLength:
                return length - 1;
        }

        throw new ArgumentOutOfRangeException(nameof(length), length, $"No {format} DLC encodes exactly {length} bytes.");
    }

    /// <summary>True when <paramref name="length"/> is one of the 16 lengths a CAN FD frame can carry.</summary>
    public static bool IsValidFdLength(int length) => Array.IndexOf(FdLengths, length) >= 0;

    /// <summary>The smallest valid CAN FD length that holds <paramref name="length"/> bytes (the frame is padded up to it).</summary>
    public static int RoundUpFdLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, CanFrame.MaxFdLength);
        foreach (int candidate in FdLengths)
        {
            if (candidate >= length)
            {
                return candidate;
            }
        }

        return CanFrame.MaxFdLength;
    }
}
