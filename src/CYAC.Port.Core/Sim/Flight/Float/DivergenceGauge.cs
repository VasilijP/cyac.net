using System.Globalization;
using System.Text;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>The DUAL fields the gauge compares.</summary>
public enum GaugeField
{
    /// <summary>World X, ft.</summary>
    X,

    /// <summary>World Y (altitude), ft.</summary>
    Y,

    /// <summary>World Z, ft.</summary>
    Z,

    /// <summary>Roll, degrees (wrap-aware).</summary>
    Roll,

    /// <summary>Pitch, degrees (wrap-aware).</summary>
    Pitch,

    /// <summary>Heading accumulator, degrees (wrap-aware).</summary>
    Heading,

    /// <summary>Forward body velocity, ft/s.</summary>
    Forward,

    /// <summary>Body-lateral velocity, ft/s.</summary>
    Lateral,

    /// <summary>Body-vertical velocity, ft/s.</summary>
    Vertical,

    /// <summary>Vertical speed, ft/s.</summary>
    VerticalSpeed,

    /// <summary>Wind-drift accumulator, rate units.</summary>
    WindDrift,
}

/// <summary>One field's statistics over a run.</summary>
/// <param name="Field">The field.</param>
/// <param name="Count">Samples.</param>
/// <param name="MeanAbs">Mean |error| / scale.</param>
/// <param name="P95Abs">95th percentile |error| / scale.</param>
/// <param name="MaxAbs">Max |error| / scale.</param>
/// <param name="MaxQuanta">Max |error| in integer quanta (the reproduction gate reads this: ≤ ½).</param>
/// <param name="MeanSigned">Mean signed error / scale (float − integer).</param>
/// <param name="DriftPerSecond">
/// Least-squares slope of the SIGNED error / scale against time since the float state was last seeded,
/// per second — the drift's sign and rate.
/// </param>
public readonly record struct GaugeFieldStats(
    GaugeField Field,
    long Count,
    double MeanAbs,
    double P95Abs,
    double MaxAbs,
    double MaxQuanta,
    double MeanSigned,
    double DriftPerSecond);

/// <summary>
/// The divergence gauge: per step, per DUAL field, <c>d = (float − integer) / scale</c> with
/// scale 1 ft for position, 1° for angles (wrap-aware), 1 ft/s for speeds, 1 unit for the wind accumulator;
/// reports mean / p95 / max of <c>|d|</c> and the drift (linear fit of <c>d</c> against time since seed).
/// </summary>
/// <remarks>
/// The thresholds (p95 position ≤ 25 ft within 60 s of free run, attitude p95 ≤ 2°, no monotone speed
/// drift) are ATTRIBUTION thresholds: a failure is reported and explained, never tuned away.
/// </remarks>
public sealed class DivergenceGauge
{
    /// <summary>Position p95 threshold, ft.</summary>
    public const double PositionP95ThresholdFeet = 25.0;

    /// <summary>Attitude p95 threshold, degrees.</summary>
    public const double AttitudeP95ThresholdDegrees = 2.0;

    /// <summary>The free-run horizon the thresholds are stated for, seconds.</summary>
    public const double FreeRunHorizonSeconds = 60.0;

    private static readonly GaugeField[] Fields = Enum.GetValues<GaugeField>();

    private readonly List<float>[] _abs;
    private readonly double[] _sumAbs;
    private readonly double[] _sumSigned;
    private readonly double[] _max;
    private readonly double[] _maxQuanta;
    private readonly double[] _st;
    private readonly double[] _stt;
    private readonly double[] _sd;
    private readonly double[] _std;
    private readonly int _sampleEvery;
    private readonly StringBuilder? _csv;
    private long _count;

    /// <summary>Creates a gauge.</summary>
    /// <param name="csvSampleEvery">Keep a CSV row every this many samples (0 = no CSV).</param>
    public DivergenceGauge(int csvSampleEvery = 0)
    {
        int n = Fields.Length;
        _abs = new List<float>[n];
        for (int i = 0; i < n; i++)
        {
            _abs[i] = [];
        }

        _sumAbs = new double[n];
        _sumSigned = new double[n];
        _max = new double[n];
        _maxQuanta = new double[n];
        _st = new double[n];
        _stt = new double[n];
        _sd = new double[n];
        _std = new double[n];
        _sampleEvery = csvSampleEvery;
        if (csvSampleEvery > 0)
        {
            _csv = new StringBuilder();
            _csv.Append("step,t_since_seed_s");
            foreach (GaugeField field in Fields)
            {
                _csv.Append(',').Append(field);
            }

            _csv.Append('\n');
        }
    }

    /// <summary>Samples recorded.</summary>
    public long Count => _count;

    /// <summary>The scale a field's error is divided by.</summary>
    /// <param name="field">The field.</param>
    public static double Scale(GaugeField field) => 1.0;

    /// <summary>One integer quantum of a field, in its float unit.</summary>
    /// <param name="field">The field.</param>
    public static double QuantumOf(GaugeField field) =>
        field == GaugeField.WindDrift ? 1.0 : FlightStateTransform.Quantum;

    /// <summary>The signed error <c>float − integer</c> of one field, in the float unit; angles wrap-aware.</summary>
    /// <param name="field">The field.</param>
    /// <param name="f">The float state.</param>
    /// <param name="i">The integer state.</param>
    public static double Error(GaugeField field, FloatFlightState f, IntegerDualState i)
    {
        ArgumentNullException.ThrowIfNull(f);
        return Error(field, f, FlightStateTransform.ToFloat(i));
    }

    private static double Error(GaugeField field, FloatFlightState f, FloatFlightState reference)
    {
        return field switch
        {
            GaugeField.X => f.XFeet - reference.XFeet,
            GaugeField.Y => f.YFeet - reference.YFeet,
            GaugeField.Z => f.ZFeet - reference.ZFeet,
            GaugeField.Roll => WrapDegrees(f.RollDegrees - reference.RollDegrees),
            GaugeField.Pitch => WrapDegrees(f.PitchDegrees - reference.PitchDegrees),
            GaugeField.Heading => WrapDegrees(f.HeadingDegrees - reference.HeadingDegrees),
            GaugeField.Forward => f.ForwardVelocityFps - reference.ForwardVelocityFps,
            GaugeField.Lateral => f.LateralVelocityFps - reference.LateralVelocityFps,
            GaugeField.Vertical => f.VerticalVelocityFps - reference.VerticalVelocityFps,
            GaugeField.VerticalSpeed => f.VerticalSpeedFps - reference.VerticalSpeedFps,
            GaugeField.WindDrift => f.WindDrift - reference.WindDrift,
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
    }

    /// <summary>A degree difference folded into <c>(−180, 180]</c>.</summary>
    /// <param name="degrees">The raw difference.</param>
    public static double WrapDegrees(double degrees)
    {
        double r = degrees % 360.0;
        if (r > 180.0)
        {
            r -= 360.0;
        }
        else if (r <= -180.0)
        {
            r += 360.0;
        }

        return r;
    }

    /// <summary>Records one step.</summary>
    /// <param name="step">The step number (CSV only).</param>
    /// <param name="secondsSinceSeed">Time since the float state was last seeded from the integer.</param>
    /// <param name="f">The float state.</param>
    /// <param name="i">The integer state it is compared against.</param>
    public void Record(long step, double secondsSinceSeed, FloatFlightState f, IntegerDualState i)
    {
        ArgumentNullException.ThrowIfNull(f);
        bool row = _csv is not null && _count % _sampleEvery == 0;
        if (row)
        {
            _csv!.Append(step.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(secondsSinceSeed.ToString("0.###", CultureInfo.InvariantCulture));
        }

        FloatFlightState reference = FlightStateTransform.ToFloat(i);
        for (int k = 0; k < Fields.Length; k++)
        {
            double e = Error(Fields[k], f, reference);
            double d = e / Scale(Fields[k]);
            double a = Math.Abs(d);
            _abs[k].Add((float)a);
            _sumAbs[k] += a;
            _sumSigned[k] += d;
            _max[k] = Math.Max(_max[k], a);
            _maxQuanta[k] = Math.Max(_maxQuanta[k], Math.Abs(e) / QuantumOf(Fields[k]));
            _st[k] += secondsSinceSeed;
            _stt[k] += secondsSinceSeed * secondsSinceSeed;
            _sd[k] += d;
            _std[k] += secondsSinceSeed * d;
            if (row)
            {
                _csv!.Append(',').Append(d.ToString("G6", CultureInfo.InvariantCulture));
            }
        }

        if (row)
        {
            _csv!.Append('\n');
        }

        _count++;
    }

    /// <summary>The statistics of one field.</summary>
    /// <param name="field">The field.</param>
    public GaugeFieldStats Stats(GaugeField field)
    {
        int k = (int)field;
        if (_count == 0)
        {
            return new GaugeFieldStats(field, 0, 0, 0, 0, 0, 0, 0);
        }

        List<float> values = _abs[k];
        float[] sorted = [.. values];
        Array.Sort(sorted);
        double p95 = sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(0.95 * (sorted.Length - 1)))];
        double n = _count;
        double denominator = (n * _stt[k]) - (_st[k] * _st[k]);
        double slope = denominator == 0 ? 0 : ((n * _std[k]) - (_st[k] * _sd[k])) / denominator;
        return new GaugeFieldStats(
            field, _count, _sumAbs[k] / n, p95, _max[k], _maxQuanta[k], _sumSigned[k] / n, slope);
    }

    /// <summary>Every field's statistics.</summary>
    public IReadOnlyList<GaugeFieldStats> AllStats() => [.. Fields.Select(Stats)];

    /// <summary>The largest error in quanta over every field — the reproduction gate's number.</summary>
    public double MaxQuanta => Fields.Max(f => _maxQuanta[(int)f]);

    /// <summary>The decimated per-step CSV (header + rows), or empty when none was kept.</summary>
    public string Csv => _csv?.ToString() ?? string.Empty;
}
