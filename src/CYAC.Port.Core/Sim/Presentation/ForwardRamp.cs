namespace CYAC.Port.Core.Sim.Presentation;

/// <summary>
/// THE FORWARD RAMP: how a presented pose moves through the interior of a 51.2 Hz simulation step, for the player's
/// float sample and for every pool object and grey round (parent rulings).
/// </summary>
/// <remarks>
/// <para>
/// <b>The law.</b>  At step boundary <c>k</c> the presenter knows the boundary value <c>B</c>, the increment
/// <c>Δ₀</c> the step is ramped along, and the previous ramp's increment <c>Δ₋₁</c>; the trend is
/// <c>τ = Δ₀ − Δ₋₁</c>.  With <c>f</c> the fraction of the step the presenter's remainder reaches,
/// <c>p(f) = B + f·Δ₀ + τ·(f² − f)/2</c> for <c>0 ≤ f ≤ 1</c>, continued past the step at the end slope
/// (<c>p(f) = B + f·Δ₀ + τ·(f − 1)/2</c>, up to <see cref="MaxStepsAhead"/> steps under time compression).  The slope
/// runs from <c>Δ₀ − τ/2 = (Δ₋₁ + Δ₀)/2</c> to <c>Δ₀ + τ/2</c>: the step's own increment is taken as its MID-step
/// rate, so a steadily changing rate is continuous across the boundary.
/// </para>
/// <para>
/// <b>Invariants.</b>  <c>p(0) = B</c> (the boundary is the simulation's own value, byte for byte); <c>p(1) = B + Δ₀</c>,
/// the frozen ramp's endpoint, so the position gap at the next boundary is exactly the frozen ramp's; forward only —
/// nothing here looks at a boundary not yet computed (memory <c>feedback-presentation-extrapolate-not-interpolate</c>).
/// <c>τ = 0</c> reduces it to the F2 frozen-increment ramp (the <c>motion-ramp frozen</c> row).
/// </para>
/// <para>
/// <b>The clamp</b> (parent ruling 1): when <c>Δ₀</c> and <c>Δ₋₁</c> have the same sign the trend is clamped to
/// <c>|τ| ≤ 2·|Δ₀|</c>, which keeps both end slopes <c>Δ₀ ± τ/2</c> on <c>Δ₀</c>'s side of zero: the path never reverses
/// direction inside a step that the simulation moves one way.  Opposite signs (a genuine reversal) are not clamped.
/// </para>
/// </remarks>
public static class ForwardRamp
{
    /// <summary>
    /// The upper bound on the steps ahead a frame may ask for: one step at 1× time compression is <c>[0, 1)</c>;
    /// MEGA compression runs four steps per step-time, so a frame may legitimately ask for up to four.
    /// (Moved here from the retired Q16 B6 <c>MotionExtrapolator.MaxStepsAhead</c>.)
    /// </summary>
    public const double MaxStepsAhead = 4.0;

    /// <summary>The clamped trend <c>τ = Δ₀ − Δ₋₁</c> (see the class remarks).</summary>
    /// <param name="increment">This step's increment <c>Δ₀</c>.</param>
    /// <param name="previous">The previous ramp's increment <c>Δ₋₁</c>, in the same units per step.</param>
    /// <returns>The trend per step.</returns>
    public static double Trend(double increment, double previous)
    {
        double tau = increment - previous;
        if (increment * previous > 0.0)
        {
            double cap = 2.0 * Math.Abs(increment);
            tau = Math.Clamp(tau, -cap, cap);
        }

        return tau;
    }

    /// <summary>The ramp's offset from the boundary, <c>p(f) − B</c>.</summary>
    /// <param name="increment">This step's increment <c>Δ₀</c>.</param>
    /// <param name="trend">The clamped trend <c>τ</c> (<see cref="Trend"/>); 0 is the frozen ramp.</param>
    /// <param name="fraction">The fraction of the step, <c>f ≥ 0</c> (past 1 the end slope continues).</param>
    /// <returns>The offset.</returns>
    public static double Offset(double increment, double trend, double fraction) =>
        (fraction * increment) + Curvature(trend, fraction);

    /// <summary>
    /// The trend's share of <see cref="Offset"/>: <c>τ·(f² − f)/2</c> inside the step, <c>τ·(f − 1)/2</c> past it —
    /// zero at both ends of the step.  Added on top of a sample that already advances by <c>f·Δ₀</c> (the
    /// <c>free-float</c> engine's continuous sample).
    /// </summary>
    /// <param name="trend">The clamped trend.</param>
    /// <param name="fraction">The fraction of the step.</param>
    /// <returns>The curvature term.</returns>
    public static double Curvature(double trend, double fraction) =>
        fraction <= 1.0
            ? trend * ((fraction * fraction) - fraction) / 2.0
            : trend * (fraction - 1.0) / 2.0;

    /// <summary>
    /// The signed shorter-arc difference <c>a − b</c> in degrees, in <c>[−180, 180)</c>.  (Moved here from the retired
    /// Q16 B6 <c>MotionExtrapolator.ShortestArc</c>.)
    /// </summary>
    /// <param name="a">One angle.</param>
    /// <param name="b">The other.</param>
    /// <returns>The difference.</returns>
    public static double ShortestArc(double a, double b) => ((((a - b) % 360.0) + 540.0) % 360.0) - 180.0;

    /// <summary>
    /// Wraps a ramped angle into the convention its source used: <c>[0, 360)</c> for a non-negative source (headings,
    /// the pool's unsigned BAM angles), <c>[−180, 180)</c> otherwise (signed pitch and roll).
    /// </summary>
    /// <param name="value">The ramped angle, degrees.</param>
    /// <param name="source">The boundary angle it was ramped from.</param>
    /// <returns>The wrapped angle.</returns>
    public static double WrapLike(double value, double source)
    {
        double unsigned = ((value % 360.0) + 360.0) % 360.0;
        return source >= 0.0 && source < 360.0
            ? unsigned
            : unsigned >= 180.0 ? unsigned - 360.0 : unsigned;
    }
}
