namespace CanToolBox.Core;

/// <summary>
/// Raw bit-timing segment values. <see cref="Tseg1"/> includes the propagation segment
/// (PROP_SEG + PHASE_SEG1), the way most CAN controllers expose it.
/// </summary>
public readonly record struct BitTimingSegments(int Brp, int Tseg1, int Tseg2, int Sjw)
{
    /// <summary>Time quanta per bit: sync segment + TSEG1 + TSEG2.</summary>
    public int QuantaPerBit => 1 + Tseg1 + Tseg2;

    public double SamplePoint => (1.0 + Tseg1) / QuantaPerBit;

    public double Bitrate(long clockHz) => (double)clockHz / (Brp * QuantaPerBit);

    public override string ToString() => $"BRP={Brp} TSEG1={Tseg1} TSEG2={Tseg2} SJW={Sjw} ({QuantaPerBit} tq, SP {SamplePoint:P1})";
}

/// <summary>The limits of one controller's bit-timing registers.</summary>
public sealed record BitTimingConstraints(
    long ClockHz,
    int BrpMin,
    int BrpMax,
    int Tseg1Min,
    int Tseg1Max,
    int Tseg2Min,
    int Tseg2Max,
    int SjwMax);

public static class BitTimingCalculator
{
    /// <summary>
    /// Finds segment values that hit <paramref name="bitrate"/> with the sample point closest to
    /// <paramref name="samplePoint"/>. Exact bitrates win; with <paramref name="maxBitrateError"/> above zero
    /// (0.005 = 0.5 %), a near bitrate is accepted when no exact one exists, as for 83.333 kbit/s.
    /// Among equal bitrate errors the closest sample point wins, then more time quanta per bit.
    /// Returns null when nothing is close enough.
    /// </summary>
    /// <param name="brpStep">Only prescalers that are a multiple of this are used, for controllers that take the prescaler in steps.</param>
    public static BitTimingSegments? Calculate(BitTimingConstraints c, long bitrate, double samplePoint, double maxBitrateError = 0, int brpStep = 1)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(brpStep);
        if (samplePoint is <= 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(samplePoint), samplePoint, "The sample point is a fraction between 0 and 1.");
        }

        BitTimingSegments? best = null;
        double bestRateError = double.MaxValue;
        double bestSpError = double.MaxValue;
        int minQuanta = 1 + c.Tseg1Min + c.Tseg2Min;
        int maxQuanta = 1 + c.Tseg1Max + c.Tseg2Max;

        for (int brp = c.BrpMin; brp <= c.BrpMax; brp++)
        {
            double exactQuanta = (double)c.ClockHz / ((double)brp * bitrate);
            if (exactQuanta < minQuanta - 0.5) break; // larger prescalers only give fewer quanta
            if (brp % brpStep != 0) continue;
            int q = (int)Math.Round(exactQuanta);
            if (q < minQuanta || q > maxQuanta) continue;

            double actual = (double)c.ClockHz / ((double)brp * q);
            double rateError = Math.Abs(actual - bitrate) / bitrate;
            bool exact = c.ClockHz % ((long)brp * q) == 0 && c.ClockHz / ((long)brp * q) == bitrate;
            if (exact) rateError = 0;
            else if (rateError > maxBitrateError) continue;

            int tseg1 = (int)Math.Round(samplePoint * q) - 1;
            tseg1 = Math.Clamp(tseg1, c.Tseg1Min, c.Tseg1Max);
            int tseg2 = q - 1 - tseg1;
            if (tseg2 < c.Tseg2Min)
            {
                tseg2 = c.Tseg2Min;
                tseg1 = q - 1 - tseg2;
            }
            else if (tseg2 > c.Tseg2Max)
            {
                tseg2 = c.Tseg2Max;
                tseg1 = q - 1 - tseg2;
            }

            if (tseg1 < c.Tseg1Min || tseg1 > c.Tseg1Max) continue;

            var candidate = new BitTimingSegments(brp, tseg1, tseg2, Math.Min(tseg2, c.SjwMax));
            double spError = Math.Abs(candidate.SamplePoint - samplePoint);
            bool better = rateError < bestRateError - 1e-9
                || (Math.Abs(rateError - bestRateError) <= 1e-9
                    && (spError < bestSpError - 1e-9 || (Math.Abs(spError - bestSpError) <= 1e-9 && q > best!.Value.QuantaPerBit)));
            if (better)
            {
                best = candidate;
                bestRateError = rateError;
                bestSpError = spError;
            }
        }

        return best;
    }
}
