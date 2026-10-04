using System.Runtime.CompilerServices;
using CYAC.Port.Core.Model.World;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>Where a bullet's swept segment met a model.</summary>
/// <param name="T">The segment parameter in <c>[0, 1]</c>: 0 = the step's <c>from</c>, 1 = its <c>to</c>.</param>
/// <param name="PolygonIndex">The record index into <see cref="MeshLod.Faces"/> of the polygon hit.</param>
/// <param name="FanTriangle">
/// Which fan triangle of that polygon carried the hit: <c>k</c> names the triangle
/// <c>(Indices[0], Indices[k + 1], Indices[k + 2])</c>.
/// </param>
/// <param name="ModelPoint">The hit point ON the polygon, model units, in the victim's body frame.</param>
/// <param name="WorldPoint">
/// The same point in world units: rotated back, scaled, translated by the victim's position, with the
/// victim's displacement at <see cref="T"/> added back.  For a true crossing it is the bullet's own
/// world position at <see cref="T"/>.
/// </param>
/// <param name="MissDistance">
/// World units between the bullet's path and the surface at <see cref="T"/>: 0 for a true crossing,
/// up to the radius for a capsule graze.
/// </param>
public readonly record struct MeshCrossing(
    double T, int PolygonIndex, int FanTriangle, Vec3D ModelPoint, Vec3D WorldPoint, double MissDistance)
{
    /// <summary>Whether the hit is a capsule graze rather than a true crossing.</summary>
    public bool Grazed => MissDistance > 0.0;
}

/// <summary>A round's path inside a struck model (<see cref="MeshHitTester.PathInside"/>).</summary>
/// <param name="EntryModel">Where it entered, model units (the segment's point at <see cref="EntryT"/>).</param>
/// <param name="ExitModel">Where it left, or where the step ended inside, model units.</param>
/// <param name="EntryT">The entry's segment parameter.</param>
/// <param name="ExitT">The exit's (or 1 when the step ended inside).</param>
/// <param name="Exited">Whether an exit crossing was found within the step.</param>
/// <param name="Grazed">A capsule graze: the round never entered (a zero-length path).</param>
/// <param name="LengthWorld">The path length inside, world units (feet).</param>
public readonly record struct InsidePath(
    Vec3D EntryModel, Vec3D ExitModel, double EntryT, double ExitT, bool Exited, bool Grazed, double LengthWorld);

/// <summary>
/// Precise gunnery — the HIT MODEL of one LOD: its polygons as fan triangles in model units, its vertex AABB, and
/// a census of what the mesh data looks like, computed ONCE.
/// </summary>
/// <remarks>
/// <para>
/// Under <see cref="HitModelLaw.InflatedCriticalPath"/> the hit model is built instead from the module's OWN fixed
/// conditioning (<see cref="HitModelConditioning"/>: the inflation at its default numbers, never a render setting)
/// plus an entry-only safety net of the shipped records it changed; the refusal below still holds for every other
/// refined LOD. <b>Shipped geometry only</b> for the propeller-surface and propeller-excluded laws.  The host renders through a
/// <see cref="MeshLibrary"/> built with conditioning — sheet inflation, vertex welds, decal lifts, vector markings,
/// the Mac fine layer — and <see cref="MeshLod.VertexPosition"/> returns the REFINED layer when one exists.  Render
/// enhancements must never move a hit, so the hit model is built from <c>new MeshLibrary(tree,
/// MeshConditioning.None).Get(name).Densest</c>, and this constructor REFUSES a LOD with
/// <see cref="MeshLod.HasRefinedVertices"/> (sheet inflation and the weld are the two passes that write that layer
/// and the only ones that move or add surface). Decal LIFTS are render-only offsets (<see cref="MeshFace.HasLift"/>,
/// <see cref="MeshLod.VertexLift"/>) and are ignored here, so a decal-conditioned LOD would test as its shipped self;
/// a record HIDDEN by <see cref="MarkingsMode.Off"/>/<see cref="MarkingsMode.Vector"/> (empty index list) cannot be
/// detected and would be missing — build with <see cref="MeshConditioning.None"/> (markings
/// <see cref="MarkingsMode.Shipped"/>) and it never is.
/// </para>
/// <para>
/// <b>Surfaces.</b> Every <see cref="MeshPrimitive.Polygon"/> record with at least three indices, whatever its tag
/// (single-sided <c>0x10</c>, double-sided <c>0x18</c>, flat <c>0x00</c>): BOTH sides count.  Lines, points, discs
/// and effect records are not surfaces and are skipped.  An N-gon is split into the fan <c>(vk, vk+1)</c>: for a
/// planar convex polygon that is exactly "plane intersection, then point-in-convex-polygon"; for the shipped polygons
/// that are NOT planar (integer vertices — see <see cref="NonPlanarPolygons"/>) the fan is a well-defined surface
/// through every vertex.  Zero-area fan triangles are dropped.
/// </para>
/// </remarks>
public sealed class MeshHitModel
{
    /// <summary>Distance (model units) above which a polygon's vertex counts as off its Newell plane.</summary>
    public const double PlanarityToleranceModelUnits = 1e-6;

    private readonly double[] _triangles;     // 9 doubles per triangle: v0, v1, v2
    private readonly int[] _triangleRecord;   // the record index of each triangle
    private readonly int[] _triangleFan;      // the fan position k of each triangle

    /// <summary>Builds the hit model of a SHIPPED LOD.</summary>
    /// <param name="lod">The LOD — the class's densest, from an unconditioned library.</param>
    /// <param name="worldScale">World units per model unit (<see cref="MeshModel.WorldScale"/>).</param>
    /// <param name="excludedRecords">
    /// Records that are NOT surfaces although they are polygons — <see cref="ForClass"/> passes the
    /// afterburner plume (<see cref="FlameLeaves"/>); null excludes nothing.
    /// </param>
    /// <param name="propellerRecords">
    /// The propeller-disc records (<see cref="PropellerDiscs"/>) to leave out as well, counted apart in
    /// <see cref="ExcludedPropellerRecords"/>; null excludes none.
    /// </param>
    /// <exception cref="ArgumentException">The LOD carries a refined (conditioned) vertex layer.</exception>
    /// <param name="shippedCounterpart">
    /// For a LOD of the module's own conditioning (<see cref="HitModelConditioning"/>), the SHIPPED LOD it was built
    /// from: every shipped polygon record the conditioning CHANGED (inflated in place, or hidden as a marking) is
    /// added back as it shipped, as an ENTRY-ONLY surface (<see cref="ExitTriangleCount"/>) — the safety net that the
    /// conditioned model never presents less than the original did (see <see cref="HitModelConditioning"/>).
    /// </param>
    public MeshHitModel(
        MeshLod lod, double worldScale, IReadOnlySet<int>? excludedRecords = null, IReadOnlySet<int>? propellerRecords = null,
        MeshLod? shippedCounterpart = null)
    {
        ArgumentNullException.ThrowIfNull(lod);
        // Relaxed under control: a LOD the module's OWN fixed conditioning built (HitModelConditioning, the inflation
        // at SheetInflationOptions.Default) is accepted; a render-library LOD — whose conditioning follows the host's
        // settings — is still refused.
        if (lod.HasRefinedVertices && !HitModelConditioning.Owns(lod))
        {
            throw new ArgumentException(
                "the hit model is the SHIPPED geometry (MeshConditioning.None) or the module's own HitModelConditioning: "
                + "this LOD carries a refined vertex layer from a render library's sheet inflation or vertex weld",
                nameof(lod));
        }

        if (!(worldScale > 0.0) || double.IsInfinity(worldScale))
        {
            throw new ArgumentOutOfRangeException(nameof(worldScale), worldScale, "must be a positive finite scale");
        }

        Lod = lod;
        WorldScale = worldScale;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i < lod.VertexCount; i++)   // = ShippedVertexCount for a shipped LOD; the inflated skins too (conditioned LOD)
        {
            (double x, double y, double z) = lod.VertexPosition(i);
            minX = Math.Min(minX, x); minY = Math.Min(minY, y); minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y); maxZ = Math.Max(maxZ, z);
        }

        Min = new Vec3D(minX, minY, minZ);
        Max = new Vec3D(maxX, maxY, maxZ);

        List<double> triangles = new List<double>();
        List<int> records = new List<int>();
        List<int> fans = new List<int>();
        for (int record = 0; record < lod.Faces.Length; record++)
        {
            MeshFace face = lod.Faces[record];
            if (face.Primitive != MeshPrimitive.Polygon)
            {
                continue;
            }

            PolygonRecords++;
            if (excludedRecords is not null && excludedRecords.Contains(record))
            {
                ExcludedRecords++;
                continue;
            }

            if (propellerRecords is not null && propellerRecords.Contains(record))
            {
                ExcludedPropellerRecords++;
                continue;
            }

            int[] indices = face.Indices;
            if (indices.Length < 3)
            {
                DegeneratePolygons++;
                continue;
            }

            int kept = AddFan(lod, record, indices, triangles, records, fans, out int zeroArea);
            ZeroAreaFanTriangles += zeroArea;
            if (kept == 0)
            {
                DegeneratePolygons++;
                continue;
            }

            double deviation = NonPlanarity(lod, indices);
            MaxNonPlanarityModelUnits = Math.Max(MaxNonPlanarityModelUnits, deviation);
            if (deviation > PlanarityToleranceModelUnits)
            {
                NonPlanarPolygons++;
            }
        }

        ExitTriangleCount = records.Count;

        // The safety net: every shipped polygon record the conditioning changed, as it shipped, entry-only.
        if (shippedCounterpart is not null)
        {
            for (int record = 0; record < shippedCounterpart.Faces.Length; record++)
            {
                MeshFace shipped = shippedCounterpart.Faces[record];
                if (shipped.Primitive != MeshPrimitive.Polygon || shipped.Indices.Length < 3
                    || (excludedRecords?.Contains(record) ?? false) || (propellerRecords?.Contains(record) ?? false))
                {
                    continue;
                }

                if (record < lod.Faces.Length && lod.Faces[record].Primitive == MeshPrimitive.Polygon
                    && lod.Faces[record].Indices.AsSpan().SequenceEqual(shipped.Indices))
                {
                    continue;   // unchanged (the refined layer keeps every shipped node where it was): already a surface
                }

                if (AddFan(shippedCounterpart, record, shipped.Indices, triangles, records, fans, out _) > 0)
                {
                    EntryOnlyRecords++;
                }
            }
        }

        _triangles = [.. triangles];
        _triangleRecord = [.. records];
        _triangleFan = [.. fans];
    }

    /// <summary>Adds a polygon's non-degenerate fan triangles; returns how many.</summary>
    private static int AddFan(MeshLod lod, int record, int[] indices, List<double> triangles, List<int> records, List<int> fans, out int zeroArea)
    {
        zeroArea = 0;
        Vec3D v0 = Position(lod, indices[0]);
        int kept = 0;
        for (int k = 0; k + 2 < indices.Length; k++)
        {
            Vec3D v1 = Position(lod, indices[k + 1]);
            Vec3D v2 = Position(lod, indices[k + 2]);
            if ((v1 - v0).Cross(v2 - v0).LengthSquared == 0.0)
            {
                zeroArea++;
                continue;
            }

            triangles.AddRange([v0.X, v0.Y, v0.Z, v1.X, v1.Y, v1.Z, v2.X, v2.Y, v2.Z]);
            records.Add(record);
            fans.Add(k);
            kept++;
        }

        return kept;
    }

    /// <summary>
    /// How many of the triangles (the first ones) are EXIT-capable surfaces; the rest are the entry-only safety net
    /// (<c>shippedCounterpart</c>).  Equal to <see cref="TriangleCount"/> for every shipped (unconditioned) model.
    /// </summary>
    public int ExitTriangleCount { get; }

    /// <summary>Census: shipped records added back entry-only (changed or hidden by the conditioning).</summary>
    public int EntryOnlyRecords { get; }

    /// <summary>
    /// The hit model of a CLASS: its densest LOD, minus the records of its afterburner-plume paint-tree leaves
    /// (<see cref="FlameLeaves.Rules"/> → <see cref="MeshLod.PaintLeaves"/>).
    /// </summary>
    /// <param name="mesh">The class's mesh from an UNCONDITIONED library (<see cref="MeshConditioning.None"/>).</param>
    /// <param name="law">
    /// Whether the propeller discs (<see cref="PropellerDiscs"/>) are surfaces: excluded by default;
    /// <see cref="HitModelLaw.PropellersAsSurfaces"/> is the law of the earliest precise recordings.
    /// </param>
    /// <remarks>
    /// The plume is a lit-only effect drawn behind the MiG-21 (2 records) and the F-4 (4 records) and
    /// reaching far astern of the airframe (MiG-21: to model z = −164, the tailpipe ends at −73); a
    /// round crossing the flame has not hit the aeroplane, lit or not.  A propeller disc is mostly air: a round
    /// through it strikes what lies behind it.
    /// </remarks>
    public static MeshHitModel ForClass(MeshModel mesh, HitModelLaw law = HitModelLaw.PropellersExcluded)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        MeshLod lod = mesh.Densest;

        // The geometry must be the law's own: the shipped LOD for the two propeller laws, the module's conditioned LOD
        // (HitModelConditioning) for the inflated laws.  A mix-up is refused, never silently flown.
        if (law.UsesConditionedGeometry() != HitModelConditioning.Owns(lod))
        {
            throw new ArgumentException(
                law.UsesConditionedGeometry()
                    ? $"the {law} hit model is built from HitModelConditioning's own library, not from {mesh.Basename}'s shipped/render LOD"
                    : $"the {law} hit model is built from the SHIPPED LOD (MeshConditioning.None), not a conditioned one",
                nameof(mesh));
        }
        HashSet<int>? excluded = null;
        if (FlameLeaves.Rules.TryGetValue(mesh.Basename, out IReadOnlyList<int>? leaves))
        {
            excluded = new HashSet<int>();
            foreach (int leaf in leaves)
            {
                if (lod.PaintLeaves.TryGetValue(leaf, out int[]? records))
                {
                    excluded.UnionWith(records);
                }
            }
        }

        HashSet<int>? propellers = law.ExcludesPropellers() && PropellerDiscs.Of(mesh.Basename) is { Count: > 0 } discs
            ? [.. discs]
            : null;
        return new MeshHitModel(
            lod, mesh.WorldScale, excluded, propellers,
            law.UsesConditionedGeometry() ? HitModelConditioning.ShippedOf(lod) : null);
    }

    /// <summary>Census: polygon records left out as not-a-surface (the plume, <see cref="ForClass"/>).</summary>
    public int ExcludedRecords { get; }

    /// <summary>Census: propeller-disc records left out (<see cref="PropellerDiscs"/>,
    /// <see cref="ForClass"/>).</summary>
    public int ExcludedPropellerRecords { get; }

    /// <summary>The LOD this model was built from.</summary>
    public MeshLod Lod { get; }

    /// <summary>World units per model unit.</summary>
    public double WorldScale { get; }

    /// <summary>The vertex AABB's minimum corner, model units.</summary>
    public Vec3D Min { get; }

    /// <summary>The vertex AABB's maximum corner, model units.</summary>
    public Vec3D Max { get; }

    /// <summary>How many fan triangles the surface has.</summary>
    public int TriangleCount => _triangleRecord.Length;

    /// <summary>Census: polygon records in the LOD.</summary>
    public int PolygonRecords { get; }

    /// <summary>Census: polygon records with fewer than three indices, or whose every fan triangle has zero area.</summary>
    public int DegeneratePolygons { get; }

    /// <summary>Census: zero-area fan triangles dropped (inside otherwise live polygons too).</summary>
    public int ZeroAreaFanTriangles { get; }

    /// <summary>Census: live polygons with a vertex farther than <see cref="PlanarityToleranceModelUnits"/> from their Newell plane.</summary>
    public int NonPlanarPolygons { get; }

    /// <summary>Census: the largest vertex-to-Newell-plane distance of any live polygon, model units.</summary>
    public double MaxNonPlanarityModelUnits { get; }

    /// <summary>The fan triangles, 9 doubles each (<c>v0, v1, v2</c>), model units.</summary>
    public ReadOnlySpan<double> Triangles => _triangles;

    /// <summary>The record index (into <see cref="MeshLod.Faces"/>) a triangle belongs to.</summary>
    /// <param name="triangle">The triangle, below <see cref="TriangleCount"/>.</param>
    public int TriangleRecord(int triangle) => _triangleRecord[triangle];

    /// <summary>The fan position <c>k</c> of a triangle within its polygon.</summary>
    /// <param name="triangle">The triangle, below <see cref="TriangleCount"/>.</param>
    public int TriangleFan(int triangle) => _triangleFan[triangle];

    private static Vec3D Position(MeshLod lod, int index)
    {
        (double x, double y, double z) = lod.VertexPosition(index);
        return new Vec3D(x, y, z);
    }

    private static double NonPlanarity(MeshLod lod, int[] indices)
    {
        // Newell's normal and the centroid: the best plane of an N-gon.
        double nx = 0, ny = 0, nz = 0, cx = 0, cy = 0, cz = 0;
        for (int i = 0; i < indices.Length; i++)
        {
            Vec3D a = Position(lod, indices[i]);
            Vec3D b = Position(lod, indices[(i + 1) % indices.Length]);
            nx += (a.Y - b.Y) * (a.Z + b.Z);
            ny += (a.Z - b.Z) * (a.X + b.X);
            nz += (a.X - b.X) * (a.Y + b.Y);
            cx += a.X; cy += a.Y; cz += a.Z;
        }

        Vec3D n = new Vec3D(nx, ny, nz);
        double length = n.Length;
        if (length == 0.0)
        {
            return 0.0;
        }

        n /= length;
        Vec3D c = new Vec3D(cx, cy, cz) / indices.Length;
        double worst = 0.0;
        foreach (int index in indices)
        {
            worst = Math.Max(worst, Math.Abs((Position(lod, index) - c).Dot(n)));
        }

        return worst;
    }
}

/// <summary>
/// Precise gunnery — does a bullet's swept segment cross an aircraft's model?  A pure function: no
/// state, no allocation per call.
/// </summary>
/// <remarks>
/// <para>
/// The test, in order: make the segment victim-relative (subtract the pose position from both ends,
/// and the victim's whole displacement over the step from the <c>to</c> end — the bullet's motion
/// RELATIVE to the victim); rotate into the body frame with the renderer's own
/// <see cref="BodyFrame"/> (<c>Basis3.FromEuler</c> to the bit); divide by the world scale; reject on
/// the LOD's vertex AABB grown by the radius; then test every fan triangle of every polygon, both
/// sides.  With <c>radius &gt; 0</c> the bullet is a capsule: a segment whose closest distance to a
/// polygon (interior or edge) is at most the radius also hits, at the parameter of closest approach.
/// The smallest <c>t</c> wins.
/// </para>
/// </remarks>
public static class MeshHitTester
{
    /// <summary>
    /// Two crossings whose parameters differ by no more than this are the SAME crossing: the shipped
    /// meshes double-side a surface with two coplanar records wound both ways (P-51 64/65), and the
    /// lower record index wins, so the answer does not flip with the pose's rounding.
    /// </summary>
    public const double TieTolerance = 1e-9;

    private static readonly ConditionalWeakTable<MeshLod, MeshHitModel> Cache = new();
    private static readonly ConditionalWeakTable<MeshModel, MeshHitModel> ClassCache = new();
    private static readonly ConditionalWeakTable<MeshModel, MeshHitModel> LegacyClassCache = new();
    private static readonly ConditionalWeakTable<MeshModel, MeshHitModel> ConditionedClassCache = new();

    /// <summary>
    /// How far past the entry (model units) a crossing must lie to be the EXIT: a coplanar twin record (the shipped
    /// double-siding, P-51 64/65) crosses at the entry's own parameter and is the same surface, not the far side.
    /// </summary>
    public const double ExitSkipModelUnits = 1e-3;

    /// <summary>The CLASS hit model (<see cref="MeshHitModel.ForClass"/>, plume and propeller discs excluded), cached per mesh.</summary>
    /// <param name="mesh">The class's mesh from an unconditioned library.</param>
    public static MeshHitModel ModelFor(MeshModel mesh) => ModelFor(mesh, HitModelLaw.PropellersExcluded);

    /// <summary>The CLASS hit model under a hit-model law, cached per mesh and law.</summary>
    /// <param name="mesh">The class's mesh from an unconditioned library.</param>
    /// <param name="law">Whether the propeller discs are surfaces.</param>
    public static MeshHitModel ModelFor(MeshModel mesh, HitModelLaw law)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return law switch
        {
            HitModelLaw.PropellersAsSurfaces => LegacyClassCache.GetValue(mesh, static m => MeshHitModel.ForClass(m, HitModelLaw.PropellersAsSurfaces)),
            // The last-exit law hits the same conditioned geometry as InflatedCriticalPath (it changes where a path ENDS, not the
            // model).
            HitModelLaw.InflatedCriticalPath or HitModelLaw.InflatedCriticalPathLastExit
                => ConditionedClassCache.GetValue(mesh, static m => MeshHitModel.ForClass(m, HitModelLaw.InflatedCriticalPath)),
            _ => ClassCache.GetValue(mesh, static m => MeshHitModel.ForClass(m, HitModelLaw.PropellersExcluded)),
        };
    }

    /// <summary>Tests a swept segment against a class (its hit model — densest LOD, shipped, plume excluded — cached).</summary>
    /// <param name="mesh">The class's mesh from an unconditioned library.</param>
    /// <param name="pose">The victim's pose at the start of the step.</param>
    /// <param name="from">The bullet's position at the start of the step, world units.</param>
    /// <param name="to">The bullet's position at the end of the step, world units.</param>
    /// <param name="victimDisplacement">The victim's own motion over the step, world units.</param>
    /// <param name="radius">The bullet's radius, world units; 0 = a point.</param>
    /// <param name="hit">The nearest crossing, when there is one.</param>
    /// <returns>Whether the segment crosses (or, with a radius, grazes) the model.</returns>
    public static bool TryCross(
        MeshModel mesh, in BodyPose pose, Vec3D from, Vec3D to, Vec3D victimDisplacement,
        double radius, out MeshCrossing hit) =>
        TryCross(ModelFor(mesh), in pose, from, to, victimDisplacement, radius, out hit);

    /// <summary>The RAW hit model of a LOD at a scale (every polygon, nothing excluded), cached per LOD.</summary>
    /// <param name="lod">The SHIPPED LOD (see <see cref="MeshHitModel"/>).</param>
    /// <param name="worldScale">World units per model unit.</param>
    public static MeshHitModel ModelFor(MeshLod lod, double worldScale)
    {
        ArgumentNullException.ThrowIfNull(lod);
        if (Cache.TryGetValue(lod, out MeshHitModel? cached) && cached.WorldScale == worldScale)
        {
            return cached;   // the hot path: no closure, no allocation
        }

        MeshHitModel built = new MeshHitModel(lod, worldScale);
        Cache.AddOrUpdate(lod, built);
        return built;
    }

    /// <summary>Tests a swept segment against a LOD (its hit model is built once and cached).</summary>
    /// <param name="lod">The hit model: the class's densest LOD, shipped vertices.</param>
    /// <param name="worldScale">World units per model unit (<see cref="MeshModel.WorldScale"/>).</param>
    /// <param name="pose">The victim's pose at the start of the step.</param>
    /// <param name="from">The bullet's position at the start of the step, world units.</param>
    /// <param name="to">The bullet's position at the end of the step, world units.</param>
    /// <param name="victimDisplacement">The victim's own motion over the step, world units.</param>
    /// <param name="radius">The bullet's radius, world units; 0 = a point.</param>
    /// <param name="hit">The nearest crossing, when there is one.</param>
    /// <returns>Whether the segment crosses (or, with a radius, grazes) the model.</returns>
    public static bool TryCross(
        MeshLod lod, double worldScale, in BodyPose pose, Vec3D from, Vec3D to, Vec3D victimDisplacement,
        double radius, out MeshCrossing hit) =>
        TryCross(ModelFor(lod, worldScale), in pose, from, to, victimDisplacement, radius, out hit);

    /// <summary>Tests a swept segment against a prepared hit model.</summary>
    /// <param name="model">The hit model.</param>
    /// <param name="pose">The victim's pose at the start of the step.</param>
    /// <param name="from">The bullet's position at the start of the step, world units.</param>
    /// <param name="to">The bullet's position at the end of the step, world units.</param>
    /// <param name="victimDisplacement">The victim's own motion over the step, world units.</param>
    /// <param name="radius">The bullet's radius, world units; 0 = a point.</param>
    /// <param name="hit">The nearest crossing, when there is one.</param>
    /// <param name="modelScale">
    /// The <c>model-scale</c> factor (<see cref="Model.World.ModelScale"/>): the model is posed at <c>WorldScale ×
    /// modelScale</c> about the pose's origin (the caller moves that origin to the class's ground-contact pivot,
    /// <c>GunneryModule.PivotPose</c>), so the crossing's <see cref="MeshCrossing.ModelPoint"/> (and every hit
    /// region, which lives in model units) is unchanged by the knob while its world point and graze distance follow
    /// the drawn size.  1 (the default) is the shipped size, bit for bit.
    /// </param>
    /// <returns>Whether the segment crosses (or, with a radius, grazes) the model.</returns>
    public static bool TryCross(
        MeshHitModel model, in BodyPose pose, Vec3D from, Vec3D to, Vec3D victimDisplacement,
        double radius, out MeshCrossing hit, double modelScale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(model);
        hit = default;
        if (!(radius >= 0.0))
        {
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "must be ≥ 0");
        }

        double scale = PosedScale(model, modelScale);
        BodyFrame frame = pose.Frame;
        Vec3D a = frame.ToLocal(from - pose.Position) / scale;
        Vec3D b = frame.ToLocal(to - victimDisplacement - pose.Position) / scale;
        double r = radius / scale;
        Vec3D grow = new Vec3D(r, r, r);
        if (!SegmentTouchesBox(a, b, model.Min - grow, model.Max + grow))
        {
            return false;
        }

        Vec3D d = b - a;
        ReadOnlySpan<double> tris = model.Triangles;
        double bestT = double.PositiveInfinity, bestDistance = 0.0;
        int bestTriangle = -1;
        Vec3D bestPoint = default;
        for (int i = 0; i < model.TriangleCount; i++)
        {
            int o = i * 9;
            Vec3D v0 = new Vec3D(tris[o], tris[o + 1], tris[o + 2]);
            Vec3D v1 = new Vec3D(tris[o + 3], tris[o + 4], tris[o + 5]);
            Vec3D v2 = new Vec3D(tris[o + 6], tris[o + 7], tris[o + 8]);

            if (SegmentCrossesTriangle(a, d, v0, v1, v2, out double t, out Vec3D point))
            {
                if (Better(t, i))
                {
                    (bestT, bestDistance, bestTriangle, bestPoint) = (t, 0.0, i, point);
                }

                continue;
            }

            if (r > 0.0)
            {
                double distance = SegmentTriangleDistance(a, b, v0, v1, v2, out double tc, out Vec3D onTriangle);
                if (distance <= r && Better(tc, i))
                {
                    (bestT, bestDistance, bestTriangle, bestPoint) = (tc, distance, i, onTriangle);
                }
            }
        }

        if (bestTriangle < 0)
        {
            return false;
        }

        bool Better(double candidate, int triangle) =>
            bestTriangle < 0
            || candidate < bestT - TieTolerance
            || (candidate <= bestT + TieTolerance
                && model.TriangleRecord(triangle) < model.TriangleRecord(bestTriangle));

        Vec3D world = pose.Position + (victimDisplacement * bestT) + frame.ToWorld(bestPoint * scale);
        hit = new MeshCrossing(
            bestT,
            model.TriangleRecord(bestTriangle),
            model.TriangleFan(bestTriangle),
            bestPoint,
            world,
            bestDistance * scale);
        return true;
    }

    /// <summary>
    /// The round's path INSIDE the model after an entry crossing: from the entry parameter to the next TRUE crossing
    /// of the same model farther along the step (the exit, at least <see cref="ExitSkipModelUnits"/> past the entry),
    /// or to the step's end when there is none (the round ends the step inside the aircraft).
    /// </summary>
    /// <param name="model">The hit model the entry was found on.</param>
    /// <param name="pose">The victim's pose (as for the entry).</param>
    /// <param name="from">The bullet's step start, world units.</param>
    /// <param name="to">Its step end.</param>
    /// <param name="victimDisplacement">The victim's motion over the step.</param>
    /// <param name="entry">The entry crossing (<see cref="TryCross(MeshHitModel, in BodyPose, Vec3D, Vec3D, Vec3D, double, out MeshCrossing, double)"/>).</param>
    /// <param name="modelScale">the <c>model-scale</c> factor the entry was found at (1 = shipped size).</param>
    /// <param name="lastExit">the exit is the LAST true crossing on the remaining segment (the last-exit law), not
    /// the next.</param>
    /// <returns>
    /// The inside path in MODEL space (the frame of <see cref="MeshCrossing.ModelPoint"/> and the hit regions).  A capsule
    /// GRAZE never entered: its path is the single point of closest approach on the surface (length 0).
    /// </returns>
    public static InsidePath PathInside(
        MeshHitModel model, in BodyPose pose, Vec3D from, Vec3D to, Vec3D victimDisplacement, in MeshCrossing entry,
        double modelScale = 1.0, bool lastExit = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (entry.Grazed)
        {
            return new InsidePath(entry.ModelPoint, entry.ModelPoint, entry.T, entry.T, Exited: false, Grazed: true, 0.0);
        }

        double scale = PosedScale(model, modelScale);
        BodyFrame frame = pose.Frame;
        Vec3D a = frame.ToLocal(from - pose.Position) / scale;
        Vec3D b = frame.ToLocal(to - victimDisplacement - pose.Position) / scale;
        Vec3D d = b - a;
        double length = d.Length;
        double skip = length > 0.0 ? ExitSkipModelUnits / length : 1.0;
        double floor = entry.T + skip;
        double exitT = double.PositiveInfinity;
        ReadOnlySpan<double> tris = model.Triangles;
        for (int i = 0; i < model.ExitTriangleCount; i++)   // the entry-only safety net never ends a path
        {
            int o = i * 9;
            Vec3D v0 = new Vec3D(tris[o], tris[o + 1], tris[o + 2]);
            Vec3D v1 = new Vec3D(tris[o + 3], tris[o + 4], tris[o + 5]);
            Vec3D v2 = new Vec3D(tris[o + 6], tris[o + 7], tris[o + 8]);
            if (SegmentCrossesTriangle(a, d, v0, v1, v2, out double t, out _) && t > floor)
            {
                // Under the last-exit law the exit is the LAST crossing on the remaining segment (max t ≤ 1, the
                // triangle test already bounds t to the segment); InflatedCriticalPath keeps the next one (min t).
                if (lastExit)
                {
                    if (!double.IsFinite(exitT) || t > exitT)
                    {
                        exitT = t;
                    }
                }
                else if (t < exitT)
                {
                    exitT = t;
                }
            }
        }

        bool exited = exitT <= 1.0;
        double end = exited ? exitT : 1.0;
        Vec3D p0 = a + (d * entry.T);
        Vec3D p1 = a + (d * end);
        return new InsidePath(p0, p1, entry.T, end, exited, Grazed: false, (end - entry.T) * length * scale);
    }

    /// <summary>
    /// World units per model unit as posed: the model's own scale, times the <c>model-scale</c> factor unless it is
    /// exactly 1 (then no arithmetic at all — the default computation is unchanged).
    /// </summary>
    /// <param name="model">The hit model.</param>
    /// <param name="modelScale">The factor (must be &gt; 0).</param>
    public static double PosedScale(MeshHitModel model, double modelScale)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!(modelScale > 0.0) || double.IsInfinity(modelScale))
        {
            throw new ArgumentOutOfRangeException(nameof(modelScale), modelScale, "must be > 0 and finite");
        }

        return modelScale == 1.0 ? model.WorldScale : model.WorldScale * modelScale;
    }

    /// <summary>Slab test: does the segment <paramref name="a"/>→<paramref name="b"/> touch the box?</summary>
    public static bool SegmentTouchesBox(Vec3D a, Vec3D b, Vec3D min, Vec3D max)
    {
        double t0 = 0.0, t1 = 1.0;
        return Slab(a.X, b.X - a.X, min.X, max.X, ref t0, ref t1)
               && Slab(a.Y, b.Y - a.Y, min.Y, max.Y, ref t0, ref t1)
               && Slab(a.Z, b.Z - a.Z, min.Z, max.Z, ref t0, ref t1);
    }

    private static bool Slab(double origin, double delta, double min, double max, ref double t0, ref double t1)
    {
        if (delta == 0.0)
        {
            return origin >= min && origin <= max;
        }

        double ta = (min - origin) / delta, tb = (max - origin) / delta;
        if (ta > tb)
        {
            (ta, tb) = (tb, ta);
        }

        t0 = Math.Max(t0, ta);
        t1 = Math.Min(t1, tb);
        return t0 <= t1;
    }

    /// <summary>
    /// Möller–Trumbore, both sides, edges inclusive: does <c>a + t·d</c>, <c>t ∈ [0,1]</c>, pass through the triangle?
    /// A segment lying IN the triangle's plane does not cross it (the capsule branch still sees it at distance 0).
    /// </summary>
    public static bool SegmentCrossesTriangle(Vec3D a, Vec3D d, Vec3D v0, Vec3D v1, Vec3D v2, out double t, out Vec3D point)
    {
        t = 0.0;
        point = default;
        Vec3D e1 = v1 - v0, e2 = v2 - v0;
        Vec3D p = d.Cross(e2);
        double det = e1.Dot(p);
        double guard = 1e-12 * d.Length * e1.Cross(e2).Length;
        if (Math.Abs(det) <= guard || det == 0.0)
        {
            return false;
        }

        double inv = 1.0 / det;
        Vec3D s = a - v0;
        double u = s.Dot(p) * inv;
        if (u < 0.0 || u > 1.0)
        {
            return false;
        }

        Vec3D q = s.Cross(e1);
        double v = d.Dot(q) * inv;
        if (v < 0.0 || u + v > 1.0)
        {
            return false;
        }

        t = e2.Dot(q) * inv;
        if (t < 0.0 || t > 1.0)
        {
            return false;
        }

        point = v0 + (e1 * u) + (e2 * v);
        return true;
    }

    /// <summary>
    /// Closest distance between a segment that does NOT cross the triangle and the triangle, with the
    /// segment parameter and the triangle point of closest approach (ties: the smaller parameter).
    /// </summary>
    public static double SegmentTriangleDistance(Vec3D a, Vec3D b, Vec3D v0, Vec3D v1, Vec3D v2, out double t, out Vec3D onTriangle)
    {
        Vec3D pa = ClosestPointOnTriangle(a, v0, v1, v2);
        double best = (a - pa).LengthSquared;
        t = 0.0;
        onTriangle = pa;

        Consider(v0, v1, a, b, ref best, ref t, ref onTriangle);
        Consider(v1, v2, a, b, ref best, ref t, ref onTriangle);
        Consider(v2, v0, a, b, ref best, ref t, ref onTriangle);

        Vec3D pb = ClosestPointOnTriangle(b, v0, v1, v2);
        double db = (b - pb).LengthSquared;
        if (db < best)
        {
            (best, t, onTriangle) = (db, 1.0, pb);
        }

        return Math.Sqrt(best);

        static void Consider(Vec3D e0, Vec3D e1, Vec3D a, Vec3D b, ref double best, ref double t, ref Vec3D onTriangle)
        {
            double squared = ClosestSegmentSegment(a, b, e0, e1, out double s, out Vec3D onEdge);
            if (squared < best || (squared == best && s < t))
            {
                (best, t, onTriangle) = (squared, s, onEdge);
            }
        }
    }

    /// <summary>Ericson 5.1.5 — the closest point of a triangle to a point.</summary>
    public static Vec3D ClosestPointOnTriangle(Vec3D p, Vec3D a, Vec3D b, Vec3D c)
    {
        Vec3D ab = b - a, ac = c - a, ap = p - a;
        double d1 = ab.Dot(ap), d2 = ac.Dot(ap);
        if (d1 <= 0.0 && d2 <= 0.0)
        {
            return a;
        }

        Vec3D bp = p - b;
        double d3 = ab.Dot(bp), d4 = ac.Dot(bp);
        if (d3 >= 0.0 && d4 <= d3)
        {
            return b;
        }

        double vc = (d1 * d4) - (d3 * d2);
        if (vc <= 0.0 && d1 >= 0.0 && d3 <= 0.0)
        {
            return a + (ab * (d1 / (d1 - d3)));
        }

        Vec3D cp = p - c;
        double d5 = ab.Dot(cp), d6 = ac.Dot(cp);
        if (d6 >= 0.0 && d5 <= d6)
        {
            return c;
        }

        double vb = (d5 * d2) - (d1 * d6);
        if (vb <= 0.0 && d2 >= 0.0 && d6 <= 0.0)
        {
            return a + (ac * (d2 / (d2 - d6)));
        }

        double va = (d3 * d6) - (d5 * d4);
        if (va <= 0.0 && (d4 - d3) >= 0.0 && (d5 - d6) >= 0.0)
        {
            return b + ((c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))));
        }

        double denom = 1.0 / (va + vb + vc);
        return a + (ab * (vb * denom)) + (ac * (vc * denom));
    }

    /// <summary>
    /// Ericson 5.1.9 — the squared closest distance between segments <c>p1→q1</c> and <c>p2→q2</c>,
    /// with the first segment's parameter <paramref name="s"/> and the point on the second.
    /// </summary>
    public static double ClosestSegmentSegment(Vec3D p1, Vec3D q1, Vec3D p2, Vec3D q2, out double s, out Vec3D onSecond)
    {
        Vec3D d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
        double a = d1.Dot(d1), e = d2.Dot(d2), f = d2.Dot(r);
        double t;
        if (a == 0.0 && e == 0.0)
        {
            s = 0.0;
            onSecond = p2;
            return r.LengthSquared;
        }

        if (a == 0.0)
        {
            s = 0.0;
            t = Math.Clamp(f / e, 0.0, 1.0);
        }
        else
        {
            double c = d1.Dot(r);
            if (e == 0.0)
            {
                t = 0.0;
                s = Math.Clamp(-c / a, 0.0, 1.0);
            }
            else
            {
                double b = d1.Dot(d2);
                double denom = (a * e) - (b * b);
                s = denom > 0.0 ? Math.Clamp(((b * f) - (c * e)) / denom, 0.0, 1.0) : 0.0;
                t = ((b * s) + f) / e;
                if (t < 0.0)
                {
                    t = 0.0;
                    s = Math.Clamp(-c / a, 0.0, 1.0);
                }
                else if (t > 1.0)
                {
                    t = 1.0;
                    s = Math.Clamp((b - c) / a, 0.0, 1.0);
                }
            }
        }

        Vec3D c1 = p1 + (d1 * s);
        onSecond = p2 + (d2 * t);
        return (c1 - onSecond).LengthSquared;
    }
}
