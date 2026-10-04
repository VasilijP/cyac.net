namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the <c>Gunnery</c> random stream: the module's ONE die (the randomness of gunnery is the
/// SCATTER of the rounds and nothing else), plus the smoke variant the module's own smoke latch picks.
/// </summary>
/// <remarks>
/// <para>
/// A new consumer gets its OWN stream so it never moves another's sequence.  The generator is the catalog's
/// presentation generator, xoshiro256** (<see cref="Xoshiro256StarStar"/>), seeded by the catalog's own law
/// <c>splitmix64(sessionSeed ^ fnv1a64("Gunnery"))</c> (<see cref="RandomStreams.SeedFor"/>).  It is deliberately NOT
/// a value of <see cref="RandomStreamId"/>: that enum's order is the checkpoint snapshot's stream list and
/// <see cref="RandomStreams.Restore"/> refuses a snapshot with a different count, so adding one would invalidate
/// every det_v1 log recorded so far.  The stream is decision-side (it moves hits) and is never
/// <see cref="RandomStreamPolicy.Free"/>.
/// </para>
/// <para>
/// Gaussian draws are Box–Muller pairs (both halves used, in order).  <c>Math.Log</c>/<c>Math.Cos</c> are the
/// platform library's, so a precise sortie is exact per platform (the same rule as the float kernel's <c>free-float</c> physics).
/// </para>
/// </remarks>
public sealed class GunneryRandom
{
    /// <summary>The stream's canonical name.</summary>
    public const string StreamName = "Gunnery";

    private Xoshiro256StarStar _generator;
    private double _spare;
    private bool _hasSpare;

    /// <summary>Seeds the stream from the session's master seed.</summary>
    /// <param name="masterSeed">The session seed (<c>FlightSession.SessionSeed</c>).</param>
    public GunneryRandom(ulong masterSeed)
    {
        _generator = Xoshiro256StarStar.FromSeed(SeedFor(masterSeed));
    }

    /// <summary>The stream's 64-bit seed for a master seed — the catalog's law.</summary>
    /// <param name="masterSeed">The master seed.</param>
    public static ulong SeedFor(ulong masterSeed) => SplitMix64.Mix(masterSeed ^ Fnv1a64.Hash(StreamName));

    /// <summary>How many 64-bit draws have been made.</summary>
    public ulong DrawCount => _generator.DrawCount;

    /// <summary>The generator state (for the checkpoint hash).</summary>
    public (ulong S0, ulong S1, ulong S2, ulong S3) State => _generator.State;

    /// <summary>A uniform double in <c>[0, 1)</c>.</summary>
    public double NextDouble() => _generator.NextDouble();

    /// <summary>A uniform byte.</summary>
    public byte NextByte() => (byte)(_generator.NextUInt64() >> 56);

    /// <summary>A standard normal deviate.</summary>
    public double NextGaussian()
    {
        if (_hasSpare)
        {
            _hasSpare = false;
            return _spare;
        }

        double u1 = 1.0 - _generator.NextDouble();      // (0, 1]
        double u2 = _generator.NextDouble();
        double radius = Math.Sqrt(-2.0 * Math.Log(u1));
        double angle = 2.0 * Math.PI * u2;
        _spare = radius * Math.Sin(angle);
        _hasSpare = true;
        return radius * Math.Cos(angle);
    }

    /// <summary>Whether a spare Box–Muller half is pending (part of the state).</summary>
    internal bool HasSpare => _hasSpare;

    /// <summary>The pending spare half.</summary>
    internal double Spare => _spare;
}
