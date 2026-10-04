using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.World;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — what the module needs from the data tree, built ONCE per run: the real-gun table, the
/// engagement prototype names (the table's keys for an AI shooter) and the HIT MESHES — every class record's shipped
/// mesh from an UN-CONDITIONED <see cref="MeshLibrary"/> (the renderer's conditioned library refuses all eight census
/// aircraft, and render enhancements must never move a hit).
/// </summary>
public sealed class GunneryWorld
{
    private readonly Dictionary<ushort, string> _classMeshNames;
    private readonly Dictionary<ushort, MeshModel?> _hitMeshes = [];
    private readonly Lazy<MeshLibrary>? _library;
    private readonly Dictionary<ushort, MeshModel?> _conditionedHitMeshes = [];
    private readonly Lazy<MeshLibrary>? _conditionedLibrary;

    /// <summary>Builds the world over explicit parts (tests).</summary>
    /// <param name="table">The gun table.</param>
    /// <param name="prototypeNames">Engagement prototype DGROUP offset → name.</param>
    /// <param name="hitMeshes">Class record DGROUP offset → hit mesh.</param>
    /// <param name="conditionedHitMeshes">
    /// Class record → the mesh from <see cref="HitModelConditioning.Mesh"/>, for the
    /// <see cref="HitModelLaw.InflatedCriticalPath"/> law; null = none (that law then finds no hit mesh: bullets
    /// pass).
    /// </param>
    public GunneryWorld(
        GunneryTable table,
        IReadOnlyDictionary<ushort, string> prototypeNames,
        IReadOnlyDictionary<ushort, MeshModel> hitMeshes,
        IReadOnlyDictionary<ushort, MeshModel>? conditionedHitMeshes = null)
    {
        ArgumentNullException.ThrowIfNull(hitMeshes);
        foreach ((ushort classRef, MeshModel mesh) in conditionedHitMeshes ?? new Dictionary<ushort, MeshModel>())
        {
            _conditionedHitMeshes[classRef] = mesh;
        }

        Table = table ?? throw new ArgumentNullException(nameof(table));
        PrototypeNames = prototypeNames ?? throw new ArgumentNullException(nameof(prototypeNames));
        _classMeshNames = [];
        foreach ((ushort classRef, MeshModel mesh) in hitMeshes)
        {
            _hitMeshes[classRef] = mesh;
        }
    }

    private GunneryWorld(
        GunneryTable table, IReadOnlyDictionary<ushort, string> prototypeNames, Dictionary<ushort, string> classMeshNames,
        Lazy<MeshLibrary> library, Lazy<MeshLibrary> conditionedLibrary)
    {
        Table = table;
        PrototypeNames = prototypeNames;
        _classMeshNames = classMeshNames;
        _library = library;
        _conditionedLibrary = conditionedLibrary;
    }

    /// <summary>The real-gun table.</summary>
    public GunneryTable Table { get; }

    /// <summary>The internal hit regions and their damage law (<c>hit_regions.json</c>; tests may
    /// substitute).</summary>
    public HitRegionTable Regions
    {
        get => _regions ??= HitRegionTable.Default;
        init => _regions = value;
    }

    private HitRegionTable? _regions;

    /// <summary>Engagement prototype DGROUP offset → name (<c>data/exe/tables/engagement.json</c>).</summary>
    public IReadOnlyDictionary<ushort, string> PrototypeNames { get; }

    /// <summary>Builds the world from a data tree (the embedded gun table, the tree's prototypes and meshes).</summary>
    /// <param name="tree">The transformed data tree.</param>
    public static GunneryWorld FromTree(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Dictionary<ushort, string> prototypes = [];
        foreach (EngagementPrototypeDto prototype in tree.Engagement.Prototypes ?? [])
        {
            if (prototype.Name is { } name && prototype.Dgroup is { } dgroup)
            {
                prototypes[(ushort)PortHex.Parse(dgroup)] = name;
            }
        }

        // The same two maps the host's renderer resolves a pool object's class through.
        Dictionary<ushort, string> classes = [];
        if (ClassRegistry.IsLoaded)
        {
            foreach (ClassRecord record in ClassRegistry.Everything)
            {
                classes[(ushort)record.DgroupOffset] = record.Name;
            }
        }

        foreach ((string name, ExeMeshDocumentDto document) in tree.ExeMeshes)
        {
            if (document.Slot?.Dgroup is { } dgroup)
            {
                classes[(ushort)PortHex.Parse(dgroup)] = name;
            }
        }

        return new GunneryWorld(
            GunneryTable.Default, prototypes, classes,
            new Lazy<MeshLibrary>(() => new MeshLibrary(tree, MeshConditioning.None)),
            new Lazy<MeshLibrary>(() => HitModelConditioning.CreateLibrary(tree)));
    }

    private readonly Dictionary<string, CollisionScenery?> _scenery = new(StringComparer.Ordinal);

    /// <summary>
    /// A theater's solid scenery as collision volumes, built once per theater from the SHIPPED meshes (the same
    /// un-conditioned library the hit meshes come from); null for a world built over explicit parts (tests).
    /// </summary>
    /// <param name="theater">The <c>.W</c> container.</param>
    public CollisionScenery? SceneryFor(Model.Mission.MissionDefinition theater)
    {
        ArgumentNullException.ThrowIfNull(theater);
        lock (_scenery)
        {
            if (!_scenery.TryGetValue(theater.AssetName, out CollisionScenery? built))
            {
                built = _library is null ? null : CollisionScenery.FromTheater(theater, _library.Value);
                _scenery[theater.AssetName] = built;
            }

            return built;
        }
    }

    /// <summary>The SHIPPED mesh a class record is hit-tested on, or null (no mesh: the bullet passes through).</summary>
    /// <param name="classRef">The class record's DGROUP offset (a pool object's <c>+0x00</c>).</param>
    public MeshModel? HitMesh(ushort classRef)
    {
        if (_hitMeshes.TryGetValue(classRef, out MeshModel? cached))
        {
            return cached;
        }

        MeshModel? mesh = _library is not null && _classMeshNames.TryGetValue(classRef, out string? name)
            ? _library.Value.TryGet(name)
            : null;
        _hitMeshes[classRef] = mesh;
        return mesh;
    }

    /// <summary>
    /// The mesh a class record is hit-tested on under a hit-model law: the SHIPPED mesh
    /// (<see cref="HitMesh(ushort)"/>) for the propeller-surface and propeller-excluded laws, the module's own conditioned mesh
    /// (<see cref="HitModelConditioning"/>, never a render library's) for
    /// <see cref="HitModelLaw.InflatedCriticalPath"/>.
    /// </summary>
    /// <param name="classRef">The class record's DGROUP offset.</param>
    /// <param name="law">The hit-model law.</param>
    public MeshModel? HitMesh(ushort classRef, HitModelLaw law)
    {
        if (!law.UsesConditionedGeometry())
        {
            return HitMesh(classRef);
        }

        if (_conditionedHitMeshes.TryGetValue(classRef, out MeshModel? cached))
        {
            return cached;
        }

        MeshModel? mesh = _conditionedLibrary is not null && _classMeshNames.TryGetValue(classRef, out string? name)
            ? HitModelConditioning.Mesh(_conditionedLibrary.Value, name)
            : null;
        _conditionedHitMeshes[classRef] = mesh;
        return mesh;
    }
}
