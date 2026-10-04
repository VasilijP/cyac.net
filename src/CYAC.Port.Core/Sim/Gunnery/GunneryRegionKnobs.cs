using System.Globalization;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the hit-region knobs: per subsystem a FACTOR scale (× the region factor of
/// <c>hit_regions.json</c>) and a THRESHOLD scale (× every stage of its ladder, and × the AI law's thresholds for
/// that subsystem), in the QUANTIZED form a recording carries (‰).  1000 everywhere = the file's own law.
/// </summary>
/// <remarks>
/// A recording states them as the session header's <c>gunneryRegions</c> (14 ‰ values, factors then thresholds, in
/// <see cref="HitSubsystem"/> order) and a mid-sortie change as <c>ControlKind.GunneryRegion</c> events whose value is
/// <see cref="Encode"/>'s <c>index &lt;&lt; 24 | permille</c>.
/// </remarks>
public sealed record GunneryRegionKnobs
{
    /// <summary>How many values there are: a factor and a threshold scale per subsystem.</summary>
    public const int ValueCount = 2 * HitRegionTable.SubsystemCount;

    /// <summary>The largest ‰ a knob may carry (×16 000).</summary>
    public const int MaxPermille = (1 << 24) - 1;

    private readonly int[] _values;

    private GunneryRegionKnobs(int[] values) => _values = values;

    /// <summary>The file's own law: every scale 1.0.</summary>
    public static GunneryRegionKnobs Default { get; } = new(Enumerable.Repeat(1000, ValueCount).ToArray());

    /// <summary>The 14 ‰ values, factors then thresholds.</summary>
    public IReadOnlyList<int> Values => _values;

    /// <summary>A subsystem's factor scale.</summary>
    /// <param name="subsystem">The subsystem.</param>
    public double FactorScale(HitSubsystem subsystem) => _values[(int)subsystem] / 1000.0;

    /// <summary>A subsystem's threshold scale.</summary>
    /// <param name="subsystem">The subsystem.</param>
    public double ThresholdScale(HitSubsystem subsystem) => _values[HitRegionTable.SubsystemCount + (int)subsystem] / 1000.0;

    /// <summary>Whether every value is 1000.</summary>
    public bool IsDefault => _values.All(v => v == 1000);

    /// <summary>Builds the knobs from 14 ‰ values (clamped to <c>[0, MaxPermille]</c>).</summary>
    /// <param name="values">Factors then thresholds, in <see cref="HitSubsystem"/> order.</param>
    public static GunneryRegionKnobs FromValues(IReadOnlyList<int> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != ValueCount)
        {
            throw new ArgumentException($"expected {ValueCount} values, got {values.Count}", nameof(values));
        }

        return new GunneryRegionKnobs(values.Select(v => Math.Clamp(v, 0, MaxPermille)).ToArray());
    }

    /// <summary>The same knobs with one value replaced.</summary>
    /// <param name="index">0..13 (factors 0..6, thresholds 7..13).</param>
    /// <param name="permille">The new ‰.</param>
    public GunneryRegionKnobs With(int index, int permille)
    {
        int[] copy = (int[])_values.Clone();
        copy[index] = Math.Clamp(permille, 0, MaxPermille);
        return new GunneryRegionKnobs(copy);
    }

    /// <summary>The index of a subsystem's factor (<paramref name="threshold"/> false) or threshold scale.</summary>
    /// <param name="subsystem">The subsystem.</param>
    /// <param name="threshold">Which of the two.</param>
    public static int IndexOf(HitSubsystem subsystem, bool threshold) =>
        (threshold ? HitRegionTable.SubsystemCount : 0) + (int)subsystem;

    /// <summary>A control event's value: <c>index &lt;&lt; 24 | permille</c>.</summary>
    /// <param name="index">The value index.</param>
    /// <param name="permille">The ‰.</param>
    public static int Encode(int index, int permille) => (index << 24) | Math.Clamp(permille, 0, MaxPermille);

    /// <summary>Applies a control event's value.</summary>
    /// <param name="encoded">The event value.</param>
    public GunneryRegionKnobs Apply(int encoded)
    {
        int index = (encoded >> 24) & 0xFF;
        return index < ValueCount ? With(index, encoded & MaxPermille) : this;
    }

    /// <summary>
    /// Parses the <c>--gunnery-regions</c> option: a comma list of <c>subsystem.factor=x</c> /
    /// <c>subsystem.threshold=x</c> (x a real scale), applied over <see cref="Default"/>.
    /// </summary>
    /// <param name="text">The option text, or null/empty for the default.</param>
    public static GunneryRegionKnobs ParseOption(string? text)
    {
        GunneryRegionKnobs knobs = Default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return knobs;
        }

        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            string[] key = kv[0].Split('.', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2 || key.Length != 2
                || !double.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double scale)
                || key[1] is not ("factor" or "threshold"))
            {
                throw new FormatException($"--gunnery-regions: \"{part}\" is not subsystem.factor=x or subsystem.threshold=x");
            }

            HitSubsystem subsystem = HitRegionTable.ParseSubsystem(key[0], "--gunnery-regions");
            knobs = knobs.With(IndexOf(subsystem, key[1] == "threshold"), (int)Math.Round(Math.Max(0.0, scale) * 1000.0));
        }

        return knobs;
    }

    /// <inheritdoc/>
    public bool Equals(GunneryRegionKnobs? other) => other is not null && _values.AsSpan().SequenceEqual(other._values);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        HashCode hash = default;
        foreach (int v in _values)
        {
            hash.Add(v);
        }

        return hash.ToHashCode();
    }
}
