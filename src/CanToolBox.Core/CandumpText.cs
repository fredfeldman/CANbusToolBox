using System.Globalization;
using System.Text;

namespace CanToolBox.Core;

/// <summary>
/// The compact frame syntax of Linux can-utils (cansend / candump -L):
/// <c>123#DEADBEEF</c>, <c>1F334455#11</c> (8 hex digits = 29-bit ID), <c>123#R</c> or <c>123#R4</c> (remote),
/// <c>123##1112233</c> (CAN FD; the digit after ## is a flags nibble: 1 = BRS, 2 = ESI).
/// Dots between data bytes are allowed. CAN XL frames have no form here.
/// </summary>
public static class CandumpText
{
    public static string Format(CanFrame frame)
    {
        if (frame.Format == FrameFormat.Xl || frame.IsError)
        {
            throw new NotSupportedException("Candump syntax has no form for CAN XL or error frames.");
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
