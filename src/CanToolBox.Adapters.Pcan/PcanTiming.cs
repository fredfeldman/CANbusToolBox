using System.Globalization;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Pcan;

/// <summary>Bit timing in the forms PCAN-Basic takes: BTR0/BTR1 for Classic CAN, a parameter string for CAN FD.</summary>
internal static class PcanTiming
{
    /// <summary>PEAK's predefined Classic CAN timings (SJA1000 registers at 8 MHz).</summary>
    private static readonly Dictionary<int, ushort> Predefined = new()
    {
        [1_000_000] = 0x0014,
        [800_000] = 0x0016,
        [500_000] = 0x001C,
        [250_000] = 0x011C,
        [125_000] = 0x031C,
        [100_000] = 0x432F,
        [95_238] = 0xC34E,
        [83_333] = 0x852B,
        [50_000] = 0x472F,
        [47_619] = 0x1414,
        [33_333] = 0x8B2F,
        [20_000] = 0x532F,
        [10_000] = 0x672F,
        [5_000] = 0x7F7F,
    };

    /// <summary>The SJA1000-style timing PCAN uses for Classic CAN: 8 MHz.</summary>
    public static readonly BitTimingConstraints Classic = new(8_000_000, 1, 64, 1, 16, 1, 8, 4);

    /// <summary>PCAN FD controllers at 80 MHz, with the register ranges PCAN-Basic accepts.</summary>
    public static readonly BitTimingConstraints FdNominal = new(80_000_000, 1, 1024, 1, 256, 1, 128, 128);

    public static readonly BitTimingConstraints FdData = new(80_000_000, 1, 1024, 1, 32, 1, 16, 16);

    /// <summary>The BTR0/BTR1 word for a Classic CAN channel.</summary>
    public static ushort Btr0Btr1(BusConfig config)
    {
        if (config.NominalSegments is null && Predefined.TryGetValue(config.NominalBitrate, out ushort predefined)) return predefined;
        BitTimingSegments s = config.NominalSegments
            ?? BitTimingCalculator.Calculate(Classic, config.NominalBitrate, config.NominalSamplePoint, 0.005)
            ?? throw new NotSupportedException($"PCAN cannot run Classic CAN at {config.NominalBitrate} bit/s.");
        if (s.Brp is < 1 or > 64 || s.Tseg1 is < 1 or > 16 || s.Tseg2 is < 1 or > 8 || s.Sjw is < 1 or > 4)
        {
            throw new NotSupportedException($"PCAN cannot use the segments {s} for Classic CAN.");
        }

        int btr0 = ((s.Sjw - 1) << 6) | (s.Brp - 1);
        int btr1 = ((s.Tseg2 - 1) << 4) | (s.Tseg1 - 1);
        return (ushort)((btr0 << 8) | btr1);
    }

    /// <summary>The CAN_InitializeFD parameter string for a CAN FD channel.</summary>
    public static string FdBitrate(BusConfig config)
    {
        BitTimingSegments n = config.NominalSegments
            ?? BitTimingCalculator.Calculate(FdNominal, config.NominalBitrate, config.NominalSamplePoint, 0.005)
            ?? throw new NotSupportedException($"PCAN cannot run the nominal phase at {config.NominalBitrate} bit/s.");
        BitTimingSegments d = config.DataSegments
            ?? BitTimingCalculator.Calculate(FdData, config.DataBitrate, config.DataSamplePoint, 0.005)
            ?? throw new NotSupportedException($"PCAN cannot run the data phase at {config.DataBitrate} bit/s.");
        return string.Create(CultureInfo.InvariantCulture,
            $"f_clock_mhz=80, nom_brp={n.Brp}, nom_tseg1={n.Tseg1}, nom_tseg2={n.Tseg2}, nom_sjw={n.Sjw}, data_brp={d.Brp}, data_tseg1={d.Tseg1}, data_tseg2={d.Tseg2}, data_sjw={d.Sjw}");
    }
}
