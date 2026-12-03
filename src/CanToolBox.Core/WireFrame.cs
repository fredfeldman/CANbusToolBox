namespace CanToolBox.Core;

/// <summary>Builds frames from the fields vendor APIs and USB protocols hand over, and back.</summary>
public static class WireFrame
{
    /// <summary>Makes a frame from raw fields.</summary>
    /// <param name="dlc">The DLC code (0–15) for Classic and FD frames.</param>
    /// <param name="payload">The adapter's data buffer; only as many bytes as the DLC says are used.</param>
    public static CanFrame FromFields(uint id, bool extended, bool remote, bool fd, bool brs, bool esi, int dlc, ReadOnlySpan<byte> payload)
    {
        id &= extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId;
        dlc = Math.Clamp(dlc, 0, 15);
        if (fd)
        {
            int length = Dlc.ToLength(dlc, FrameFormat.Fd);
            return CanFrame.Fd(id, Take(payload, length), extended, brs, esi);
        }

        if (remote) return CanFrame.Remote(id, dlc, extended);
        int classicLength = Math.Min(dlc, CanFrame.MaxClassicLength);
        return CanFrame.Classic(id, Take(payload, classicLength), extended, dlc > 8 ? dlc : null);
    }

    /// <summary>Same as <see cref="FromFields"/>, for APIs that give the payload length in bytes instead of a DLC.</summary>
    public static CanFrame FromLength(uint id, bool extended, bool remote, bool fd, bool brs, bool esi, int length, ReadOnlySpan<byte> payload)
    {
        if (fd)
        {
            length = Dlc.RoundUpFdLength(Math.Clamp(length, 0, 64));
            return FromFields(id, extended, false, true, brs, esi, Dlc.FromLength(length, FrameFormat.Fd), payload);
        }

        return FromFields(id, extended, remote, false, false, false, Math.Clamp(length, 0, 15), payload);
    }

    private static byte[] Take(ReadOnlySpan<byte> payload, int length)
    {
        byte[] data = new byte[length];
        payload[..Math.Min(length, payload.Length)].CopyTo(data);
        return data;
    }
}
