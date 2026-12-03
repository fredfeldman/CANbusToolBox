namespace CanToolBox.Core;

/// <summary>The parts of a 29-bit SAE J1939 identifier.</summary>
public static class J1939Id
{
    /// <summary>The parameter group number. For PDU1 (PF below 240) the PS byte is a destination address and is not part of it.</summary>
    public static uint Pgn(uint id)
    {
        uint pf = (id >> 16) & 0xFF;
        uint dpEdp = (id >> 24) & 0x3;
        return (dpEdp << 16) | (pf << 8) | (pf >= 240 ? (id >> 8) & 0xFF : 0);
    }

    public static byte SourceAddress(uint id) => (byte)id;

    public static int Priority(uint id) => (int)((id >> 26) & 0x7);

    /// <summary>The destination address of a PDU1 message, or null for PDU2 (broadcast) messages.</summary>
    public static byte? DestinationAddress(uint id) => ((id >> 16) & 0xFF) < 240 ? (byte)(id >> 8) : null;

    /// <summary>Builds an identifier. <paramref name="destination"/> applies only to PDU1 PGNs.</summary>
    public static uint Build(uint pgn, byte source, int priority = 6, byte destination = 0xFF)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pgn, 0x3FFFFu);
        ArgumentOutOfRangeException.ThrowIfNegative(priority);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(priority, 7);
        uint pf = (pgn >> 8) & 0xFF;
        uint ps = pf < 240 ? destination : pgn & 0xFF;
        return ((uint)priority << 26) | ((pgn >> 16) << 24) | (pf << 16) | (ps << 8) | source;
    }
}
