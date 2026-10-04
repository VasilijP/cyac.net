using System.Runtime.CompilerServices;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.World;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the hit model's OWN asset conditioning (<see cref="HitModelLaw.InflatedCriticalPath"/>): the
/// shipped records with the port's <see cref="SheetInflation"/> at the FIXED
/// <see cref="SheetInflationOptions.Default"/>, so a wing presents its NACA section edge-on instead of a
/// zero-thickness sheet (without it, the P-51's astern silhouette is 3.1 % once the propeller disc is excluded).
/// </summary>
/// <remarks>
/// <para>
/// <b>Setting-independent by construction.</b>  The render library is built from the host's settings
/// (<c>--no-sheet-inflate</c>, <c>--sheet-thickness</c>, markings mode, the decal lift, the weld); this conditioning is a
/// constant the module owns and builds its OWN <see cref="MeshLibrary"/> with, so no render setting can move a hit.
/// </para>
/// <para>
/// <b>The conditioning.</b>
/// <list type="bullet">
/// <item><b>Thickness</b>: <see cref="SheetInflationOptions.Default"/> exactly (wing τ root/tip 0.12/0.08, tail 0.09/0.06,
/// fin 0.08/0.05, slab ½t 0.08 of the smaller extent, stations 0/0.08/0.3/0.6/1); <see cref="SheetInflationOptions.Overrides"/>
/// is empty today, and a future per-class override WOULD apply here too (it is model knowledge, not a render taste).</item>
/// <item><b>Markings out of the conditioned surface</b> (<see cref="MarkingsMode.Off"/>): every record the
/// <see cref="DecalConditioning"/> census finds lying on a larger coplanar polygon is emptied BEFORE inflation.  Kept, the
/// inflation would clone a marking onto each skin through its own sub-division, whose fan triangles do not coincide with
/// the skin's (the section is curved between stations) and sit a lift (0.1 unit) above it — a marking could then be the
/// entry and the skin under it the "exit" a hair later.  But dropping them loses area where a marking reaches past its base
/// (measured: P-51 72 half-unit cells abeam, F-4 101, L-5 110), so they come back through the safety net below.</item>
/// <item><b>The safety net</b> (<see cref="MeshHitModel"/>'s <c>shippedCounterpart</c>): every SHIPPED polygon record the
/// conditioning changed — a sheet inflated in place, a marking hidden — is added back exactly as it shipped, as an
/// ENTRY-ONLY surface: a round can strike it, but it never ends a path inside (<see cref="MeshHitModel.ExitTriangleCount"/>).
/// From outside the inflated skin is met first (the shipped sheet is its mid-plane), so the net only matters where the
/// conditioned surface presents LESS than the original: the inflation drops pieces whose section is zero at every vertex,
/// and on the MiG-21 fin (records 18/19/32/33) and the L-5 that is most of the sheet (measured: MiG-21 803 half-unit cells
/// abeam, L-5 341, a few elsewhere — the render library shows the same holes).  With the net
/// the hit model never presents less than the shipped model from any direction (a test checks it).</item>
/// <item><b>No decal lift</b> (0): render-only depth offsets; with the markings gone it would lift nothing anyway.</item>
/// <item><b>No vertex weld</b> (0): the weld moves a shipped vertex by one model unit to close a hairline seam
/// (P-51 canopy corner, Yak-9 nose pair) — a render fix far below the bullet's capsule radius; off keeps every shipped
/// vertex where the bytes put it, and the inflation reads the shipped nodes.</item>
/// <item>The propeller discs and the afterburner plume stay excluded (<see cref="MeshHitModel.ForClass"/>):
/// neither is a sheet the inflation touches (stippled records are never sheet sources, and the disc is Z-facing), which
/// a test checks record by record.</item>
/// </list>
/// </para>
/// <para>
/// <b>Determinism.</b>  The inflation is arithmetic on the shipped integer vertices with these fixed options: + − × ÷,
/// <see cref="Math.Sqrt"/> (IEEE 754 correctly rounded, identical on every platform), <see cref="Math.Abs"/>,
/// <see cref="Math.Min"/>/<see cref="Math.Max"/>/<see cref="Math.Clamp"/>, <see cref="Math.Sign"/> and <see cref="Math.Round"/>
/// (the vertex-dedup key) — no transcendental (no Sin/Cos/Pow/Exp/Log), so the conditioned hit model is the same bits on
/// every platform; the iteration orders are list/array orders or int-keyed hash sets filled in a fixed order.
/// A test builds it twice from two fresh libraries and compares every triangle bit for bit.
/// </para>
/// <para>
/// <b>The tag.</b>  <see cref="MeshHitModel"/> refuses a LOD with a refined vertex layer unless THIS class built it:
/// <see cref="Mesh"/> registers every LOD of a mesh its own library built, and a render-library LOD stays refused.
/// </para>
/// </remarks>
public static class HitModelConditioning
{
    private static readonly ConditionalWeakTable<MeshLod, MeshLod> Owned = new();          // conditioned LOD → its shipped LOD
    private static readonly ConditionalWeakTable<MeshLibrary, MeshLibrary> Shipped = new();  // conditioned library → a shipped one

    /// <summary>The conditioning (fixed; see the remarks).</summary>
    public static MeshConditioning Conditioning { get; } = new(
        DecalLiftModelUnits: 0.0,
        Sheets: SheetInflationOptions.Default,
        Markings: MarkingsMode.Off,
        MarkingLibrary: null,
        VertexWeldModelUnits: 0.0);

    /// <summary>A library over a tree that builds with <see cref="Conditioning"/>.</summary>
    /// <param name="tree">The transformed tree.</param>
    public static MeshLibrary CreateLibrary(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        MeshLibrary library = new MeshLibrary(tree, Conditioning);
        Shipped.AddOrUpdate(library, new MeshLibrary(tree, MeshConditioning.None));
        return library;
    }

    /// <summary>The conditioned mesh of a basename from a library this class created, its LODs tagged as the hit model's own.</summary>
    /// <param name="library">A library from <see cref="CreateLibrary"/>.</param>
    /// <param name="basename">The mesh basename.</param>
    /// <returns>The mesh, or null when the tree carries none.</returns>
    /// <exception cref="ArgumentException">The library builds with another conditioning.</exception>
    public static MeshModel? Mesh(MeshLibrary library, string? basename)
    {
        ArgumentNullException.ThrowIfNull(library);
        if (!library.Conditioning.Equals(Conditioning) || !Shipped.TryGetValue(library, out MeshLibrary? shipped))
        {
            throw new ArgumentException("the hit model's conditioned meshes come from HitModelConditioning.CreateLibrary", nameof(library));
        }

        MeshModel? mesh = library.TryGet(basename);
        if (mesh is not null)
        {
            MeshModel plain = shipped.Get(mesh.Basename);
            foreach (MeshLod lod in mesh.Lods)
            {
                MeshLod twin = plain.Lods.First(l => l.Index == lod.Index);
                Owned.AddOrUpdate(lod, twin);
            }
        }

        return mesh;
    }

    /// <summary>Whether a LOD was built by this conditioning (and may carry a refined vertex layer in a hit model).</summary>
    /// <param name="lod">The LOD.</param>
    public static bool Owns(MeshLod lod) => lod is not null && Owned.TryGetValue(lod, out _);

    /// <summary>The SHIPPED LOD a conditioned LOD was built from (the safety net's source), or null when not owned.</summary>
    /// <param name="lod">A conditioned LOD.</param>
    public static MeshLod? ShippedOf(MeshLod lod) => lod is not null && Owned.TryGetValue(lod, out MeshLod? twin) ? twin : null;
}
