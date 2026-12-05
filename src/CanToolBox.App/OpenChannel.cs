using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.App;

/// <summary>One open bus: the device, the settings it was opened with, and the number its frames carry.</summary>
public sealed class OpenChannel(IBusChannel channel, DeviceInfo device, BusConfig config)
{
    public IBusChannel Channel { get; } = channel;

    public DeviceInfo Device { get; } = device;

    public BusConfig Config { get; } = config;

    /// <summary>The channel number shown in the trace (Ch) and used by the filter (ch2).</summary>
    public int Number => Config.Channel;

    /// <summary>How the channel was set up, such as "500 kbit/s, listen-only".</summary>
    public string Settings => Describe(Config);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Number}: {Device.DisplayName}");

    public static string Describe(BusConfig c)
    {
        ArgumentNullException.ThrowIfNull(c);
        string text = c.NominalBitrate < 50_000
            ? string.Create(CultureInfo.InvariantCulture, $"{c.NominalBitrate:N0} baud")
            : string.Create(CultureInfo.InvariantCulture, $"{c.NominalBitrate / 1000.0:0.###} kbit/s");
        if (c.FdEnabled) text += string.Create(CultureInfo.InvariantCulture, $", FD data {c.DataBitrate / 1_000_000.0:0.###} Mbit/s");
        if (c.XlEnabled) text += ", XL";
        if (c.ListenOnly) text += ", listen-only";
        return text;
    }

    /// <summary>The lowest channel number from 1 up that <paramref name="open"/> does not use.</summary>
    public static int FreeNumber(IEnumerable<OpenChannel> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var used = open.Select(o => o.Number).ToHashSet();
        int n = 1;
        while (used.Contains(n)) n++;
        return n;
    }
}
