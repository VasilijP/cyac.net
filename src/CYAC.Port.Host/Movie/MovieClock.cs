using CYAC.Port.Core.Sim;

namespace CYAC.Port.Host.Movie;

/// <summary>
/// The offline movie's OUTPUT clock: output frame <c>k</c> stands at simulated time <c>t_k = from + (k ·
/// speed) / fps</c>, and that time is a whole number of simulation steps plus a remainder in PIT ticks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never accumulated.</b> <c>t_k</c> is computed from <c>k</c> every time, never by adding a frame
/// period, so two renders whose frames stand at the same real time get the same double: 480 fps at speed
/// 0.25 gives <c>(16j · 0.25) / 480 = 4j / 480</c> and 120 fps at speed 1 gives <c>j / 120</c> — both the
/// correctly rounded quotient of the same rational, hence bit-identical.
/// </para>
/// <para>
/// <b>Units.</b>  One step is <see cref="TickClock.StepTicks"/> = 5 ticks of
/// <see cref="TickClock.TicksPerSecond"/> ≈ 256.1026 Hz (<c>pit_install_256hz @image@0x2D002</c>), so the
/// step rate is ≈ 51.22 Hz — never 51.2.  No wall clock enters this type.
/// </para>
/// </remarks>
public sealed class MovieClock
{
    /// <summary>Creates the clock.</summary>
    /// <param name="fps">Output frames per second (any positive number: 24, 60, 480…).</param>
    /// <param name="speed">Simulated seconds per output second: 1 = real time, 0.25 = 4× slow motion.</param>
    /// <param name="fromSeconds">The simulated time of output frame 0.</param>
    /// <exception cref="ArgumentOutOfRangeException">A non-positive or non-finite rate, or a negative start.</exception>
    public MovieClock(double fps, double speed, double fromSeconds)
    {
        if (!double.IsFinite(fps) || fps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fps), fps, "--fps must be a positive number.");
        }

        if (!double.IsFinite(speed) || speed <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(speed), speed, "--speed must be a positive number.");
        }

        if (!double.IsFinite(fromSeconds) || fromSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fromSeconds), fromSeconds, "--from must be 0 or more seconds.");
        }

        Fps = fps;
        Speed = speed;
        FromSeconds = fromSeconds;
    }

    /// <summary>One simulation step in seconds: <c>StepTicks / TicksPerSecond</c> ≈ 19.52 ms.</summary>
    public static double StepSeconds => TickClock.StepTicks / TickClock.TicksPerSecond;

    /// <summary>Output frames per second.</summary>
    public double Fps { get; }

    /// <summary>Simulated seconds per output second.</summary>
    public double Speed { get; }

    /// <summary>The simulated time of frame 0.</summary>
    public double FromSeconds { get; }

    /// <summary>The simulated seconds one output frame spans: <c>speed / fps</c>.</summary>
    public double FramePeriodSimSeconds => Speed / Fps;

    /// <summary>The simulated time of output frame <paramref name="k"/>, computed afresh (never accumulated).</summary>
    /// <param name="k">The output frame ordinal.</param>
    public double SimSecondsOf(long k) => FromSeconds + ((k * Speed) / Fps);

    /// <summary>How many frames fall in <c>[from, toSeconds]</c> (0 when the range is empty).</summary>
    /// <param name="toSeconds">The last simulated second to render.</param>
    public long FrameCount(double toSeconds)
    {
        if (toSeconds < FromSeconds)
        {
            return 0;
        }

        long count = (long)Math.Floor(((toSeconds - FromSeconds) * Fps / Speed) + 1e-9) + 1;
        while (count > 0 && SimSecondsOf(count - 1) > toSeconds + 1e-12)
        {
            count--;
        }

        return count;
    }

    /// <summary>
    /// Splits a simulated time into whole steps and the remainder: <c>ticks = t · TicksPerSecond</c>,
    /// <c>step = ⌊ticks / StepTicks⌋</c>, <c>remainder = ticks − step · StepTicks</c> ∈ <c>[0, StepTicks)</c>.
    /// </summary>
    /// <param name="simSeconds">The simulated time.</param>
    /// <returns>The step count to have run and the remainder, in PIT ticks.</returns>
    public static (long Step, double RemainderTicks) Position(double simSeconds)
    {
        double ticks = Math.Max(0.0, simSeconds) * TickClock.TicksPerSecond;
        long step = (long)Math.Floor(ticks / TickClock.StepTicks);
        double remainder = ticks - ((double)step * TickClock.StepTicks);
        if (remainder >= TickClock.StepTicks)
        {
            step++;
            remainder -= TickClock.StepTicks;
        }

        return (step, Math.Clamp(remainder, 0.0, Math.BitDecrement((double)TickClock.StepTicks)));
    }

    /// <summary>The simulated time at the START of step <paramref name="step"/> (after that many steps ran).</summary>
    /// <param name="step">The step count.</param>
    public static double SecondsOfStep(long step) => step * StepSeconds;
}
