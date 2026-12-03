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
    /// Finds segment values that hit <paramref name="bitrate"/> exactly with the sample point
    /// closest to <paramref name="samplePoint"/>. On a tie it prefers more time quanta per bit
    /// (finer resolution). Returns null when no prescaler divides the clock to that bitrate exactly.
    /// </summary>
    public static BitTimingSegments? Calculate(BitTimingConstraints c, long bitrate, double samplePoint)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        if (samplePoint is <= 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(samplePoint), samplePoint, "The sample point is a fraction between 0 and 1.");
        }

        BitTimingSegments? best = null;
        double bestError = double.MaxValue;
        int minQuanta = 1 + c.Tseg1Min + c.Tseg2Min;
        int maxQuanta = 1 + c.Tseg1Max + c.Tseg2Max;

        for (int brp = c.BrpMin; brp <= c.BrpMax; brp++)
        {
            long divisor = brp * bitrate;
            if (c.ClockHz % divisor != 0) continue;

            long quanta = c.ClockHz / divisor;
            if (quanta < minQuanta) break; // larger prescalers only give fewer quanta
            if (quanta > maxQuanta) continue;

            int q = (int)quanta;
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
            double error = Math.Abs(candidate.SamplePoint - samplePoint);
            if (error < bestError - 1e-9 || (Math.Abs(error - bestError) <= 1e-9 && q > best!.Value.QuantaPerBit))
            {
                best = candidate;
                bestError = error;
            }
        }

        return best;
    }
}
