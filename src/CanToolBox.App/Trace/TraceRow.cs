using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Dbc;

namespace CanToolBox.App.Trace;

/// <summary>One line of the trace grid. Text is formatted once, when the row is made; decoded signals only when shown.</summary>
public sealed class TraceRow
{
    /// <summary>Bytes shown in the Data column; longer payloads (FD, XL) end in "…".</summary>
    public const int MaxDataBytesShown = 64;

    private readonly DbcMessage? _message;
    private string? _signals;

    public TraceRow(CanFrame frame, long timeBaseNs, DbcMessage? message = null)
    {
        Frame = frame;
        _message = message;
        Name = message?.Name ?? string.Empty;
        Time = ((frame.TimestampNs - timeBaseNs) / 1e9).ToString("0.000000", CultureInfo.InvariantCulture);
        Channel = frame.Channel.ToString(CultureInfo.InvariantCulture);
        Direction = frame.Direction == FrameDirection.Rx ? "Rx" : "Tx";

        if (frame.IsLin && frame.IsError)
        {
            Id = frame.IdText;
            Type = "LIN error";
            Dlc = string.Empty;
            Length = string.Empty;
            Data = LinErrorText(frame.LinErrorKind);
            return;
        }

        if (frame.IsError)
        {
            Id = "-";
            Type = "Error";
            Dlc = string.Empty;
            Length = frame.Length.ToString(CultureInfo.InvariantCulture);
            Data = frame.DataText();
            return;
        }

        Id = frame.Format == FrameFormat.Xl ? frame.Id.ToString("X3", CultureInfo.InvariantCulture) : frame.IdText;
        Type = frame.Format switch
        {
            FrameFormat.Fd => frame.BitRateSwitch ? "FD BRS" : "FD",
            FrameFormat.Xl => $"XL SDT {frame.Xl.Sdt:X2} VCID {frame.Xl.Vcid:X2} AF {frame.Xl.AcceptanceField:X8}",
            FrameFormat.Lin when frame.IsRemote => "LIN header",
            FrameFormat.Lin => frame.Flags.HasFlag(FrameFlags.LinClassicChecksum) ? "LIN classic" : "LIN",
            _ when frame.IsRemote => "CAN RTR",
            _ => "CAN",
        };
        if (frame.ErrorStateIndicator) Type += " ESI";
        if (frame.IsExtended) Type += " Ext";
        Dlc = frame.Dlc.ToString(CultureInfo.InvariantCulture);
        Length = frame.Length.ToString(CultureInfo.InvariantCulture);
        Data = frame.DataText(MaxDataBytesShown);
    }

    public CanFrame Frame { get; }
    public string Time { get; }
    public string Channel { get; }
    public string Direction { get; }
    public string Id { get; }
    public string Type { get; }
    public string Dlc { get; }
    public string Length { get; }
    public string Data { get; }

    /// <summary>The DBC message name, if a loaded DBC knows this frame.</summary>
    public string Name { get; }

    /// <summary>The decoded signals as one line; worked out the first time the grid shows the row.</summary>
    public string Signals => _signals ??= Decode(_message, Frame);

    public static string Decode(DbcMessage? message, CanFrame frame)
    {
        if (message is null || frame.IsRemote) return string.Empty;
        return string.Join("   ", message.Decode(frame.Data.Span).Select(d => $"{d.Signal.Name}={d.Text}"));
    }

    private static string LinErrorText(LinError error) => error switch
    {
        LinError.NoResponse => "no response",
        LinError.Checksum => "checksum error",
        LinError.Parity => "ID parity error",
        LinError.Sync => "sync error",
        LinError.Bit => "bit error (collision or short)",
        LinError.IncompleteResponse => "response incomplete",
        _ => "error",
    };
}
