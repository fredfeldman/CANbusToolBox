using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.App.Trace;

/// <summary>One line of the trace grid. Text is formatted once, when the row is made.</summary>
public sealed class TraceRow
{
    /// <summary>Bytes shown in the Data column; longer payloads (FD, XL) end in "…".</summary>
    public const int MaxDataBytesShown = 64;

    public TraceRow(CanFrame frame, long timeBaseNs)
    {
        Frame = frame;
        Time = ((frame.TimestampNs - timeBaseNs) / 1e9).ToString("0.000000", CultureInfo.InvariantCulture);
        Channel = frame.Channel.ToString(CultureInfo.InvariantCulture);
        Direction = frame.Direction == FrameDirection.Rx ? "Rx" : "Tx";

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
}
