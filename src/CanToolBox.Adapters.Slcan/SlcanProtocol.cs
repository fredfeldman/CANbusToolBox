using System.Globalization;
using System.Text;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Slcan;

/// <summary>
/// The Lawicel / SLCAN ASCII protocol, with the CAN FD extension used by CANable 2.0 firmware.
/// </summary>
/// <remarks>
/// Frame lines (sent and received), all ending in carriage return:
/// <list type="bullet">
/// <item><c>tiiildd…</c> Classic, 11-bit ID; <c>Tiiiiiiiildd…</c> Classic, 29-bit ID</item>
/// <item><c>riiil</c> / <c>Riiiiiiiil</c> remote frames</item>
/// <item><c>d</c> / <c>D</c> CAN FD without bit-rate switch; <c>b</c> / <c>B</c> CAN FD with bit-rate switch</item>
/// </list>
/// A received line may end in four extra hex digits: a millisecond timestamp (0–59999) when the device has timestamps on (<c>Z1</c>).
/// The device answers a command with a carriage return (OK) or BEL, 0x07 (error); after a transmit some firmwares answer <c>z</c> or <c>Z</c>.
/// </remarks>
public static class SlcanProtocol
{
    public const char Ok = '\r';
    public const char Error = '\a';

    /// <summary>Nominal bitrates and their <c>Sn</c> command digit.</summary>
    public static IReadOnlyDictionary<int, char> NominalBitrateCodes { get; } = new Dictionary<int, char>
    {
        [10_000] = '0',
        [20_000] = '1',
        [50_000] = '2',
        [100_000] = '3',
        [125_000] = '4',
        [250_000] = '5',
        [500_000] = '6',
        [800_000] = '7',
        [1_000_000] = '8',
    };

    /// <summary>
    /// CAN FD data bitrates and their <c>Yn</c> command digit (the digit is the rate in Mbit/s).
    /// This follows the CANable 2.0 firmware; other SLCAN FD firmwares may differ.
    /// </summary>
    public static IReadOnlyDictionary<int, char> DataBitrateCodes { get; } = new Dictionary<int, char>
    {
        [1_000_000] = '1',
        [2_000_000] = '2',
        [4_000_000] = '4',
        [5_000_000] = '5',
        [8_000_000] = '8',
    };

    public static string SetNominalBitrateCommand(int bitrate)
    {
        return NominalBitrateCodes.TryGetValue(bitrate, out char code)
            ? $"S{code}"
            : throw new ArgumentException($"SLCAN has no code for {bitrate} bit/s. Supported: {string.Join(", ", NominalBitrateCodes.Keys)}.", nameof(bitrate));
    }

    public static string SetDataBitrateCommand(int bitrate)
    {
        return DataBitrateCodes.TryGetValue(bitrate, out char code)
            ? $"Y{code}"
            : throw new ArgumentException($"SLCAN has no CAN FD data-bitrate code for {bitrate} bit/s. Supported: {string.Join(", ", DataBitrateCodes.Keys)}.", nameof(bitrate));
    }

    /// <summary>The line (without the closing carriage return) that sends <paramref name="frame"/>.</summary>
    public static string EncodeFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsError)
        {
            throw new NotSupportedException("Error frames cannot be sent.");
        }

        char type = frame.Format switch
        {
            FrameFormat.Classic when frame.IsRemote => frame.IsExtended ? 'R' : 'r',
            FrameFormat.Classic => frame.IsExtended ? 'T' : 't',
            FrameFormat.Fd when frame.BitRateSwitch => frame.IsExtended ? 'B' : 'b',
            FrameFormat.Fd => frame.IsExtended ? 'D' : 'd',
            _ => throw new NotSupportedException("SLCAN cannot carry CAN XL frames."),
        };

        var sb = new StringBuilder(1 + 8 + 1 + frame.Length * 2);
        sb.Append(type);
        sb.Append(frame.IsExtended ? frame.Id.ToString("X8", CultureInfo.InvariantCulture) : frame.Id.ToString("X3", CultureInfo.InvariantCulture));
        sb.Append(frame.Dlc.ToString("X1", CultureInfo.InvariantCulture));
        foreach (byte b in frame.Data.Span)
        {
            sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>Decodes one received frame line (without its carriage return).</summary>
    /// <param name="timestampMs">The device's 0–59999 ms timestamp, when the line carries one.</param>
    public static bool TryDecodeFrame(ReadOnlySpan<char> line, out CanFrame? frame, out int? timestampMs)
    {
        frame = null;
        timestampMs = null;
        if (line.IsEmpty) return false;

        char type = line[0];
        bool extended;
        FrameFormat format;
        bool remote = false, brs = false;
        switch (type)
        {
            case 't': extended = false; format = FrameFormat.Classic; break;
            case 'T': extended = true; format = FrameFormat.Classic; break;
            case 'r': extended = false; format = FrameFormat.Classic; remote = true; break;
            case 'R': extended = true; format = FrameFormat.Classic; remote = true; break;
            case 'd': extended = false; format = FrameFormat.Fd; break;
            case 'D': extended = true; format = FrameFormat.Fd; break;
            case 'b': extended = false; format = FrameFormat.Fd; brs = true; break;
            case 'B': extended = true; format = FrameFormat.Fd; brs = true; break;
            default: return false;
        }

        int idDigits = extended ? 8 : 3;
        if (line.Length < 1 + idDigits + 1) return false;
        if (!uint.TryParse(line.Slice(1, idDigits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id)) return false;
        if (!int.TryParse(line.Slice(1 + idDigits, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int dlc)) return false;

        ReadOnlySpan<char> rest = line[(2 + idDigits)..];
        int dataLength = remote ? 0 : Dlc.ToLength(dlc, format);
        int dataDigits = dataLength * 2;
        if (rest.Length != dataDigits && rest.Length != dataDigits + 4) return false;

        byte[] data = new byte[dataLength];
        for (int i = 0; i < dataLength; i++)
        {
            if (!byte.TryParse(rest.Slice(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out data[i])) return false;
        }

        if (rest.Length == dataDigits + 4)
        {
            if (!int.TryParse(rest.Slice(dataDigits, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int ts)) return false;
            timestampMs = ts;
        }

        try
        {
            frame = format switch
            {
                FrameFormat.Fd => CanFrame.Fd(id, data, extended, brs),
                _ when remote => CanFrame.Remote(id, dlc, extended),
                _ => CanFrame.Classic(id, data, extended, dlc > 8 ? dlc : null),
            };
            return true;
        }
        catch (ArgumentException)
        {
            return false; // ID out of range for its width and the like
        }
    }
}

/// <summary>What the device said, one item per line or BEL.</summary>
public enum SlcanReplyKind
{
    /// <summary>A bare carriage return: the last command worked.</summary>
    Ok,

    /// <summary>BEL: the last command failed.</summary>
    Error,

    /// <summary><c>z</c> or <c>Z</c>: a transmit was accepted.</summary>
    TransmitAck,

    /// <summary>A received frame.</summary>
    Frame,

    /// <summary>Any other reply, such as the answer to <c>V</c> (version) or <c>F</c> (status flags).</summary>
    Other,
}

public readonly record struct SlcanReply(SlcanReplyKind Kind, string Text);

/// <summary>Splits the byte stream from the device into replies. Not thread-safe.</summary>
public sealed class SlcanReplyReader
{
    private readonly StringBuilder _line = new(160);

    /// <summary>A line longer than this is garbage (a 64-byte FD frame with timestamp is 1 + 8 + 1 + 128 + 4 = 142 characters).</summary>
    public const int MaxLineLength = 200;

    public void Feed(ReadOnlySpan<byte> bytes, List<SlcanReply> replies)
    {
        foreach (byte b in bytes)
        {
            switch (b)
            {
                case (byte)SlcanProtocol.Ok:
                    replies.Add(Classify(_line.ToString()));
                    _line.Clear();
                    break;
                case (byte)SlcanProtocol.Error:
                    _line.Clear();
                    replies.Add(new SlcanReply(SlcanReplyKind.Error, string.Empty));
                    break;
                case (byte)'\n':
                    break; // some firmwares send CR LF
                default:
                    if (_line.Length < MaxLineLength) _line.Append((char)b);
                    break;
            }
        }
    }

    private static SlcanReply Classify(string line)
    {
        if (line.Length == 0) return new SlcanReply(SlcanReplyKind.Ok, line);
        if (line is "z" or "Z") return new SlcanReply(SlcanReplyKind.TransmitAck, line);
        return line[0] switch
        {
            't' or 'T' or 'r' or 'R' or 'd' or 'D' or 'b' or 'B' => new SlcanReply(SlcanReplyKind.Frame, line),
            _ => new SlcanReply(SlcanReplyKind.Other, line),
        };
    }
}
