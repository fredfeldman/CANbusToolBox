using System.Globalization;
using CanToolBox.App.Trace;
using CanToolBox.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CanToolBox.App.Monitor;

/// <summary>One line of the per-ID view, updated in place as frames of that ID arrive.</summary>
public sealed partial class MessageRow : ObservableObject
{
    public MessageRow(MessageKey key, CanFrame first)
    {
        Key = key;
        var row = new TraceRow(first, 0);
        Channel = row.Channel;
        Direction = row.Direction;
        Id = row.Id;
        Type = row.Type;
    }

    public MessageKey Key { get; }

    public string Channel { get; }

    public string Direction { get; }

    public string Id { get; }

    public string Type { get; }

    /// <summary>The DBC message name, if a loaded DBC knows this ID.</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>The decoded signals of the last frame.</summary>
    [ObservableProperty]
    public partial string Signals { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Dlc { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Data { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long Count { get; set; }

    [ObservableProperty]
    public partial string LastTime { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Cycle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MinCycle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MaxCycle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AverageCycle { get; set; } = string.Empty;

    /// <summary>Seconds since the payload last changed; empty while it never has.</summary>
    [ObservableProperty]
    public partial string DataChanged { get; set; } = string.Empty;

    public void Update(MessageStats s, long timeBaseNs)
    {
        if (s.Count == Count) return;
        CanFrame f = s.LastFrame;
        Count = s.Count;
        Dlc = f.IsError ? string.Empty : f.Dlc.ToString(CultureInfo.InvariantCulture);
        Data = f.DataText(TraceRow.MaxDataBytesShown);
        LastTime = Seconds(f.TimestampNs - timeBaseNs);
        bool timed = s.Count > 1 && s.MaxCycleNs > 0;
        Cycle = timed ? Millis(s.LastCycleNs) : string.Empty;
        MinCycle = timed ? Millis(s.MinCycleNs) : string.Empty;
        MaxCycle = timed ? Millis(s.MaxCycleNs) : string.Empty;
        AverageCycle = timed ? Millis(s.AverageCycleNs) : string.Empty;
        DataChanged = s.DataChangedNs > 0 ? Seconds(s.DataChangedNs - timeBaseNs) : string.Empty;
    }

    /// <summary>Order of the per-ID list: channel, then 11-bit before 29-bit, then ID, format and direction.</summary>
    public static int Compare(MessageKey a, MessageKey b)
    {
        int c = a.Channel.CompareTo(b.Channel);
        if (c == 0) c = a.Extended.CompareTo(b.Extended);
        if (c == 0) c = a.Id.CompareTo(b.Id);
        if (c == 0) c = a.Format.CompareTo(b.Format);
        if (c == 0) c = a.Direction.CompareTo(b.Direction);
        return c;
    }

    private static string Seconds(long ns) => (ns / 1e9).ToString("0.000000", CultureInfo.InvariantCulture);

    private static string Millis(double ns) => (ns / 1e6).ToString("0.0", CultureInfo.InvariantCulture);
}
