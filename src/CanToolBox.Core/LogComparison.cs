using System.Globalization;
using System.Text;

namespace CanToolBox.Core;

/// <summary>How one payload bit compares between two recordings.</summary>
public enum BitComparison
{
    /// <summary>Not in the payload of one of them (or of either).</summary>
    Absent,

    /// <summary>The same value in every frame of both.</summary>
    ConstantSame,

    /// <summary>Constant in each, but 0 in one and 1 in the other.</summary>
    ConstantDifferent,

    /// <summary>Changes in the first recording, constant in the second.</summary>
    ChangesOnlyInA,

    /// <summary>Changes in the second recording, constant in the first.</summary>
    ChangesOnlyInB,

    /// <summary>Changes in both.</summary>
    ChangesInBoth,
}

/// <summary>How an identifier compares overall.</summary>
public enum IdComparison
{
    OnlyInA,
    OnlyInB,

    /// <summary>In both, and at least one bit differs as <see cref="BitComparison.ConstantDifferent"/>, ChangesOnlyInA or ChangesOnlyInB.</summary>
    BitsDiffer,

    /// <summary>In both with the same bits, but a payload length or the cycle time differs noticeably.</summary>
    TimingOrLengthDiffers,

    Same,
}

/// <summary>One identifier in both recordings.</summary>
/// <param name="Key">Channel 0 when channels were ignored.</param>
/// <param name="CycleA">Average time between frames in the first recording, in milliseconds; null with fewer than two frames.</param>
/// <param name="Bits">Per payload bit (DBC numbering: byte × 8 + bit), up to the longer payload.</param>
/// <param name="ValueA">Each bit's value in the first recording where it is constant there.</param>
public sealed record IdDifference(
    FrameIdKey Key,
    long FramesA,
    long FramesB,
    double? CycleA,
    double? CycleB,
    int LengthA,
    int LengthB,
    IdComparison Result,
    BitComparison[] Bits,
    byte[] ValueA,
    byte[] ValueB)
{
    /// <summary>Bits that tell the recordings apart: changes in one only, or constant at different values.</summary>
    public int DifferingBits => Bits.Count(b => b is BitComparison.ConstantDifferent or BitComparison.ChangesOnlyInA or BitComparison.ChangesOnlyInB);

    /// <summary>
    /// "changes only in B: 2.0–2.3 · differs: 4.7 (A 0, B 1)": bits by byte.bit, runs of neighbours joined.
    /// Empty when no bit differs.
    /// </summary>
    public string Describe()
    {
        var parts = new List<string>();
        Add(parts, "changes only in A", BitComparison.ChangesOnlyInA, withValues: false);
        Add(parts, "changes only in B", BitComparison.ChangesOnlyInB, withValues: false);
        Add(parts, "differs", BitComparison.ConstantDifferent, withValues: true);
        if (LengthA != LengthB && FramesA > 0 && FramesB > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"length {LengthA} vs {LengthB}"));
        return string.Join(" · ", parts);
    }

    private void Add(List<string> parts, string label, BitComparison kind, bool withValues)
    {
        var runs = new List<string>();
        int i = 0;
        while (i < Bits.Length)
        {
            if (Bits[i] != kind)
            {
                i++;
                continue;
            }

            int start = i;
            while (i + 1 < Bits.Length && Bits[i + 1] == kind && (i + 1) / 8 == start / 8) i++;
            string run = start == i ? Name(start) : $"{Name(start)}–{Name(i)}";
            if (withValues)
            {
                run += $" (A {Field(ValueA, start, i)}, B {Field(ValueB, start, i)})";
            }

            runs.Add(run);
            i++;
        }

        if (runs.Count > 0) parts.Add($"{label}: {string.Join(", ", runs)}");
    }

    /// <summary>"2.5": byte 2, bit 5.</summary>
    public static string Name(int bit) => string.Create(CultureInfo.InvariantCulture, $"{bit / 8}.{bit % 8}");

    /// <summary>The bits <paramref name="low"/> to <paramref name="high"/> of one byte, most significant first: "0110".</summary>
    private static string Field(byte[] data, int low, int high)
    {
        var sb = new StringBuilder();
        for (int b = high; b >= low; b--) sb.Append(((data[b / 8] >> (b % 8)) & 1) != 0 ? '1' : '0');
        return sb.ToString();
    }
}

/// <summary>
/// Compares two recordings identifier by identifier: which identifiers occur in one only, and which payload bits
/// change in one recording but not the other, or hold different constant values. Record the bus once without
/// and once with an action (a button pressed, a door opened) and the bits that carry it stand out.
/// </summary>
public static class LogComparison
{
    /// <summary>Cycle times that differ by more than this share count as different.</summary>
    public const double CycleTolerance = 0.25;

    public static IReadOnlyList<IdDifference> Compare(IEnumerable<CanFrame> a, IEnumerable<CanFrame> b, bool ignoreChannel = false, CancellationToken cancellationToken = default)
    {
        Dictionary<FrameIdKey, Accumulator> left = Collect(a, ignoreChannel, cancellationToken);
        Dictionary<FrameIdKey, Accumulator> right = Collect(b, ignoreChannel, cancellationToken);
        var result = new List<IdDifference>();
        foreach (FrameIdKey key in left.Keys.Union(right.Keys).OrderBy(k => k, Comparer<FrameIdKey>.Create(FrameIdKey.Compare)))
        {
            left.TryGetValue(key, out Accumulator? x);
            right.TryGetValue(key, out Accumulator? y);
            result.Add(Difference(key, x, y));
        }

        return result;
    }

    private static IdDifference Difference(FrameIdKey key, Accumulator? a, Accumulator? b)
    {
        int length = Math.Max(a?.MaxLength ?? 0, b?.MaxLength ?? 0);
        var bits = new BitComparison[length * 8];
        byte[] valueA = new byte[length];
        byte[] valueB = new byte[length];
        a?.And.AsSpan(0, Math.Min(length, a.MinLength)).CopyTo(valueA);
        b?.And.AsSpan(0, Math.Min(length, b.MinLength)).CopyTo(valueB);
        for (int bit = 0; bit < bits.Length; bit++)
        {
            int at = bit / 8;
            int mask = 1 << (bit % 8);
            if (a is null || b is null || at >= a.MinLength || at >= b.MinLength)
            {
                bits[bit] = BitComparison.Absent;
                continue;
            }

            bool changesA = ((a.Or[at] & ~a.And[at]) & mask) != 0;
            bool changesB = ((b.Or[at] & ~b.And[at]) & mask) != 0;
            bits[bit] = (changesA, changesB) switch
            {
                (true, true) => BitComparison.ChangesInBoth,
                (true, false) => BitComparison.ChangesOnlyInA,
                (false, true) => BitComparison.ChangesOnlyInB,
                _ => (a.And[at] & mask) == (b.And[at] & mask) ? BitComparison.ConstantSame : BitComparison.ConstantDifferent,
            };
        }

        double? cycleA = a?.CycleMs;
        double? cycleB = b?.CycleMs;
        IdComparison outcome;
        if (b is null) outcome = IdComparison.OnlyInA;
        else if (a is null) outcome = IdComparison.OnlyInB;
        else if (bits.Any(x => x is BitComparison.ConstantDifferent or BitComparison.ChangesOnlyInA or BitComparison.ChangesOnlyInB)) outcome = IdComparison.BitsDiffer;
        else if (a.MaxLength != b.MaxLength || a.MinLength != b.MinLength || CyclesDiffer(cycleA, cycleB)) outcome = IdComparison.TimingOrLengthDiffers;
        else outcome = IdComparison.Same;

        return new IdDifference(key, a?.Frames ?? 0, b?.Frames ?? 0, cycleA, cycleB, a?.MaxLength ?? 0, b?.MaxLength ?? 0, outcome, bits, valueA, valueB);
    }

    private static bool CyclesDiffer(double? a, double? b) => (a, b) switch
    {
        (double x, double y) => Math.Abs(x - y) > CycleTolerance * Math.Max(x, y),
        (null, null) => false,
        _ => true,
    };

    private static Dictionary<FrameIdKey, Accumulator> Collect(IEnumerable<CanFrame> frames, bool ignoreChannel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var map = new Dictionary<FrameIdKey, Accumulator>();
        foreach (CanFrame f in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (f.IsError || f.IsRemote) continue;
            FrameIdKey key = FrameIdKey.Of(f);
            if (ignoreChannel) key = key with { Channel = 0 };
            if (!map.TryGetValue(key, out Accumulator? acc))
            {
                acc = new Accumulator();
                map.Add(key, acc);
            }

            acc.Add(f);
        }

        return map;
    }

    /// <summary>Per identifier: the AND and OR of every payload, so a bit changes when OR and AND differ.</summary>
    private sealed class Accumulator
    {
        public byte[] And { get; } = new byte[BitActivity.MaxBytes];

        public byte[] Or { get; } = new byte[BitActivity.MaxBytes];

        public long Frames { get; private set; }

        public int MinLength { get; private set; } = int.MaxValue;

        public int MaxLength { get; private set; }

        public long FirstNs { get; private set; }

        public long LastNs { get; private set; }

        public double? CycleMs => Frames > 1 && LastNs > FirstNs ? (LastNs - FirstNs) / 1e6 / (Frames - 1) : null;

        public void Add(CanFrame f)
        {
            ReadOnlySpan<byte> data = f.Data.Span;
            if (data.Length > BitActivity.MaxBytes) data = data[..BitActivity.MaxBytes];
            if (Frames == 0)
            {
                data.CopyTo(And);
                data.CopyTo(Or);
                FirstNs = f.TimestampNs;
            }
            else
            {
                for (int i = 0; i < data.Length; i++)
                {
                    And[i] &= data[i];
                    Or[i] |= data[i];
                }
            }

            // Bytes past a shorter payload are absent there; MinLength keeps them out of the comparison.
            MinLength = Math.Min(MinLength, data.Length);
            if (data.Length > MaxLength)
            {
                // Bytes a longer payload adds are seen for the first time here.
                for (int i = MaxLength; i < data.Length; i++)
                {
                    if (Frames > 0)
                    {
                        And[i] = data[i];
                        Or[i] = data[i];
                    }
                }

                MaxLength = data.Length;
            }

            Frames++;
            FirstNs = Math.Min(FirstNs, f.TimestampNs);
            LastNs = Math.Max(LastNs, f.TimestampNs);
        }
    }
}
