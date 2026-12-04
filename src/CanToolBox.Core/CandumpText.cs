using System.Globalization;
using System.Text;

namespace CanToolBox.Core;

/// <summary>
/// The compact frame syntax of Linux can-utils (cansend / candump -L):
/// <c>123#DEADBEEF</c>, <c>1F334455#11</c> (8 hex digits = 29-bit ID), <c>123#R</c> or <c>123#R4</c> (remote),
/// <c>123##1112233</c> (CAN FD; the digit after ## is a flags nibble: 1 = BRS, 2 = ESI).
/// CAN XL as in can-utils: <c>&lt;vcid:2&gt;&lt;prio:3&gt;#&lt;flags:2&gt;:&lt;sdt:2&gt;:&lt;af:8&gt;#&lt;data&gt;</c>, for example
/// <c>00123#80:00:00000000#1122</c> (flags 0x80 = XL frame, 0x01 = SEC).
/// Dots between data bytes are allowed.
/// LIN frames use this tool's own form, not a can-utils one: <c>L12#0102</c> (enhanced checksum),
/// <c>L12#0102_c</c> (classic checksum) and <c>L12#R</c> (header only, asking a slave to answer).
/// </summary>
public static class CandumpText
{
    public static string Format(CanFrame frame)
    {
        if (frame.IsError)
        {
            throw new NotSupportedException("Candump syntax has no form for error frames.");
        }

        if (frame.Format == FrameFormat.Xl)
        {
            int xlFlags = 0x80 | (frame.Flags.HasFlag(FrameFlags.SimpleExtendedContent) ? 0x01 : 0);
            return $"{frame.Xl.Vcid:X2}{frame.Id:X3}#{xlFlags:X2}:{frame.Xl.Sdt:X2}:{frame.Xl.AcceptanceField:X8}#{Convert.ToHexString(frame.Data.Span)}";
        }

        if (frame.IsLin)
        {
            if (frame.IsRemote) return $"L{frame.Id:X2}#R";
            string classic = frame.Flags.HasFlag(FrameFlags.LinClassicChecksum) && !LinBus.AlwaysClassic(frame.Id) ? "_c" : string.Empty;
            return $"L{frame.Id:X2}#{Convert.ToHexString(frame.Data.Span)}{classic}";
        }

        var sb = new StringBuilder(frame.IdText);
        if (frame.Format == FrameFormat.Fd)
        {
            int flags = (frame.BitRateSwitch ? 1 : 0) | (frame.ErrorStateIndicator ? 2 : 0);
            sb.Append("##").Append(flags.ToString("X1"));
        }
        else if (frame.IsRemote)
        {
            sb.Append("#R");
            if (frame.Dlc > 0) sb.Append(frame.Dlc.ToString("X1"));
            return sb.ToString();
        }
        else
        {
            sb.Append('#');
        }

        foreach (byte b in frame.Data.Span)
        {
            sb.Append(b.ToString("X2"));
        }

        if (frame.Format == FrameFormat.Classic && frame.Dlc > frame.Length)
        {
            sb.Append('_').Append(frame.Dlc.ToString("X1"));
        }

        return sb.ToString();
    }

    public static CanFrame Parse(string text)
    {
        return TryParse(text, out CanFrame? frame, out string? error)
            ? frame
            : throw new FormatException(error);
    }

    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CanFrame? frame, out string? error)
    {
        frame = null;
        error = null;
        string s = (text ?? string.Empty).Trim();
        int hash = s.IndexOf('#');
        if (hash <= 0)
        {
            error = "Expected <id>#<data>, for example 123#DEADBEEF.";
            return false;
        }

        string idPart = s[..hash];
        if (idPart.Length == 3 && idPart[0] is 'L' or 'l') return TryParseLin(idPart[1..], s[(hash + 1)..], out frame, out error);
        if (idPart.Length == 5 && s.IndexOf(':', hash) > hash) return TryParseXl(idPart, s[(hash + 1)..], out frame, out error);
        bool extended;
        if (idPart.Length == 3) extended = false;
        else if (idPart.Length == 8) extended = true;
        else
        {
            error = "The ID needs 3 hex digits (11-bit) or 8 hex digits (29-bit).";
            return false;
        }

        if (!uint.TryParse(idPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id))
        {
            error = $"'{idPart}' is not a hex ID.";
            return false;
        }

        string rest = s[(hash + 1)..];
        try
        {
            if (rest.StartsWith('#'))
            {
                if (rest.Length < 2 || !int.TryParse(rest.AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int fdFlags))
                {
                    error = "A CAN FD frame needs a flags digit after ##, for example 123##1AABB.";
                    return false;
                }

                if (!TryParseHex(rest[2..], out byte[]? fdData, out error)) return false;
                frame = CanFrame.Fd(id, fdData, extended, (fdFlags & 1) != 0, (fdFlags & 2) != 0);
                return true;
            }

            if (rest.StartsWith('R') || rest.StartsWith('r'))
            {
                int dlc = 0;
                if (rest.Length > 1 && !int.TryParse(rest.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out dlc))
                {
                    error = "A remote frame is written <id>#R or <id>#R<dlc>.";
                    return false;
                }

                frame = CanFrame.Remote(id, dlc, extended);
                return true;
            }

            int? rawDlc = null;
            int underscore = rest.IndexOf('_');
            if (underscore >= 0)
            {
                if (!int.TryParse(rest.AsSpan(underscore + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int d))
                {
                    error = "The DLC after _ must be one hex digit.";
                    return false;
                }

                rawDlc = d;
                rest = rest[..underscore];
            }

            if (!TryParseHex(rest, out byte[]? data, out error)) return false;
            frame = CanFrame.Classic(id, data, extended, rawDlc);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseLin(string idPart, string rest, out CanFrame? frame, out string? error)
    {
        frame = null;
        if (!uint.TryParse(idPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id) || id > CanFrame.MaxLinId)
        {
            error = "A LIN ID is 2 hex digits, 00–3F, as in L12#0102.";
            return false;
        }

        if (rest is "R" or "r")
        {
            frame = CanFrame.LinHeader(id);
            error = null;
            return true;
        }

        bool classic = rest.EndsWith("_c", StringComparison.OrdinalIgnoreCase);
        if (classic) rest = rest[..^2];
        if (!TryParseHex(rest, out byte[]? data, out error)) return false;
        if (data.Length > CanFrame.MaxLinLength)
        {
            error = "A LIN frame carries at most 8 bytes.";
            return false;
        }

        frame = CanFrame.Lin(id, data, classic);
        return true;
    }

    private static bool TryParseXl(string idPart, string rest, out CanFrame? frame, out string? error)
    {
        frame = null;
        error = "A CAN XL frame is written <vcid:2><prio:3>#<flags:2>:<sdt:2>:<af:8>#<data>, for example 00123#80:00:00000000#1122.";
        string[] parts = rest.Split('#');
        if (parts.Length != 2) return false;
        string[] header = parts[0].Split(':');
        if (header.Length != 3 || header[0].Length != 2 || header[1].Length != 2 || header[2].Length != 8) return false;
        if (!byte.TryParse(idPart.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte vcid)
            || !uint.TryParse(idPart.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint prio)
            || !byte.TryParse(header[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte flags)
            || !byte.TryParse(header[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte sdt)
            || !uint.TryParse(header[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint af))
        {
            return false;
        }

        if (prio > CanFrame.MaxXlPriorityId)
        {
            error = "A CAN XL priority ID is at most 7FF.";
            return false;
        }

        if (!TryParseHex(parts[1], out byte[]? data, out error)) return false;
        if (data.Length is < 1 or > CanFrame.MaxXlLength)
        {
            error = "A CAN XL frame carries 1–2048 bytes.";
            return false;
        }

        frame = CanFrame.XlFrame(prio, data, new XlFields(sdt, vcid, af), (flags & 0x01) != 0);
        error = null;
        return true;
    }

    private static bool TryParseHex(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? bytes, out string? error)
    {
        string digits = text.Replace(".", string.Empty, StringComparison.Ordinal);
        bytes = null;
        error = null;
        if (digits.Length % 2 != 0)
        {
            error = "The data needs an even number of hex digits.";
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(digits);
            return true;
        }
        catch (FormatException)
        {
            error = $"'{text}' is not hex data.";
            return false;
        }
    }
}
