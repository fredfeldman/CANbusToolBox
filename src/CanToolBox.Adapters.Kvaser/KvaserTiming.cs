using CanToolBox.Core;

namespace CanToolBox.Adapters.Kvaser;

/// <summary>
/// CANlib takes a bitrate plus TSEG1/TSEG2/SJW in time quanta and works out the prescaler itself,
/// or one of its predefined bitrate constants.
/// </summary>
internal static class KvaserTiming
{
    private static readonly Dictionary<int, int> PredefinedClassic = new()
    {
        [1_000_000] = KvaserNative.Bitrate1M,
        [500_000] = KvaserNative.Bitrate500K,
        [250_000] = KvaserNative.Bitrate250K,
        [125_000] = KvaserNative.Bitrate125K,
        [100_000] = KvaserNative.Bitrate100K,
        [62_500] = KvaserNative.Bitrate62K,
        [50_000] = KvaserNative.Bitrate50K,
        [83_333] = KvaserNative.Bitrate83K,
        [10_000] = KvaserNative.Bitrate10K,
    };

    /// <summary>
    /// Classic devices run at 8, 16, 24 or 80 MHz; segments worked out for 16 MHz also divide 80 MHz.
    /// </summary>
    public static readonly BitTimingConstraints Classic = new(16_000_000, 1, 64, 1, 16, 1, 8, 4);

    /// <summary>Kvaser CAN FD controllers run at 80 MHz.</summary>
    public static readonly BitTimingConstraints FdNominal = new(80_000_000, 1, 256, 1, 63, 1, 32, 16);

    public static readonly BitTimingConstraints FdData = new(80_000_000, 1, 256, 1, 31, 1, 16, 16);

    /// <summary>Arguments for canSetBusParams: (freq, tseg1, tseg2, sjw); freq is negative for a predefined constant.</summary>
    public static (int Freq, uint Tseg1, uint Tseg2, uint Sjw) Nominal(BusConfig config)
    {
        if (!config.FdEnabled && config.NominalSegments is null && PredefinedClassic.TryGetValue(config.NominalBitrate, out int predefined))
        {
            return (predefined, 0, 0, 0);
        }

        BitTimingConstraints limits = config.FdEnabled ? FdNominal : Classic;
        BitTimingSegments s = config.NominalSegments
            ?? BitTimingCalculator.Calculate(limits, config.NominalBitrate, config.NominalSamplePoint, 0.005)
            ?? throw new NotSupportedException($"Kvaser cannot run at {config.NominalBitrate} bit/s.");
        return (config.NominalBitrate, (uint)s.Tseg1, (uint)s.Tseg2, (uint)s.Sjw);
    }

    /// <summary>Arguments for canSetBusParamsFd: (freq, tseg1, tseg2, sjw).</summary>
    public static (int Freq, uint Tseg1, uint Tseg2, uint Sjw) Data(BusConfig config)
    {
        BitTimingSegments s = config.DataSegments
            ?? BitTimingCalculator.Calculate(FdData, config.DataBitrate, config.DataSamplePoint, 0.005)
            ?? throw new NotSupportedException($"Kvaser cannot run the data phase at {config.DataBitrate} bit/s.");
        return (config.DataBitrate, (uint)s.Tseg1, (uint)s.Tseg2, (uint)s.Sjw);
    }
}
