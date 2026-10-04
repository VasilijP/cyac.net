using CYAC.Port.Core.Data;

namespace CYAC.Port.Core.Model.World;

/// <summary>
/// The <c>model-scale</c> knob: every AIRCRAFT class is drawn AND hit at
/// <c><see cref="MeshModel.WorldScale"/> × factor</c> — about its own origin, so it rolls about its own axis, plus a
/// WORLD-space vertical ground shift that fades out above the ground (<see cref="GroundShift"/>).  A port option, not
/// the original's: the shipped aircraft meshes are ~4× life size against the world's foot (P-51 class box 132 × 152
/// world units against a 32 × 37 ft aeroplane), and one knob shrinks what is seen and what is hit together.
/// </summary>
/// <remarks>
/// <para>
/// Held as an integer per-mille so a session log records it exactly; the factor is <c>permille / 1000.0</c>, and the
/// default 1000 gives exactly 1.0, so <c>x × 1.0 == x</c> and every consumer is byte-inert at the default (they also
/// skip the multiplication outright when the factor is 1).
/// </para>
/// <para>
/// What it scales: the pool aircraft's drawn instances, the player's own aircraft in the external views, the shadows
/// of both, the precise hit model's pose transform (and so the reach pre-reject, the crossing, the path inside and
/// its length), and the precise model's gun muzzle offsets.  What it never scales: positions, speeds, ballistics, the
/// integer kernel's class box (the classic hit law — a shrunken plane in classic still takes box hits), scenery,
/// clouds, effects (explosions, sparks, smoke).  The host's external views follow the factor —
/// <c>ViewCamera.SubjectScale</c>, presentation only.
/// </para>
/// </remarks>
public static class ModelScale
{
    /// <summary>
    /// The neutral factor, ‰: the shipped size (4.0 × real) — every consumer is byte-inert at it, and a log header
    /// without <c>modelScalePermille</c> reads as it.  It is not the size a live sortie opens at — that is
    /// <see cref="DefaultTimesReal"/>, 2.5 × real.
    /// </summary>
    public const int DefaultPermille = 1000;

    /// <summary>The smallest factor the knob takes, ‰ (0.2 — a P-51 at 0.25 is real size).</summary>
    public const int MinPermille = 200;

    /// <summary>The largest factor the knob takes, ‰ (2000 — 8× real size).</summary>
    public const int MaxPermille = 2000;

    /// <summary>
    /// The shipped meshes' size in multiples of the real aeroplane: P-51 class box 132 × 152 world units against a
    /// 32.3 × 37.0 ft aeroplane (4.1), FW-190 4.0–4.3, F-86 3.9; 4.0 is the game's nominal.  The knob is PRESENTED in
    /// multiples of real size (row, option): factor = value / this.
    /// </summary>
    public const double NominalTimesReal = 4.0;

    /// <summary>
    /// The size a sortie opens at when nothing names one (the <c>model-scale</c> row and <c>--model-scale</c>):
    /// <b>2.5 × real</b> (factor 0.625, header 625 ‰).
    /// </summary>
    /// <remarks>
    /// Only the OPENING value differs from the game's: <see cref="NominalTimesReal"/> stays the game's 4.0 (factor 1,
    /// <see cref="DefaultPermille"/>), and a log header without <c>modelScalePermille</c> still reads as 1000 ‰ — the
    /// size every such log flew — so no recorded sortie changes.
    /// </remarks>
    public const double DefaultTimesReal = 2.5;

    /// <summary>The smallest "× real" value the knob takes (factor 0.2).</summary>
    public const double MinTimesReal = 0.8;

    /// <summary>The largest "× real" value the knob takes (factor 2.0).</summary>
    public const double MaxTimesReal = 8.0;

    /// <summary>The per-mille factor of a "× real" value (4.0 = the game's own = 1000), rounded and
    /// clamped.</summary>
    /// <param name="timesReal">The size in multiples of the real aeroplane.</param>
    public static int FromTimesReal(double timesReal) =>
        double.IsFinite(timesReal) ? FromFactor(timesReal / NominalTimesReal) : DefaultPermille;

    /// <summary>The "× real" value of a per-mille factor (1000 → exactly 4.0).</summary>
    /// <param name="permille">The factor, ‰.</param>
    public static double TimesReal(int permille) => permille * NominalTimesReal / 1000.0;

    /// <summary>Clamps a per-mille value into the knob's range.</summary>
    /// <param name="permille">The value.</param>
    public static int Clamp(int permille) => Math.Clamp(permille, MinPermille, MaxPermille);

    /// <summary>The per-mille value of a factor (rounded, clamped).</summary>
    /// <param name="factor">The factor (1 = shipped size).</param>
    public static int FromFactor(double factor) =>
        double.IsFinite(factor) ? Clamp((int)Math.Round(factor * 1000.0)) : DefaultPermille;

    /// <summary>The factor of a per-mille value: exactly 1.0 at the default.</summary>
    /// <param name="permille">The value, ‰.</param>
    public static double Factor(int permille) => permille / 1000.0;

    /// <summary>Class-record offset of the ground clearance word (<see cref="ClassRecord.GroundClearance"/>, <c>+0x2C</c>).</summary>
    public const int GroundClearanceOffset = 0x2C;

    /// <summary>
    /// How far DOWN (along the body's own up axis, world units) a model scaled by <paramref name="factor"/> is moved
    /// so it pivots about its class's GROUND-CONTACT point <c>(0, −clearance, 0)</c> instead of its origin: the
    /// lowest point of the scaled model then stays where the unscaled one's was, so a parked aircraft does not float.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>drop = (1 − factor) × clearance / 256</c>.  The clearance word <c>+0x2C</c> is in the pool position's own
    /// unit (world × 256, the same Q8 as the object's <c>+0x06..+0x11</c> i32s): the original compares it straight
    /// against the object's Y (<c>image@0x0C02D</c>, <c>EngagementFireResolver</c>), adds it to an authored Y to lift
    /// a spawned object onto the ground (<c>image@0x0A151..0x0A15C</c>, <c>ScenarioObjectLoader</c>) and subtracts it
    /// to drop a kill to the ground (<c>image@0x0C3A3..0x0C3B5</c>, <c>CombatSpawnDepart</c>).  It is exactly
    /// <c>−bounds.minY</c> of the class box (23/23, <c>data/exe/classes.json</c>), and that box already carries the
    /// mesh's scale exponent (<c>rawExtent == meshExtent &lt;&lt; (8 + scaleShiftExponent)</c>), so the B-17's ×2 is
    /// already IN the word — it is not multiplied by <see cref="MeshModel.WorldScale"/> again.
    /// </para>
    /// <para>
    /// The model point <c>p</c> is then placed at <c>origin + R·(s·f·p) + R·(0, −drop, 0)</c> — which is
    /// <c>R·(s·f·(p − pivot) + s·pivot)</c> with <c>s·pivot = (0, −clearance/256, 0)</c>.  Exactly 0 at the default
    /// (callers also skip the shift outright when the factor is 1).
    /// </para>
    /// </remarks>
    /// <param name="factor">The model-scale factor.</param>
    /// <param name="groundClearanceQ8">The class record's <c>+0x2C</c> word.</param>
    /// <remarks>Used by <see cref="ModelScaleLaw.BodyPivot"/> only (older session logs).</remarks>
    public static double PivotDrop(double factor, int groundClearanceQ8) =>
        factor == 1.0 ? 0.0 : (1.0 - factor) * (groundClearanceQ8 / 256.0);

    /// <summary>
    /// The WORLD-space vertical shift (world units, positive = DOWN) a model scaled by <paramref name="factor"/>
    /// about its own origin is moved by, so a grounded aircraft's wheels stay on the ground while an airborne one
    /// rotates about its own centre: <c>down = (1 − f) × C × g(h)</c>, <c>C = clearance / 256</c>, <c>h = (Y −
    /// clearance) / 256</c> (the object's height above the ground plane Y = 0 minus its clearance: 0 when parked or
    /// rolling), <c>g(h) = clamp(1 − h / (2·C), 0, 1)</c> — full on the ground, fading linearly to 0 two clearances
    /// up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The clearance word <c>+0x2C</c> is in the pool position's Q8 unit (see <see cref="PivotDrop"/> for the three byte
    /// sites), and so is the object's Y — the whole law reads the SIMULATION's own pool Y, never a presented
    /// (extrapolated) one, so the drawn model, the hit pose and the muzzles take one value per object per step.
    /// The shift never rotates with the aircraft (it is world Y), so a model point on the fuselage centre line stays at
    /// the object's position for every attitude when <c>g = 0</c>.  At <c>f &gt; 1</c> it is negative (the model is lifted:
    /// scaled up about its origin its wheels would sink).  A parked object sunk below its clearance (<c>h &lt; 0</c>)
    /// takes the full shift (<c>g</c> clamps to 1).  Exactly 0 at the default and for a zero clearance (shadows).
    /// </para>
    /// <para>
    /// For a LEVEL model whose lowest point is <c>−C</c> at <c>f = 1</c> (every aircraft class: <c>C == −bounds.minY</c>),
    /// on the ground the lowest point at <c>f</c> is <c>Y − f·C − (1 − f)·C = Y − C</c> — unchanged across scales.
    /// </para>
    /// </remarks>
    /// <param name="factor">The model-scale factor.</param>
    /// <param name="groundClearanceQ8">The class record's <c>+0x2C</c> word.</param>
    /// <param name="objectYQ8">The object's pool Y (<c>+0x0A</c> i32, world × 256).</param>
    public static double GroundShift(double factor, int groundClearanceQ8, long objectYQ8)
    {
        if (factor == 1.0 || groundClearanceQ8 <= 0)
        {
            return 0.0;
        }

        double fade = Math.Clamp(1.0 - ((objectYQ8 - groundClearanceQ8) / (2.0 * groundClearanceQ8)), 0.0, 1.0);
        return (1.0 - factor) * (groundClearanceQ8 / 256.0) * fade;
    }

    /// <summary>
    /// The shift of <paramref name="law"/>: the world-space vertical <see cref="GroundShift"/> (positive = down) for
    /// <see cref="ModelScaleLaw.GroundFade"/>; 0 for <see cref="ModelScaleLaw.BodyPivot"/> (whose shift is in the
    /// body frame, <see cref="PivotDrop"/>, applied by the caller).
    /// </summary>
    /// <param name="law">The law.</param>
    /// <param name="factor">The factor.</param>
    /// <param name="groundClearanceQ8">The class record's <c>+0x2C</c> word.</param>
    /// <param name="objectYQ8">The object's pool Y, Q8.</param>
    public static double WorldDown(ModelScaleLaw law, double factor, int groundClearanceQ8, long objectYQ8) =>
        law == ModelScaleLaw.GroundFade ? GroundShift(factor, groundClearanceQ8, objectYQ8) : 0.0;

    /// <summary>The session-header word of a law (<c>modelScaleLaw</c>); null for <see cref="ModelScaleLaw.BodyPivot"/> (an
    /// older log has none).</summary>
    /// <param name="law">The law.</param>
    public static string? LawWord(ModelScaleLaw law) => law == ModelScaleLaw.GroundFade ? GroundFadeWord : null;

    /// <summary>The law a header word names: <c>"ground-fade"</c> → <see cref="ModelScaleLaw.GroundFade"/>; anything else (absent) → <see cref="ModelScaleLaw.BodyPivot"/>.</summary>
    /// <param name="word">The header word, or null.</param>
    public static ModelScaleLaw LawOf(string? word) =>
        string.Equals(word, GroundFadeWord, StringComparison.Ordinal) ? ModelScaleLaw.GroundFade : ModelScaleLaw.BodyPivot;

    /// <summary>The header word of <see cref="ModelScaleLaw.GroundFade"/>.</summary>
    public const string GroundFadeWord = "ground-fade";
}

/// <summary>
/// WHERE a scaled model is pivoted.  Both are identical at the default factor (every consumer skips the arithmetic
/// there), so the choice only matters for a non-default scale; a session log names its law in the header
/// (<c>modelScaleLaw</c>, written on every new log), and a log without one replays under <see cref="BodyPivot"/>,
/// the law it was recorded with.
/// </summary>
public enum ModelScaleLaw
{
    /// <summary>scaled about the class's ground-contact point <c>(0, −clearance, 0)</c> in the BODY frame (the origin
    /// goes down the body's up axis by <see cref="ModelScale.PivotDrop"/>): a rolled aircraft swings about a point
    /// below it, like a pendulum.  Replayed for logs that carry no <c>modelScaleLaw</c>.</summary>
    BodyPivot = 0,

    /// <summary>The default for every new session — scaled about the object's own origin (it rolls about its
    /// own axis) plus the world-space vertical <see cref="ModelScale.GroundShift"/> that fades out two clearances
    /// up.</summary>
    GroundFade = 1,
}

/// <summary>
/// WHICH classes the <see cref="ModelScale"/> knob scales: every class record an engagement prototype spawns as
/// (<c>data/exe/tables/engagement.json</c> <c>prototypes[].classRecordDgroup</c> — P-47D … B-52D, the L-5 and the
/// Truck), plus the shadow classes, which are scaled when their OWNER is (the renderer decides that per object).
/// Scenery, effects, ejection meshes and everything else keep their size.
/// </summary>
public sealed class ModelScaleClasses
{
    private readonly HashSet<ushort> _classes;
    private readonly HashSet<string> _basenames;

    /// <summary>Builds the set from explicit class records (tests).</summary>
    /// <param name="classRecords">Class record DGROUP offset → basename.</param>
    public ModelScaleClasses(IReadOnlyDictionary<ushort, string> classRecords)
    {
        ArgumentNullException.ThrowIfNull(classRecords);
        _classes = [.. classRecords.Keys];
        _basenames = new HashSet<string>(classRecords.Values, StringComparer.Ordinal);
    }

    /// <summary>The engagement prototypes' class records from a data tree.</summary>
    /// <param name="tree">The transformed data tree.</param>
    public static ModelScaleClasses FromTree(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Dictionary<ushort, string> classes = [];
        foreach (EngagementPrototypeDto prototype in tree.Engagement.Prototypes ?? [])
        {
            if (prototype.ClassRecordDgroup is { } dgroup && prototype.ClassRecord is { } name)
            {
                classes[(ushort)PortHex.Parse(dgroup)] = name;
            }
        }

        return new ModelScaleClasses(classes);
    }

    /// <summary>The class records in the set.</summary>
    public IReadOnlyCollection<ushort> ClassRecords => _classes;

    /// <summary>Whether a class record (a pool object's <c>+0x00</c>) is scaled.</summary>
    /// <param name="classRecord">The class record's DGROUP offset.</param>
    public bool Contains(ushort classRecord) => _classes.Contains(classRecord);

    /// <summary>Whether a mesh basename (the player's own aircraft) is scaled.</summary>
    /// <param name="basename">The basename.</param>
    public bool ContainsBasename(string? basename) => basename is not null && _basenames.Contains(basename);
}
