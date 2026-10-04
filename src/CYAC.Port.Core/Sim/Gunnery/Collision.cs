using CYAC.Port.Core.Model.Mission;
using CYAC.Port.Core.Model.World;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — which collision law a precise sortie flies: the original's coarse proximity kill, or collision on
/// the aircraft's own hit models, where both parties die and solid scenery (hills, buildings) is collidable.
/// </summary>
/// <remarks>
/// <see cref="Original"/> is the original's law: no mid-air collision at all except
/// <c>engagement_close_range_proximity_kill_check @image@0x08758</c> (called once per node pass from
/// <c>image@0x047B2</c>), which tests one engagement's subject against the PLAYER only, on a coarse box, and destroys
/// only the ENGAGEMENT's object — so flying through a bomber kills the bomber and leaves the player unharmed, and two
/// AI aircraft never collide.  <see cref="Mesh"/> replaces it IN PRECISE GUNNERY ONLY: aircraft collide on
/// their scaled, ground-shifted hit models, symmetrically, and both die; aircraft die against the theater's solid
/// scenery.  Classic gunnery is always <see cref="Original"/>, byte for byte.
/// </remarks>
public enum CollisionLaw
{
    /// <summary>The original's asymmetric proximity kill (every log without a <c>collision</c> header field).</summary>
    Original = 0,

    /// <summary>hit-model collision, both parties die; scenery collidable (header <c>collision:
    /// "mesh"</c>).</summary>
    Mesh = 1,
}

/// <summary>The collision law's header word.</summary>
public static class CollisionLaws
{
    /// <summary>The header word of <see cref="CollisionLaw.Mesh"/>.</summary>
    public const string MeshWord = "mesh";

    /// <summary>The header word of <see cref="CollisionLaw.Original"/>.</summary>
    public const string OriginalWord = "original";

    /// <summary>The law a new live precise sortie flies (the host's option default).</summary>
    public const CollisionLaw Current = CollisionLaw.Mesh;

    /// <summary>The header word of a law.</summary>
    /// <param name="law">The law.</param>
    public static string Word(CollisionLaw law) => law == CollisionLaw.Mesh ? MeshWord : OriginalWord;

    /// <summary>The law a header word names; anything but <c>"mesh"</c> (absent included) is the original's.</summary>
    /// <param name="word">The word, or null.</param>
    public static CollisionLaw Of(string? word) =>
        string.Equals(word, MeshWord, StringComparison.Ordinal) ? CollisionLaw.Mesh : CollisionLaw.Original;
}

/// <summary>One named sample point of a hit model, model units.</summary>
/// <param name="Name">What it is (<c>nose</c>, <c>wingtip-left</c>, <c>corner+-+</c> …).</param>
/// <param name="Point">The point, model units (a vertex of the hit model's surface, or the model origin).</param>
public readonly record struct CollisionSamplePoint(string Name, Vec3D Point);

/// <summary>Where a collision sweep crossed.</summary>
/// <param name="T">The step parameter of the crossing (0 = the previous pose, 1 = this step's).</param>
/// <param name="PointName">Which of the moving party's sample points crossed.</param>
/// <param name="WorldPoint">The crossing's world point.</param>
public readonly record struct CollisionContact(double T, string PointName, Vec3D WorldPoint);

/// <summary>
/// The collision test: a REDUCED set of a hit model's own vertices (its extremes, the vertices nearest the eight box
/// corners, the canopy, two mid-span points and the origin), each swept from the mover's previous pose to its current
/// one, as a segment through
/// <see cref="MeshHitTester.TryCross(MeshHitModel, in BodyPose, Vec3D, Vec3D, Vec3D, double, out MeshCrossing, double)"/>
/// against the other party's hit model with that party's own displacement over the step — exactly the gunnery
/// crossing test, radius 0.  The caller tests both ways.
/// </summary>
public static class CollisionTester
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshHitModel, CollisionSamplePoint[]> Samples = new();

    /// <summary>The sample points of a hit model (cached per model), in a fixed order, duplicates dropped.</summary>
    /// <param name="model">The hit model.</param>
    public static IReadOnlyList<CollisionSamplePoint> SamplePoints(MeshHitModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Samples.GetValue(model, Build);
    }

    private static CollisionSamplePoint[] Build(MeshHitModel model)
    {
        // Every vertex the SURFACE carries (the triangles' corners — the excluded plume/propeller records never appear).
        ReadOnlySpan<double> tris = model.Triangles;
        List<Vec3D> vertices = new List<Vec3D>(tris.Length / 3);
        HashSet<Vec3D> seen = [];
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            Vec3D v = new Vec3D(tris[i], tris[i + 1], tris[i + 2]);
            if (seen.Add(v))
            {
                vertices.Add(v);
            }
        }

        List<CollisionSamplePoint> points = [];
        if (vertices.Count == 0)
        {
            return [];
        }

        void Add(string name, Vec3D p)
        {
            foreach (CollisionSamplePoint q in points)
            {
                if (q.Point == p)
                {
                    return;
                }
            }

            points.Add(new CollisionSamplePoint(name, p));
        }

        // The six extremes: wing tips (±X), fin top / belly (±Y), nose / tail (±Z; +Z is the body's forward).
        Add("wingtip-right", Arg(vertices, v => v.X, max: true));
        Add("wingtip-left", Arg(vertices, v => v.X, max: false));
        Add("fin-top", Arg(vertices, v => v.Y, max: true));
        Add("belly", Arg(vertices, v => v.Y, max: false));
        Add("nose", Arg(vertices, v => v.Z, max: true));
        Add("tail", Arg(vertices, v => v.Z, max: false));

        // The vertices nearest the eight box corners (tail-plane tips, wing-tip leading/trailing edges …).
        Vec3D min = model.Min, max = model.Max;
        for (int c = 0; c < 8; c++)
        {
            Vec3D corner = new Vec3D((c & 1) != 0 ? max.X : min.X, (c & 2) != 0 ? max.Y : min.Y, (c & 4) != 0 ? max.Z : min.Z);
            string name = $"corner{((c & 1) != 0 ? '+' : '-')}{((c & 2) != 0 ? '+' : '-')}{((c & 4) != 0 ? '+' : '-')}";
            Add(name, Nearest(vertices, corner));
        }

        // The canopy: the highest vertex near the centre line in the forward half.
        double halfSpan = Math.Max(Math.Abs(min.X), Math.Abs(max.X));
        double midZ = (min.Z + max.Z) / 2.0;
        Vec3D? canopy = null;
        foreach (Vec3D v in vertices)
        {
            if (Math.Abs(v.X) <= 0.15 * halfSpan && v.Z >= midZ && (canopy is not { } best || v.Y > best.Y))
            {
                canopy = v;
            }
        }

        if (canopy is { } top)
        {
            Add("canopy", top);
        }

        // Mid-span on each wing, at the wing tips' own height and chord station.
        Vec3D right = Arg(vertices, v => v.X, max: true);
        Vec3D left = Arg(vertices, v => v.X, max: false);
        Add("midspan-right", Nearest(vertices, new Vec3D(right.X / 2.0, right.Y, right.Z)));
        Add("midspan-left", Nearest(vertices, new Vec3D(left.X / 2.0, left.Y, left.Z)));

        // The body's own origin (inside the fuselage): catches a head-on pass between the surface samples.
        Add("origin", Vec3D.Zero);
        return [.. points];
    }

    private static Vec3D Arg(List<Vec3D> vertices, Func<Vec3D, double> key, bool max)
    {
        Vec3D best = vertices[0];
        double bestKey = key(best);
        foreach (Vec3D v in vertices)
        {
            double k = key(v);
            if (max ? k > bestKey : k < bestKey)
            {
                (best, bestKey) = (v, k);
            }
        }

        return best;
    }

    private static Vec3D Nearest(List<Vec3D> vertices, Vec3D to)
    {
        Vec3D best = vertices[0];
        double bestDistance = (best - to).LengthSquared;
        foreach (Vec3D v in vertices)
        {
            double d = (v - to).LengthSquared;
            if (d < bestDistance)
            {
                (best, bestDistance) = (v, d);
            }
        }

        return best;
    }

    /// <summary>
    /// The bounding-sphere radius of a hit model posed at <paramref name="modelScale"/>, world units: the larger box
    /// corner's distance from the origin (the sphere about the pose position contains the whole model).
    /// </summary>
    /// <param name="model">The hit model.</param>
    /// <param name="modelScale">The model-scale factor.</param>
    public static double Reach(MeshHitModel model, double modelScale)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Math.Max(model.Min.Length, model.Max.Length) * MeshHitTester.PosedScale(model, modelScale);
    }

    /// <summary>
    /// The cheap pre-reject: whether two spheres moving linearly over the step come within the sum of their radii.
    /// </summary>
    /// <param name="aFrom">A's centre at the step start.</param>
    /// <param name="aTo">A's centre at the step end.</param>
    /// <param name="bFrom">B's centre at the step start.</param>
    /// <param name="bTo">B's centre at the step end.</param>
    /// <param name="radius">The two radii summed.</param>
    public static bool SpheresMeet(Vec3D aFrom, Vec3D aTo, Vec3D bFrom, Vec3D bTo, double radius)
    {
        Vec3D r0 = aFrom - bFrom;
        Vec3D d = (aTo - bTo) - r0;
        double len2 = d.LengthSquared;
        double t = len2 > 0.0 ? Math.Clamp(-r0.Dot(d) / len2, 0.0, 1.0) : 0.0;
        return (r0 + (d * t)).LengthSquared <= radius * radius;
    }

    /// <summary>
    /// Sweeps the mover's sample points from <paramref name="moverFrom"/> to <paramref name="moverTo"/> against the
    /// target posed at <paramref name="targetStart"/> moving by <paramref name="targetMove"/>; the earliest crossing wins.
    /// </summary>
    /// <param name="mover">The moving party's hit model (its sample points).</param>
    /// <param name="moverScale">Its model-scale factor.</param>
    /// <param name="moverFrom">Its pose at the step start (the previous step's end).</param>
    /// <param name="moverTo">Its pose now.</param>
    /// <param name="target">The other party's hit model.</param>
    /// <param name="targetScale">Its model-scale factor.</param>
    /// <param name="targetStart">Its pose at the step start (position then, attitude now — the gunnery test's pose).</param>
    /// <param name="targetMove">Its displacement over the step.</param>
    /// <param name="contact">The earliest crossing.</param>
    /// <returns>Whether any sample point's sweep crossed the target's surface.</returns>
    public static bool Sweep(
        MeshHitModel mover, double moverScale, in BodyPose moverFrom, in BodyPose moverTo,
        MeshHitModel target, double targetScale, in BodyPose targetStart, Vec3D targetMove,
        out CollisionContact contact)
    {
        ArgumentNullException.ThrowIfNull(mover);
        ArgumentNullException.ThrowIfNull(target);
        contact = default;
        double s = MeshHitTester.PosedScale(mover, moverScale);
        bool any = false;
        foreach (CollisionSamplePoint p in SamplePoints(mover))
        {
            Vec3D local = p.Point * s;
            Vec3D from = moverFrom.Position + moverFrom.Frame.ToWorld(local);
            Vec3D to = moverTo.Position + moverTo.Frame.ToWorld(local);
            if (MeshHitTester.TryCross(target, in targetStart, from, to, targetMove, 0.0, out MeshCrossing hit, targetScale)
                && (!any || hit.T < contact.T))
            {
                any = true;
                contact = new CollisionContact(hit.T, p.Name, hit.WorldPoint);
            }
        }

        return any;
    }
}

/// <summary>One solid scenery instance the collision law tests against.</summary>
/// <param name="Basename">The scenery class (<c>mountain</c>, <c>hangar</c> …).</param>
/// <param name="Model">Its hit model: the class's densest shipped LOD, walls only (<see cref="CollisionScenery.IsWall"/>).</param>
/// <param name="Pose">Its placement (position, heading).</param>
/// <param name="CentreX">Bounding circle centre X, world units.</param>
/// <param name="CentreZ">Bounding circle centre Z.</param>
/// <param name="RadiusXz">Bounding circle radius in the ground plane.</param>
/// <param name="TopY">The highest world Y of its surface.</param>
/// <param name="Index">Its index in the theater's placement order (<see cref="WorldScene.Statics"/>).</param>
public sealed record CollisionSceneryInstance(
    string Basename, MeshHitModel Model, BodyPose Pose, double CentreX, double CentreZ, double RadiusXz, double TopY, int Index);

/// <summary>
/// A theater's SOLID scenery as collision volumes, built once per theater: every placement whose class keeps at least
/// one wall after the flat ground records are dropped.  The hit model is the class's densest SHIPPED LOD (no
/// inflation: solid scenery has thickness).
/// </summary>
/// <remarks>
/// <para>
/// <b>What is a wall.</b>  A polygon record with tag ≠ <c>0x00</c> (<see cref="MeshFace.SingleSidedTag"/> <c>0x10</c>,
/// <see cref="MeshFace.DoubleSidedTag"/> <c>0x18</c>, and the SAM site's one <c>0x08</c>) that does not lie flat on the
/// ground (some vertex above <see cref="GroundSlackWorld"/>).  Tag-<c>0x00</c> records are the flat ground decals
/// (runways, roads, rivers, fields, city and village patterns, revetment pads, the tower's apron) — and the tree
/// clumps, whose eight tag-<c>0x00</c> records are upright billboards: trees are deliberately not walls (flying low
/// over a forest stays survivable).  Measured on the three theaters: walls in
/// <c>bridge</c>, <c>build</c>, <c>hangar</c>, <c>hedge</c>, <c>mount2</c>, <c>mountain</c>, <c>sam</c>, <c>tower</c>,
/// <c>urban</c>, <c>urban2</c>; none in <c>airport</c> (no polygons), <c>city</c>, <c>revet</c>, <c>river</c>,
/// <c>road</c>, <c>rural</c>, <c>rural2</c>, <c>strip</c>, <c>trees</c>.
/// </para>
/// <para>
/// <b>Pre-reject.</b>  A sphere list: each instance's bounding circle in the ground plane plus its top; an aircraft is
/// tested only against the instances whose circle its swept sphere reaches and whose top it is below.
/// </para>
/// </remarks>
public sealed class CollisionScenery
{
    /// <summary>A record whose every vertex is at most this high (world units) is ground, not a wall.</summary>
    public const double GroundSlackWorld = 0.5;

    private readonly CollisionSceneryInstance[] _instances;

    /// <summary>Builds the set over explicit instances (tests).</summary>
    /// <param name="name">The theater's name.</param>
    /// <param name="instances">The instances.</param>
    public CollisionScenery(string name, IEnumerable<CollisionSceneryInstance> instances)
    {
        ArgumentNullException.ThrowIfNull(instances);
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _instances = [.. instances];
        Classes = _instances.Select(i => i.Basename).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The theater's name.</summary>
    public string Name { get; }

    /// <summary>The collidable instances, in placement order.</summary>
    public IReadOnlyList<CollisionSceneryInstance> Instances => _instances;

    /// <summary>The collidable classes present.</summary>
    public IReadOnlyList<string> Classes { get; }

    /// <summary>Whether a shipped record is a wall (see the remarks).</summary>
    /// <param name="lod">The LOD.</param>
    /// <param name="face">The record.</param>
    /// <param name="worldScale">World units per model unit.</param>
    public static bool IsWall(MeshLod lod, in MeshFace face, double worldScale)
    {
        ArgumentNullException.ThrowIfNull(lod);
        if (face.Primitive != MeshPrimitive.Polygon || face.Indices.Length < 3 || face.Tag == 0x00)
        {
            return false;
        }

        foreach (int index in face.Indices)
        {
            if (lod.VertexPosition(index).Item2 * worldScale > GroundSlackWorld)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The wall-only hit model of a scenery mesh, or null when it has no wall.</summary>
    /// <param name="mesh">The mesh, from an UN-conditioned library.</param>
    public static MeshHitModel? WallModel(MeshModel mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        MeshLod lod = mesh.Densest;
        HashSet<int> excluded = [];
        int walls = 0;
        for (int r = 0; r < lod.Faces.Length; r++)
        {
            if (IsWall(lod, in lod.Faces[r], mesh.WorldScale))
            {
                walls++;
            }
            else
            {
                excluded.Add(r);
            }
        }

        if (walls == 0)
        {
            return null;
        }

        MeshHitModel model = new MeshHitModel(lod, mesh.WorldScale, excluded);
        return model.TriangleCount > 0 ? model : null;
    }

    /// <summary>Builds the solid scenery of a theater catalog.</summary>
    /// <param name="theater">The <c>.W</c> container.</param>
    /// <param name="shipped">An UN-conditioned mesh library (<see cref="MeshConditioning.None"/>).</param>
    public static CollisionScenery FromTheater(MissionDefinition theater, MeshLibrary shipped)
    {
        ArgumentNullException.ThrowIfNull(theater);
        ArgumentNullException.ThrowIfNull(shipped);
        WorldScene scene = WorldScene.FromTheater(theater, shipped);
        Dictionary<string, MeshHitModel?> models = new Dictionary<string, MeshHitModel?>(StringComparer.Ordinal);
        List<CollisionSceneryInstance> instances = [];
        for (int i = 0; i < scene.Statics.Count; i++)
        {
            SceneInstance s = scene.Statics[i];
            if (!models.TryGetValue(s.Mesh.Basename, out MeshHitModel? model))
            {
                model = WallModel(s.Mesh);
                models[s.Mesh.Basename] = model;
            }

            if (model is null)
            {
                continue;
            }

            instances.Add(Instance(s.Mesh.Basename, model, new Vec3D(s.X, s.Y, s.Z), s.HeadingDegrees, i));
        }

        return new CollisionScenery(theater.AssetName, instances);
    }

    /// <summary>One instance with its pre-reject bounds.</summary>
    /// <param name="basename">The class.</param>
    /// <param name="model">The wall model.</param>
    /// <param name="position">The placement, world units.</param>
    /// <param name="headingDegrees">The heading (the renderer's convention).</param>
    /// <param name="index">Its placement index.</param>
    public static CollisionSceneryInstance Instance(string basename, MeshHitModel model, Vec3D position, double headingDegrees, int index)
    {
        ArgumentNullException.ThrowIfNull(model);
        BodyPose pose = BodyPose.FromDegrees(position, headingDegrees, 0.0, 0.0);
        double scale = model.WorldScale;
        Vec3D centre = pose.Position + pose.Frame.ToWorld(((model.Min + model.Max) / 2.0) * scale);
        Vec3D half = (model.Max - model.Min) / 2.0 * scale;
        double radiusXz = Math.Sqrt((half.X * half.X) + (half.Z * half.Z));
        double top = position.Y + (model.Max.Y * scale);
        return new CollisionSceneryInstance(basename, model, pose, centre.X, centre.Z, radiusXz, top, index);
    }
}

/// <summary>The collision census (readout, stats, tests).</summary>
public sealed class CollisionCensus
{
    /// <summary>Aircraft pairs whose swept spheres met (the pre-reject passed) and were tested both ways.</summary>
    public long PairsTested { get; internal set; }

    /// <summary>Aircraft ↔ aircraft collisions (one per pair).</summary>
    public long AircraftCollisions { get; internal set; }

    /// <summary>Of those, the ones with the player.</summary>
    public long PlayerAircraftCollisions { get; internal set; }

    /// <summary>Of those, AI ↔ AI.</summary>
    public long AiAiCollisions { get; internal set; }

    /// <summary>Aircraft ↔ scenery tests made (instances past the pre-reject).</summary>
    public long SceneryTested { get; internal set; }

    /// <summary>Aircraft into scenery (each a death).</summary>
    public long SceneryCollisions { get; internal set; }

    /// <summary>Of those, the player's.</summary>
    public long PlayerSceneryCollisions { get; internal set; }

    /// <summary>Sweeps skipped because the object's previous pose was unknown, recycled, or a teleport.</summary>
    public long SweepsSkipped { get; internal set; }

    /// <summary>Pair tests skipped because the pair was PLACED interpenetrating and has not parted yet (the placement exemption).</summary>
    public long PlacementExempt { get; internal set; }

    /// <summary>
    /// AI ↔ AI collisions EXEMPTED by the <c>collision-ai-ai off</c> knob: detected exactly as a lethal one (the
    /// swept spheres met and a sample point crossed), killing neither.  Counted once per encounter — a pair that
    /// crosses on several consecutive steps counts once until its swept spheres part.  Never counted in
    /// <see cref="AircraftCollisions"/> / <see cref="AiAiCollisions"/> (those are the lethal ones).
    /// </summary>
    public long AiAiExempt { get; internal set; }

    /// <summary>pair-steps on which an exempted AI ↔ AI pair crossed (an encounter can span several steps).</summary>
    public long AiAiExemptSteps { get; internal set; }

    /// <summary>AI deaths handed to the kill sink.</summary>
    public long AiDeaths { get; internal set; }

    /// <summary>Scenery deaths by class.</summary>
    public Dictionary<string, int> SceneryByClass { get; } = new(StringComparer.Ordinal);

    /// <summary>Every collision, in order: (step tick, A, B or 0, scenery class or null, A's point, B's point).</summary>
    public List<CollisionEvent> Events { get; } = [];
}

/// <summary>One collision.</summary>
/// <param name="Tick">The frame-time tick of the step.</param>
/// <param name="First">The first party (pool object).</param>
/// <param name="Second">The second party, or 0 for scenery.</param>
/// <param name="Scenery">The scenery class, or null for an aircraft pair.</param>
/// <param name="Point">The sample point that crossed.</param>
/// <param name="At">Where, world units.</param>
/// <param name="YoungestAgeTicks">
/// Census only: how long the younger party had been a live candidate (frame-time ticks since the module first saw it) —
/// the spawn-overlap check (a formation spawned interpenetrating would collide at a small age).
/// </param>
/// <param name="FirstClass">The first party's hit-mesh basename.</param>
/// <param name="SecondClass">The second party's, or null for scenery.</param>
public readonly record struct CollisionEvent(
    long Tick, ushort First, ushort Second, string? Scenery, string Point, Vec3D At, long YoungestAgeTicks = -1,
    string? FirstClass = null, string? SecondClass = null);
