namespace CYAC.Port.Core.Model.World;

/// <summary>
/// Which polygon records of an aeroplane's densest LOD are its PROPELLER DISCS: the 50 %
/// checkerboard (<see cref="MeshFace.Stipple"/> <c>0xA5</c>) hexagon the 1991 artist drew across the front of each
/// engine to stand for the spinning blades.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the hit model needs a table.</b>  A spinning propeller disc is mostly air: a
/// round through it passes and strikes whatever lies behind (from astern the cowl and the fuselage, head-on the
/// spinner and the engine).  The disc polygons are larger than the fuselage cross-section on every single-engine
/// fighter, so as hit surfaces they would catch 67–93 % of all astern shots.  They are therefore left out of
/// the hit model exactly as the afterburner plume is (<see cref="FlameLeaves"/>), when the session's hit-model law
/// says so (<c>Sim.Gunnery.HitModelLaw</c>).
/// </para>
/// <para>
/// <b>Which records.</b>  Across the densest LOD of all 18 meshed classes there are only THREE kinds of stippled
/// (non-solid) polygon: the afterburner plume (MiG-21 records 60–61, F-4 55–58 — <see cref="FlameLeaves"/>), and the
/// propeller discs below — each a 6-vertex hexagon, stipple <c>0xA5</c>, colour 15, flat tag <c>0x00</c>, lying in
/// ONE plane <c>z = const</c> at the very front of its engine (the generator's front-10 %-of-length zone for the
/// single-engine classes; the nacelle fronts for the twins and the B-17).  No canopy glass is stippled in a densest
/// LOD.  Two propeller classes carry NO disc: the L-5 (its nose is a solid black 8×4 face, record 3) and the B-29
/// (its four nacelle fronts are solid black cowl faces, records 42/43, 49/50, 56/57, 68/69, the nacelle's own
/// cross-section — the cowl, an engine surface, kept).
/// </para>
/// </remarks>
public static class PropellerDiscs
{
    /// <summary>The propeller-disc records of each mesh's DENSEST LOD, by basename (record index into <see cref="MeshLod.Faces"/>).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<int>> Rules { get; } =
        new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase)
        {
            // hexagon x ±21, y ±18 at z 36 (spinner tip z 44); paint leaf 0x45330.
            ["p51"] = [74],

            // hexagon x ±18, y −14..28 at z 67 (the nose); leaf 0x3A60D.
            ["p47"] = [38],

            // hexagon x ±21, y −18..30 at z 33; leaf 0x42F6B.
            ["fw190"] = [79],

            // hexagon x ±17, y −19..20 at z 34; leaf 0x43B85.
            ["me109"] = [37],

            // hexagon x ±21, y ±18 at z 36; leaf 0x3B561.
            ["yak9"] = [41],

            // left disc x −49..−14 at z 60 (leaf 0x390A8), right disc x 14..49 at z 60 (leaf 0x3904A).
            ["me110"] = [42, 60],

            // outer right x 34..51 / outer left x −51..−34 at z 49 (leaves 0x46AC4 / 0x46B34); inner right x 11..28 /
            // inner left x −28..−11 at z 52 (leaves 0x46AB5 / 0x46B25) — scale 2, so 34..51 model = 68..102 ft.
            ["b17"] = [72, 73, 74, 75],
        };

    /// <summary>The disc records of a mesh, or an empty list.</summary>
    /// <param name="basename">The mesh basename, or null.</param>
    public static IReadOnlyList<int> Of(string? basename) =>
        basename is not null && Rules.TryGetValue(basename, out IReadOnlyList<int>? records) ? records : [];
}
