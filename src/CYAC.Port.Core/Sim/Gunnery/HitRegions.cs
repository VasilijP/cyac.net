using System.Text.Json;
using System.Text.Json.Serialization;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the part of an aircraft a bullet struck, located by internal hit boxes for the critical parts.
/// </summary>
/// <remarks>The order is the meter order everywhere (census, readout, knobs, the state hash) — never reorder.</remarks>
public enum HitSubsystem
{
    /// <summary>Everything no primitive claims — the structure.</summary>
    Fuselage = 0,

    /// <summary>An engine (one primitive set per engine; the propeller and a jet's intake count as its engine).</summary>
    Engine = 1,

    /// <summary>The pilot.</summary>
    Cockpit = 2,

    /// <summary>The fuel tanks (wing roots and/or fuselage).</summary>
    Fuel = 3,

    /// <summary>The tail surfaces and the control runs in the aft fuselage.</summary>
    Controls = 4,

    /// <summary>The wing structure (left/right), ailerons included.</summary>
    Wing = 5,

    /// <summary>The guns and their ammunition bays.</summary>
    Guns = 6,
}

/// <summary>One internal hit region: an axis-aligned box in the class's MODEL space (densest LOD, shipped units).</summary>
/// <param name="Subsystem">What it is.</param>
/// <param name="Engine">For <see cref="HitSubsystem.Engine"/>: which engine (0-based, left to right); -1 otherwise.</param>
/// <param name="Min">The box's low corner, model units (the frame of <see cref="MeshCrossing.ModelPoint"/>).</param>
/// <param name="Max">Its high corner.</param>
/// <param name="Rule">How the generator laid it (<c>auto: …</c> or <c>hand: …</c>).</param>
/// <param name="PropellerDisc">
/// A box laid for the PROPELLER DISC alone (the single-engine "front 10 %" box, the Me-110's disc boxes): it
/// classifies only under <see cref="HitModelLaw.PropellersAsSurfaces"/> (the law of the earliest precise logs); with
/// the discs out of the hit model it stands for nothing and is skipped.
/// </param>
public readonly record struct HitPrimitive(HitSubsystem Subsystem, int Engine, Vec3D Min, Vec3D Max, string Rule, bool PropellerDisc = false)
{
    /// <summary>Whether a model-space point lies in the box (faces inclusive).</summary>
    /// <param name="p">The point.</param>
    public bool Contains(Vec3D p) =>
        p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y && p.Z >= Min.Z && p.Z <= Max.Z;
}

/// <summary>A round's located path (<see cref="HitRegionTable.ClassifyPath"/>).</summary>
/// <param name="Entry">The entry point's subsystem (fuselage if no box).</param>
/// <param name="EntryEngine">Its engine, or -1.</param>
/// <param name="Chosen">The most critical subsystem along the path (the one damaged).</param>
/// <param name="Engine">The chosen engine, or -1.</param>
/// <param name="Mask">Every subsystem the path touched, bit <c>1 &lt;&lt; (int)subsystem</c> (the entry's included).</param>
public readonly record struct PathClassification(HitSubsystem Entry, int EntryEngine, HitSubsystem Chosen, int Engine, int Mask)
{
    /// <summary>Whether the damage went deeper than the entry (a more critical subsystem along the path).</summary>
    public bool Deeper => Chosen != Entry;
}

/// <summary>One class's regions, in file order (the first primitive containing a point wins).</summary>
/// <param name="Basename">The mesh basename (<c>p51</c> …).</param>
/// <param name="EngineCount">How many engines the regions distinguish.</param>
/// <param name="Primitives">The primitives, in classification order.</param>
public sealed record ClassHitRegions(string Basename, int EngineCount, IReadOnlyList<HitPrimitive> Primitives);

/// <summary>One stage of a subsystem's damage ladder: when its meter reaches <paramref name="Points"/>, the effect fires once.</summary>
/// <param name="Points">The threshold, damage points × the region factor (before the threshold knob).</param>
/// <param name="Arm">The roulette arm dispatched (<c>PlayerDamageRoulette.Dispatch</c>), or -1 for a non-arm effect.</param>
/// <param name="Effect"><c>arm</c>, <c>pilotKilled</c> or <c>gunsDamaged</c> (arm 12 + the gun station).</param>
/// <param name="Note">The cockpit text the arm posts, or what the effect does.</param>
public sealed record HitStage(double Points, int Arm, string Effect, string Note);

/// <summary>The player-side law of one subsystem: its region factor and its ladder.</summary>
/// <param name="Subsystem">The subsystem.</param>
/// <param name="Factor">How much of a bullet's damage the subsystem's meter takes.</param>
/// <param name="Stages">The ladder, ascending.</param>
public sealed record SubsystemLaw(HitSubsystem Subsystem, double Factor, IReadOnlyList<HitStage> Stages);

/// <summary>The AI-victim law (every number <c>hypothesis</c>).</summary>
/// <param name="CockpitKillPoints">Cockpit meter at which the pilot is killed (the victim is killed outright).</param>
/// <param name="EngineSmokePoints">An engine's meter at which it burns: the damage smoke starts and the burn drains HP.</param>
/// <param name="EngineOutPoints">An engine's meter at which it is out; every engine out = a kill.</param>
/// <param name="FuelFirePoints">Fuel meter at which the tanks burn (smoke + burn drain).</param>
/// <param name="BurnPercentPerSecond">HP drained per burning source per second, % of the prototype's initial HP.</param>
public sealed record AiRegionLaw(
    double CockpitKillPoints, double EngineSmokePoints, double EngineOutPoints, double FuelFirePoints, double BurnPercentPerSecond);

/// <summary>
/// Precise gunnery — the INTERNAL HIT REGIONS (<c>Sim/Gunnery/hit_regions.json</c>, embedded): per aircraft class
/// a list of model-space boxes tagged with the subsystem they stand for, plus the region factors and damage ladders
/// that turn a located hit into the ORIGINAL's damage arms.
/// </summary>
/// <remarks>
/// <para>
/// PORT-AUTHORED.  Every box is a <c>hypothesis</c> about where an engine, a pilot or a tank sits inside a 1991 mesh
/// that has no internal parts at all; the file is GENERATED, reproducibly, from the shipped densest-LOD geometry by rule plus a
/// few named hand adjustments (bomber nacelles), and a test pins the embedded file to the generator's output.  The
/// factors, thresholds and arm ladders are port knobs (every one <c>hypothesis</c>).
/// </para>
/// <para>
/// <b>Classification.</b>  The first primitive (file order) whose box contains the crossing's
/// <see cref="MeshCrossing.ModelPoint"/> names the subsystem; no box → <see cref="HitSubsystem.Fuselage"/>.  A class
/// with no entry is all fuselage.
/// </para>
/// </remarks>
public sealed class HitRegionTable
{
    /// <summary>The embedded resource's logical name.</summary>
    public const string ResourceName = "CYAC.Port.Core.Sim.Gunnery.hit_regions.json";

    /// <summary>The document format word.</summary>
    public const string Format = "cyac-port-hit-regions/1";

    /// <summary>How many subsystems there are (<see cref="HitSubsystem"/>).</summary>
    public const int SubsystemCount = 7;

    private static readonly Lazy<HitRegionTable> Embedded = new(() => Parse(ReadEmbedded()));

    private readonly Dictionary<string, ClassHitRegions> _classes;
    private readonly SubsystemLaw[] _laws;

    private HitRegionTable(Dictionary<string, ClassHitRegions> classes, SubsystemLaw[] laws, AiRegionLaw ai)
    {
        _classes = classes;
        _laws = laws;
        Ai = ai;
    }

    /// <summary>The embedded table.</summary>
    public static HitRegionTable Default => Embedded.Value;

    /// <summary>Every class's regions, by mesh basename.</summary>
    public IReadOnlyDictionary<string, ClassHitRegions> Classes => _classes;

    /// <summary>The per-subsystem laws, indexed by <see cref="HitSubsystem"/>.</summary>
    public IReadOnlyList<SubsystemLaw> Laws => _laws;

    /// <summary>The AI-victim law.</summary>
    public AiRegionLaw Ai { get; }

    /// <summary>The short lower-case name of a subsystem (the JSON key and the readout word).</summary>
    /// <param name="subsystem">The subsystem.</param>
    public static string NameOf(HitSubsystem subsystem) => subsystem switch
    {
        HitSubsystem.Engine => "engine",
        HitSubsystem.Cockpit => "cockpit",
        HitSubsystem.Fuel => "fuel",
        HitSubsystem.Controls => "controls",
        HitSubsystem.Wing => "wing",
        HitSubsystem.Guns => "guns",
        _ => "fuselage",
    };

    /// <summary>The subsystem a name stands for.</summary>
    /// <param name="name">The JSON key.</param>
    /// <param name="context">Where it was read (for the error).</param>
    public static HitSubsystem ParseSubsystem(string name, string context) => name switch
    {
        "engine" => HitSubsystem.Engine,
        "cockpit" => HitSubsystem.Cockpit,
        "fuel" => HitSubsystem.Fuel,
        "controls" => HitSubsystem.Controls,
        "wing" => HitSubsystem.Wing,
        "guns" => HitSubsystem.Guns,
        "fuselage" => HitSubsystem.Fuselage,
        _ => throw new InvalidDataException($"hit_regions.json: {context} names an unknown subsystem \"{name}\"."),
    };

    /// <summary>Classifies a crossing.</summary>
    /// <param name="basename">The struck class's mesh basename, or null.</param>
    /// <param name="modelPoint">The crossing's model-space point.</param>
    /// <param name="law">
    /// The hit-model law: under <see cref="HitModelLaw.PropellersExcluded"/> (the default) the propeller-disc boxes
    /// are skipped (<see cref="HitPrimitive.PropellerDisc"/>).
    /// </param>
    /// <returns>The subsystem and, for an engine, which one (else -1).</returns>
    public (HitSubsystem Subsystem, int Engine) Classify(
        string? basename, Vec3D modelPoint, HitModelLaw law = HitModelLaw.PropellersExcluded)
    {
        if (basename is not null && _classes.TryGetValue(basename, out ClassHitRegions? regions))
        {
            foreach (HitPrimitive primitive in regions.Primitives)
            {
                if (primitive.PropellerDisc && law.ExcludesPropellers())
                {
                    continue;
                }

                if (primitive.Contains(modelPoint))
                {
                    return (primitive.Subsystem, primitive.Engine);
                }
            }
        }

        return (HitSubsystem.Fuselage, -1);
    }

    /// <summary>
    /// The fixed criticality order of the critical-component-along-the-path law, most critical first: cockpit &gt;
    /// engine &gt; fuel &gt; controls &gt; guns &gt; wing &gt; fuselage.  A knob-free constant.
    /// </summary>
    public static IReadOnlyList<HitSubsystem> CriticalityOrder { get; } =
    [
        HitSubsystem.Cockpit, HitSubsystem.Engine, HitSubsystem.Fuel, HitSubsystem.Controls, HitSubsystem.Guns,
        HitSubsystem.Wing, HitSubsystem.Fuselage,
    ];

    /// <summary>The rank of a subsystem in <see cref="CriticalityOrder"/> (0 = the most critical).</summary>
    /// <param name="subsystem">The subsystem.</param>
    public static int CriticalityRank(HitSubsystem subsystem) => subsystem switch
    {
        HitSubsystem.Cockpit => 0,
        HitSubsystem.Engine => 1,
        HitSubsystem.Fuel => 2,
        HitSubsystem.Controls => 3,
        HitSubsystem.Guns => 4,
        HitSubsystem.Wing => 5,
        _ => 6,
    };

    /// <summary>
    /// Classifies a round's path inside the aircraft: the ENTRY point's subsystem (<see cref="Classify"/>; fuselage
    /// if no box), plus every subsystem whose box the inside sub-segment <c>entry → exit</c> passes through; the
    /// damage goes to the most critical of the set (<see cref="CriticalityOrder"/>).  For an engine chosen along the
    /// path, the engine is the entry's own when the entry is an engine, else the one whose box the round reaches
    /// first (ties: file order).
    /// </summary>
    /// <param name="basename">The struck class's mesh basename, or null.</param>
    /// <param name="entryPoint">The entry crossing's model point (it classifies the entry).</param>
    /// <param name="path">The inside path (<see cref="MeshHitTester.PathInside"/>); a graze's is a point.</param>
    /// <param name="law">The hit-model law (propeller-disc boxes skipped when the discs are not surfaces).</param>
    public PathClassification ClassifyPath(string? basename, Vec3D entryPoint, in InsidePath path, HitModelLaw law)
    {
        (HitSubsystem entry, int entryEngine) = Classify(basename, entryPoint, law);
        int mask = 1 << (int)entry;
        int pathEngine = -1;
        double pathEngineT = double.PositiveInfinity;
        if (!path.Grazed && basename is not null && _classes.TryGetValue(basename, out ClassHitRegions? regions))
        {
            foreach (HitPrimitive primitive in regions.Primitives)
            {
                if (primitive.PropellerDisc && law.ExcludesPropellers())
                {
                    continue;
                }

                if (SegmentEntersBox(path.EntryModel, path.ExitModel, primitive.Min, primitive.Max, out double t))
                {
                    mask |= 1 << (int)primitive.Subsystem;
                    if (primitive.Subsystem == HitSubsystem.Engine && t < pathEngineT)
                    {
                        pathEngineT = t;
                        pathEngine = primitive.Engine;
                    }
                }
            }
        }

        HitSubsystem chosen = HitSubsystem.Fuselage;
        foreach (HitSubsystem s in CriticalityOrder)
        {
            if ((mask & (1 << (int)s)) != 0)
            {
                chosen = s;
                break;
            }
        }

        int engine = chosen != HitSubsystem.Engine ? -1 : entry == HitSubsystem.Engine ? entryEngine : pathEngine;
        return new PathClassification(entry, entryEngine, chosen, engine, mask);
    }

    /// <summary>Slab test with the first parameter in [0, 1] at which the segment is inside the box (faces inclusive).</summary>
    private static bool SegmentEntersBox(Vec3D a, Vec3D b, Vec3D min, Vec3D max, out double t0)
    {
        t0 = 0.0;
        double t1 = 1.0;
        return Slab(a.X, b.X - a.X, min.X, max.X, ref t0, ref t1)
               && Slab(a.Y, b.Y - a.Y, min.Y, max.Y, ref t0, ref t1)
               && Slab(a.Z, b.Z - a.Z, min.Z, max.Z, ref t0, ref t1);

        static bool Slab(double origin, double delta, double lo, double hi, ref double t0, ref double t1)
        {
            if (delta == 0.0)
            {
                return origin >= lo && origin <= hi;
            }

            double ta = (lo - origin) / delta, tb = (hi - origin) / delta;
            if (ta > tb)
            {
                (ta, tb) = (tb, ta);
            }

            t0 = Math.Max(t0, ta);
            t1 = Math.Min(t1, tb);
            return t0 <= t1;
        }
    }

    /// <summary>How many engines a class's regions distinguish (1 when the class has no entry).</summary>
    /// <param name="basename">The mesh basename.</param>
    public int EngineCount(string? basename) =>
        basename is not null && _classes.TryGetValue(basename, out ClassHitRegions? r) ? Math.Max(1, r.EngineCount) : 1;

    /// <summary>Parses a document.</summary>
    /// <param name="json">The JSON text.</param>
    public static HitRegionTable Parse(string json)
    {
        HitRegionDocumentDto document = JsonSerializer.Deserialize<HitRegionDocumentDto>(json)
            ?? throw new InvalidDataException("hit_regions.json: empty document.");
        if (!string.Equals(document.Format, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"hit_regions.json: format \"{document.Format}\", expected \"{Format}\".");
        }

        SubsystemLaw[] laws = new SubsystemLaw[SubsystemCount];
        for (int i = 0; i < SubsystemCount; i++)
        {
            HitSubsystem s = (HitSubsystem)i;
            LawDto? dto = document.Laws is not null && document.Laws.TryGetValue(NameOf(s), out LawDto? l) ? l : null;
            List<HitStage> stages = [];
            foreach (StageDto stage in dto?.Stages ?? [])
            {
                string effect = stage.Effect ?? "arm";
                if (effect is not ("arm" or "pilotKilled" or "gunsDamaged"))
                {
                    throw new InvalidDataException($"hit_regions.json: {NameOf(s)} names an unknown effect \"{effect}\".");
                }

                if (effect == "arm" && stage.Arm is not (>= 0 and <= 23))
                {
                    throw new InvalidDataException($"hit_regions.json: {NameOf(s)} stage names arm {stage.Arm}.");
                }

                stages.Add(new HitStage(stage.Points, stage.Arm ?? -1, effect, stage.Note ?? string.Empty));
            }

            for (int k = 1; k < stages.Count; k++)
            {
                if (stages[k].Points < stages[k - 1].Points)
                {
                    throw new InvalidDataException($"hit_regions.json: {NameOf(s)}'s ladder is not ascending.");
                }
            }

            laws[i] = new SubsystemLaw(s, dto?.Factor ?? 1.0, stages);
        }

        AiDto ai = document.Ai ?? new AiDto();
        AiRegionLaw aiLaw = new AiRegionLaw(ai.CockpitKillPoints, ai.EngineSmokePoints, ai.EngineOutPoints, ai.FuelFirePoints, ai.BurnPercentPerSecond);

        Dictionary<string, ClassHitRegions> classes = new(StringComparer.Ordinal);
        foreach ((string name, ClassDto dto) in document.Classes ?? [])
        {
            List<HitPrimitive> primitives = [];
            foreach (PrimitiveDto p in dto.Primitives ?? [])
            {
                if (p.Min is not { Length: 3 } min || p.Max is not { Length: 3 } max)
                {
                    throw new InvalidDataException($"hit_regions.json: {name} has a primitive without a 3-vector min/max.");
                }

                HitSubsystem subsystem = ParseSubsystem(p.Subsystem ?? string.Empty, name);
                primitives.Add(new HitPrimitive(
                    subsystem, subsystem == HitSubsystem.Engine ? p.Engine ?? 0 : -1,
                    new Vec3D(min[0], min[1], min[2]), new Vec3D(max[0], max[1], max[2]), p.Rule ?? string.Empty,
                    p.PropellerDisc == true));
            }

            classes[name] = new ClassHitRegions(name, dto.Engines, primitives);
        }

        return new HitRegionTable(classes, laws, aiLaw);
    }

    /// <summary>The embedded document's text.</summary>
    public static string ReadEmbedded()
    {
        using Stream stream = typeof(HitRegionTable).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        using StreamReader reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

#pragma warning disable CS1591 // the wire DTOs mirror hit_regions.json one to one
public sealed class HitRegionDocumentDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string[]? About { get; init; }

    [JsonPropertyName("laws")]
    public Dictionary<string, LawDto>? Laws { get; init; }

    [JsonPropertyName("ai")]
    public AiDto? Ai { get; init; }

    [JsonPropertyName("classes")]
    public Dictionary<string, ClassDto>? Classes { get; init; }
}

public sealed class LawDto
{
    [JsonPropertyName("factor")]
    public double Factor { get; init; } = 1.0;

    [JsonPropertyName("stages")]
    public StageDto[]? Stages { get; init; }
}

public sealed class StageDto
{
    [JsonPropertyName("points")]
    public double Points { get; init; }

    [JsonPropertyName("effect")]
    public string? Effect { get; init; }

    [JsonPropertyName("arm")]
    public int? Arm { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

public sealed class AiDto
{
    [JsonPropertyName("cockpitKillPoints")]
    public double CockpitKillPoints { get; init; }

    [JsonPropertyName("engineSmokePoints")]
    public double EngineSmokePoints { get; init; }

    [JsonPropertyName("engineOutPoints")]
    public double EngineOutPoints { get; init; }

    [JsonPropertyName("fuelFirePoints")]
    public double FuelFirePoints { get; init; }

    [JsonPropertyName("burnPercentPerSecond")]
    public double BurnPercentPerSecond { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

public sealed class ClassDto
{
    [JsonPropertyName("engines")]
    public int Engines { get; init; } = 1;

    [JsonPropertyName("primitives")]
    public PrimitiveDto[]? Primitives { get; init; }
}

public sealed class PrimitiveDto
{
    [JsonPropertyName("subsystem")]
    public string? Subsystem { get; init; }

    [JsonPropertyName("engine")]
    public int? Engine { get; init; }

    [JsonPropertyName("min")]
    public double[]? Min { get; init; }

    [JsonPropertyName("max")]
    public double[]? Max { get; init; }

    [JsonPropertyName("rule")]
    public string? Rule { get; init; }

    [JsonPropertyName("propellerDisc")]
    public bool? PropellerDisc { get; init; }
}
#pragma warning restore CS1591
