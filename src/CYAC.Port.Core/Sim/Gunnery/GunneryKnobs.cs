namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the module's three calibration knobs, in the QUANTIZED form a recording carries: every
/// value the module uses is an integer number of thousandths, so a replay reads back exactly the number the sortie
/// flew with.
/// </summary>
/// <param name="BulletRadiusMilliFeet">The bullet's capsule radius, 1/1000 ft (<c>--bullet-radius</c>; default 0.5 ft).</param>
/// <param name="BulletPowerPermille">The hand on hit power, ‰ (<c>--bullet-power</c>; default 1.0).</param>
/// <param name="ArmourKappaMilli">
/// κ of the armour factor <c>1 − armour/κ</c>, 1/1000 (<c>--armour-kappa</c>; default 16); 0 or less = no armour.
/// </param>
public readonly record struct GunneryKnobs(int BulletRadiusMilliFeet, int BulletPowerPermille, int ArmourKappaMilli)
{
    /// <summary>
    /// The defaults: bullet radius 0.5 ft, bullet power 1.0, armour κ 16.
    /// </summary>
    public static GunneryKnobs Default { get; } = new(500, 1000, 16_000);

    /// <summary>
    /// What a session log WITHOUT the knob fields flew: the first precise law's values, FROZEN.  Early logs carried the
    /// knobs only when the sortie opened precise, and a replay read a missing field as <see cref="Default"/> — so a
    /// default change would have silently re-flown such logs; a missing field now reads as this constant, never as
    /// whatever <see cref="Default"/> is at the time, and every new mission log carries the knobs.
    /// </summary>
    public static GunneryKnobs Unrecorded { get; } = new(500, 1000, 16_000)
    {
        // The two ladder tables of a log without the fields are the first ladder's, FROZEN, never the defaults.
        AiAimSigmaMilliMrad = DifficultyTable.G3eAiAimSigmaMilliMrad,
        AiLeadFractionMilli = DifficultyTable.G3eAiLeadFractionMilli,
    };

    /// <summary>
    /// The AI shooter's aim error σ_AI per difficulty <c>[0xF10E]</c> 0..3 (Easy / Normal / Hard / Expert), in 1/1000
    /// mrad (<c>ai-aim-sigma</c>), added in quadrature to the gun's own σ (the <c>scaled</c> factor <c>f^k</c> on
    /// top).  Default: <see cref="DifficultyTable.DefaultAiAimSigmaMilliMrad"/>.
    /// </summary>
    public DifficultyTable AiAimSigmaMilliMrad { get; init; } = DifficultyTable.DefaultAiAimSigmaMilliMrad;

    /// <summary>
    /// The AI pilot's LEAD FRACTION λ per difficulty, 1/1000 (<c>ai-lead-fraction</c>): under the lead law a solved
    /// round goes along <c>normalize(kernelAim + λ (lead − kernelAim))</c>; 1000 = the full lead (exactly), 0 = the
    /// kernel's own aim (exactly).  Default:
    /// <see cref="DifficultyTable.DefaultAiLeadFractionMilli"/>; λ is the lever that separates the levels.
    /// </summary>
    public DifficultyTable AiLeadFractionMilli { get; init; } = DifficultyTable.DefaultAiLeadFractionMilli;

    /// <summary>The radius, feet.</summary>
    public double BulletRadiusFeet => BulletRadiusMilliFeet / 1000.0;

    /// <summary>The power multiplier.</summary>
    public double BulletPower => BulletPowerPermille / 1000.0;

    /// <summary>κ.</summary>
    public double ArmourKappa => ArmourKappaMilli / 1000.0;

    /// <summary>Quantizes three real values the way a recording will store them.</summary>
    /// <param name="radiusFeet">The radius, feet (clamped ≥ 0).</param>
    /// <param name="power">The power (clamped ≥ 0).</param>
    /// <param name="kappa">κ (any; ≤ 0 disables armour).</param>
    public static GunneryKnobs From(double radiusFeet, double power, double kappa) => new(
        (int)Math.Round(Math.Max(0.0, radiusFeet) * 1000.0),
        (int)Math.Round(Math.Max(0.0, power) * 1000.0),
        (int)Math.Round(kappa * 1000.0));
}

/// <summary>The two gunnery laws (<c>gunnery</c> setting).</summary>
public enum GunneryMode
{
    /// <summary>The original's behaviour, byte-identical: the kernel's tracer on the class box, grey rounds presentation-only.</summary>
    Classic = 0,

    /// <summary>The precise module: every round a bullet, a hit a crossing of the model.</summary>
    Precise = 1,
}

/// <summary>
/// Precise gunnery — what the hit model counts as a surface (the session header's <c>hitModel</c>; a precise log
/// without the field replays as <see cref="PropellersAsSurfaces"/>, its own law).
/// </summary>
public enum HitModelLaw
{
    /// <summary>The first law: every polygon of the densest LOD but the afterburner plume — the propeller discs are surfaces (engine hits).</summary>
    PropellersAsSurfaces = 0,

    /// <summary>The propeller discs are air too (<c>Model.World.PropellerDiscs</c>); a round passes
    /// through.</summary>
    PropellersExcluded = 1,

    /// <summary>
    /// <see cref="PropellersExcluded"/>, plus (1) the hit model is built from the module's OWN fixed conditioning
    /// (<see cref="HitModelConditioning"/>: the shipped records with <c>SheetInflation</c> at
    /// <c>SheetInflationOptions.Default</c>, so wings and tails have their NACA thickness — independent of every
    /// render setting), and (2) the CRITICAL COMPONENT ALONG THE PATH: from the entry crossing to the exit crossing
    /// (or the step's end) every hit region the round's sub-segment passes through is collected and the most critical
    /// by <see cref="HitRegionTable.CriticalityOrder"/> takes the damage; the spark stays at the entry.  No energy
    /// loss, deflection or fragments.  Header word <c>inflated-critical-path</c>.
    /// </summary>
    InflatedCriticalPath = 2,

    /// <summary>
    /// <see cref="InflatedCriticalPath"/>, but the path's EXIT is the LAST crossing of the hit model on the
    /// round's remaining step segment (bounded by the segment's end), not the next one — "exit = the next crossing"
    /// stopped at the inflated tail/wing roots that sit INSIDE the fuselage and under-counted the depth.  Header word
    /// <c>inflated-critical-path-last-exit</c>.
    /// </summary>
    InflatedCriticalPathLastExit = 3,
}

/// <summary>What a hit-model law implies.</summary>
public static class HitModelLaws
{
    /// <summary>The law a new sortie flies.</summary>
    /// <remarks>The last-exit law; <see cref="HitModelLaw.InflatedCriticalPath"/> stays the law of every log that names it.</remarks>
    public const HitModelLaw Current = HitModelLaw.InflatedCriticalPathLastExit;

    /// <summary>Whether the propeller discs are left out of the hit model (<see cref="HitModelLaw.PropellersExcluded"/> and later).</summary>
    /// <param name="law">The law.</param>
    public static bool ExcludesPropellers(this HitModelLaw law) => law != HitModelLaw.PropellersAsSurfaces;

    /// <summary>Whether the hit model is the module's conditioned (inflated) geometry rather than the shipped one.</summary>
    /// <param name="law">The law.</param>
    public static bool UsesConditionedGeometry(this HitModelLaw law) => law >= HitModelLaw.InflatedCriticalPath;

    /// <summary>Whether damage goes to the most critical region along the path inside rather than the entry's.</summary>
    /// <param name="law">The law.</param>
    public static bool UsesCriticalPath(this HitModelLaw law) => law >= HitModelLaw.InflatedCriticalPath;

    /// <summary>Whether a path's exit is the LAST crossing on the remaining segment rather than the next.</summary>
    /// <param name="law">The law.</param>
    public static bool UsesLastExit(this HitModelLaw law) => law >= HitModelLaw.InflatedCriticalPathLastExit;
}

/// <summary>
/// Precise gunnery — how the AI shooter's aim error σ_AI (the knob
/// <see cref="GunneryKnobs.AiAimSigmaMilliMrad"/>) relates to the model size (the session header's <c>aiAim</c>; a
/// log without it replays as <see cref="Unscaled"/>).
/// </summary>
/// <remarks>
/// The AI's σ was set against the game's own 4 × real models; at a smaller size its hits on the player fell far more
/// than the player's hits on the AI (mission 28: 145 → 2 at half size).  Under <see cref="Scaled"/> the AI's angular error
/// is <c>σ_AI × (modelSizeReal / 4)^k</c> = <c>σ_AI × f^k</c> (<c>f</c> = the session's model-scale factor,
/// <c>modelSizeReal = 4 f</c>; <c>k</c> = <c>ai-aim-scale-exponent</c>, default 1): at k = 1 the AI's error shrinks
/// in proportion to the target.  The gun's own dispersion is never scaled (it is the gun's, not the pilot's).
/// </remarks>
public enum AiAimLaw
{
    /// <summary>The first law: σ_AI as the difficulty table says, whatever the model size.</summary>
    Unscaled = 0,

    /// <summary>σ_AI × f^k.</summary>
    Scaled = 1,

    /// <summary>
    /// σ_AI × f^k as <see cref="Scaled"/>, AND the AI's rounds are born along the module's own BALLISTIC LEAD
    /// solution toward its engagement's target (<see cref="LeadSolver"/>: muzzle velocity + shooter velocity,
    /// gravity, ISA drag, two corrections) instead of along the kernel's straight-shot aim; the kernel's per-shot
    /// spray walk (<c>image@0x0829D..0x082C1</c>) is kept as a yaw offset on top; the kernel aim stays the fallback
    /// (no target, no solution).
    /// </summary>
    Lead = 2,
}

/// <summary>The AI-aim law's header words.</summary>
public static class AiAimLaws
{
    /// <summary>The header word of <see cref="AiAimLaw.Scaled"/>.</summary>
    public const string ScaledWord = "scaled";

    /// <summary>The header word of <see cref="AiAimLaw.Unscaled"/>.</summary>
    public const string UnscaledWord = "unscaled";

    /// <summary>The header word of <see cref="AiAimLaw.Lead"/>.</summary>
    public const string LeadWord = "lead";

    /// <summary>The law a new sortie flies.  The ballistic lead.</summary>
    public const AiAimLaw Current = AiAimLaw.Lead;

    /// <summary>The default exponent k, ‰ (1.0).</summary>
    public const int DefaultExponentPermille = 1000;

    /// <summary>The header word of a law.</summary>
    /// <param name="law">The law.</param>
    public static string Word(AiAimLaw law) => law switch
    {
        AiAimLaw.Lead => LeadWord,
        AiAimLaw.Scaled => ScaledWord,
        _ => UnscaledWord,
    };

    /// <summary>The law a header word names; absent or unknown = <see cref="AiAimLaw.Unscaled"/>.</summary>
    /// <param name="word">The word.</param>
    public static AiAimLaw Of(string? word) =>
        string.Equals(word, LeadWord, StringComparison.Ordinal) ? AiAimLaw.Lead
        : string.Equals(word, ScaledWord, StringComparison.Ordinal) ? AiAimLaw.Scaled
        : AiAimLaw.Unscaled;

    /// <summary>Whether the law scales σ_AI with the model size (<see cref="AiAimLaw.Scaled"/> and later).</summary>
    /// <param name="law">The law.</param>
    public static bool ScalesSigma(this AiAimLaw law) => law >= AiAimLaw.Scaled;

    /// <summary>Whether the AI's rounds are born along the module's ballistic lead
    /// (<see cref="AiAimLaw.Lead"/>).</summary>
    /// <param name="law">The law.</param>
    public static bool Leads(this AiAimLaw law) => law >= AiAimLaw.Lead;

    /// <summary>
    /// The factor on σ_AI: 1 under <see cref="AiAimLaw.Unscaled"/> or at the shipped size; <c>f^k</c> otherwise
    /// (no transcendental at k = 1).
    /// </summary>
    /// <param name="law">The law.</param>
    /// <param name="modelScalePermille">The session's model-scale factor, ‰ (1000 = the game's 4 × real).</param>
    /// <param name="exponentPermille">k, ‰.</param>
    public static double Factor(AiAimLaw law, int modelScalePermille, int exponentPermille)
    {
        if (!law.ScalesSigma() || modelScalePermille == Model.World.ModelScale.DefaultPermille || exponentPermille == 0)
        {
            return 1.0;
        }

        double f = modelScalePermille / 1000.0;
        return exponentPermille == 1000 ? f : Math.Pow(f, exponentPermille / 1000.0);
    }
}

/// <summary>
/// Precise gunnery — one integer per difficulty word <c>[0xF10E]</c> 0..3 (the front end's Easy / Normal / Hard /
/// Expert), in the quantized (1/1000) form a recording carries.  Two of them are knobs of the AI's lead law: the aim
/// error σ_AI (<see cref="GunneryKnobs.AiAimSigmaMilliMrad"/>) and the lead fraction λ
/// (<see cref="GunneryKnobs.AiLeadFractionMilli"/>).
/// </summary>
/// <param name="Easy">Difficulty 0.</param>
/// <param name="Normal">Difficulty 1.</param>
/// <param name="Hard">Difficulty 2.</param>
/// <param name="Expert">Difficulty 3.</param>
public readonly record struct DifficultyTable(int Easy, int Normal, int Hard, int Expert)
{
    /// <summary>The number of levels.</summary>
    public const int LevelCount = 4;

    /// <summary>The upper clamp of σ_AI, mrad (<c>ai-aim-sigma</c>).</summary>
    public const double MaxAiAimSigmaMrad = 100.0;

    /// <summary>The upper clamp of λ (<c>ai-lead-fraction</c>).</summary>
    public const double MaxAiLeadFraction = 1.0;

    /// <summary>The levels' names, as the front end spells them.</summary>
    public static readonly IReadOnlyList<string> LevelNames = ["Easy", "Normal", "Hard", "Expert"];

    /// <summary>
    /// The first σ_AI table, FROZEN: 4 / 3 / 2 / 1 mrad — the law of every log whose header carries no
    /// <c>aiAimSigmaMilliMrad</c> (never whatever the default is at the time).
    /// </summary>
    public static DifficultyTable G3eAiAimSigmaMilliMrad { get; } = new(4_000, 3_000, 2_000, 1_000);

    /// <summary>The first lead fraction, FROZEN: the full lead (1.0) at every level — the law of every log
    /// without the field.</summary>
    public static DifficultyTable G3eAiLeadFractionMilli { get; } = new(1_000, 1_000, 1_000, 1_000);

    /// <summary>
    /// The DEFAULT σ_AI table of a new sortie: 8 / 4 / 3 / 2 mrad.  Measured over 7 missions × 300 s (2.5× real,
    /// invincible player), σ_AI alone does not separate the levels below ~12 mrad
    /// (prediction error dominates) — σ is kept as a mild second lever, the lead fraction
    /// <see cref="DefaultAiLeadFractionMilli"/> does the separating.  Both are live settings (rows "AI aim").
    /// </summary>
    public static DifficultyTable DefaultAiAimSigmaMilliMrad { get; } = new(8_000, 4_000, 3_000, 2_000);

    /// <summary>
    /// The DEFAULT lead fraction λ of a new sortie: 0.4 / 0.65 / 0.85 / 1.0.  Measured AI hit rates on the
    /// player (full samples, at each real difficulty word): Easy 5 %, Normal 12 %, Hard ~21 % (λ 0.8 → 17 %, 0.9 → 25
    /// %), Expert 29 % (33 % at the full lead); each level below is roughly half the one
    /// above.  Pursue-bot survival medians 103 / 85 / ~60 / 55 s.
    /// </summary>
    public static DifficultyTable DefaultAiLeadFractionMilli { get; } = new(400, 650, 850, 1_000);

    /// <summary>The value at a level (clamped to 0..3).</summary>
    /// <param name="level">The difficulty word.</param>
    public int this[int level] => Math.Clamp(level, 0, LevelCount - 1) switch
    {
        0 => Easy,
        1 => Normal,
        2 => Hard,
        _ => Expert,
    };

    /// <summary>The table with one level replaced.</summary>
    /// <param name="level">The level 0..3 (clamped).</param>
    /// <param name="value">The value.</param>
    public DifficultyTable With(int level, int value) => Math.Clamp(level, 0, LevelCount - 1) switch
    {
        0 => this with { Easy = value },
        1 => this with { Normal = value },
        2 => this with { Hard = value },
        _ => this with { Expert = value },
    };

    /// <summary>The four values, Easy first (the header's array).</summary>
    public int[] ToArray() => [Easy, Normal, Hard, Expert];

    /// <summary>A table from the header's array; null (or not four values) = <paramref name="absent"/>.</summary>
    /// <param name="values">The array, or null.</param>
    /// <param name="absent">The law of a log without it.</param>
    public static DifficultyTable FromArray(IReadOnlyList<int>? values, DifficultyTable absent) =>
        values is { Count: LevelCount } v ? new DifficultyTable(v[0], v[1], v[2], v[3]) : absent;

    /// <summary>Quantizes one real value (clamped to 0..<paramref name="maximum"/>) to 1/1000.</summary>
    /// <param name="value">The value.</param>
    /// <param name="maximum">The clamp.</param>
    public static int Quantize(double value, double maximum) =>
        (int)Math.Round(Math.Clamp(double.IsNaN(value) ? 0.0 : value, 0.0, maximum) * 1000.0);

    /// <summary>A table from four real values (each clamped to 0..<paramref name="maximum"/>, quantized to 1/1000).</summary>
    /// <param name="easy">Level 0.</param>
    /// <param name="normal">Level 1.</param>
    /// <param name="hard">Level 2.</param>
    /// <param name="expert">Level 3.</param>
    /// <param name="maximum">The clamp.</param>
    public static DifficultyTable From(double easy, double normal, double hard, double expert, double maximum) =>
        new(Quantize(easy, maximum), Quantize(normal, maximum), Quantize(hard, maximum), Quantize(expert, maximum));

    /// <summary>
    /// Parses the command line's four comma-separated numbers (e.g. <c>4,3,2,1</c>), each clamped to
    /// 0..<paramref name="maximum"/> and quantized to 1/1000.
    /// </summary>
    /// <param name="text">The option's text.</param>
    /// <param name="maximum">The clamp.</param>
    /// <param name="option">The option's name, for the message.</param>
    /// <exception cref="FormatException">Not exactly four numbers.</exception>
    public static DifficultyTable Parse(string text, double maximum, string option)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != LevelCount)
        {
            throw new FormatException(
                $"--{option}: expected four comma-separated numbers (Easy,Normal,Hard,Expert), got {parts.Length}: \"{text}\"");
        }

        double[] values = new double[LevelCount];
        for (int i = 0; i < LevelCount; i++)
        {
            if (!double.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out values[i]))
            {
                throw new FormatException($"--{option}: \"{parts[i]}\" is not a number");
            }
        }

        return From(values[0], values[1], values[2], values[3], maximum);
    }

    /// <summary>A knob-change event's value: <c>level &lt;&lt; 24 | value</c> (value clamped to 0..2^24 − 1).</summary>
    /// <param name="level">The level 0..3.</param>
    /// <param name="value">The value.</param>
    public static int Encode(int level, int value) => (Math.Clamp(level, 0, LevelCount - 1) << 24) | Math.Clamp(value, 0, 0xFF_FFFF);

    /// <summary>The table with one encoded event applied (<see cref="Encode"/>).</summary>
    /// <param name="encoded">The event's value.</param>
    public DifficultyTable Apply(int encoded) => With(encoded >> 24, encoded & 0xFF_FFFF);

    /// <summary>The four values as text (<c>4,3,2,1</c>, in the unit).</summary>
    public override string ToString() => string.Join(",", ToArray().Select(v => (v / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
}
