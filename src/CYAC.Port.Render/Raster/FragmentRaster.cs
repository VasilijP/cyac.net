using System.Runtime.Intrinsics;
using CYAC.Port.Render.Pipeline;

namespace CYAC.Port.Render.Raster;

/// <summary>
/// The FRAGMENT RASTER: a per-tile fragment buffer with analytic area coverage, resolved
/// front-to-back per pixel.
/// </summary>
/// <remarks>
/// <para>
/// This is the HOW stage's rasteriser and the heart of the design (the only one: the depth-tested
/// painter <c>ScanRaster</c> and the <c>ITileRaster</c> seam between them retired).  A <c>Fill…</c>
/// call writes no pixel: it emits one FRAGMENT per pixel it touches, carrying the exact fraction of
/// that pixel's AREA the primitive covers (<see cref="TileCoverage"/>), the depth at the pixel's
/// CENTRE, a colour and a sort key.  <see cref="EndTile"/> then walks each pixel's fragments
/// front-to-back and composites coverage as alpha.
/// </para>
/// <para>
/// <b>Anti-aliasing and translucency become one operation.</b> An aircraft covering 3 % of a pixel
/// contributes 3 % of its colour and slides continuously as it moves (the anti-shimmer law, at its
/// strongest reading); a 25 % puff over it contributes 25 %; a puff behind an opaque wing
/// contributes nothing, because the wing's fragment is nearer. Super-sampling buys nothing against
/// it.
/// </para>
/// <para>
/// <b>The combine rules</b> ("the seam rule") decide what happens when several fragments of ONE
/// object land on one pixel:
/// </para>
/// <list type="bullet">
///   <item><description><see cref="CombineRule.Add"/> — a tessellated surface: CONSECUTIVE fragments
///   of the group form ONE layer whose coverage is the (clamped) SUM and whose colour is the
///   coverage-weighted mean.  Two abutting faces each covering half of an edge pixel give exactly 1,
///   so no background bleeds along a shared edge.  The run stops as soon as the sum reaches 1: a
///   full-coverage fragment simply wins, and nothing behind it inside the same instance is mixed in.
///   Consecutive is the right relation here — a fragment of another object at an intermediate depth
///   really does separate the two faces.</description></item>
///   <item><description><see cref="CombineRule.Max"/> — an overlap group (the seven-disc
///   <c>cloud</c>): the pixel takes the LARGEST coverage anywhere in the group and the front-most
///   member's colour, so the group is one layer however many of its parts overlap.  Here the
///   relation is the WHOLE pixel, not a run: the rule stands for "the original's single fixed
///   screen-space stipple mask", which does not care what depth another object happens to sit at.</description></item>
///   <item><description><see cref="CombineRule.Over"/> — different objects: ordinary front-to-back
///   compositing, which is where smoke accumulates.</description></item>
///   <item><description><see cref="CombineRule.Glow"/> — the tracer halo, whose own
///   <see cref="TracerHalo.Composite"/> is a RELATIVE lightening of what is already there and
///   therefore cannot be an alpha at all.  Glow fragments are applied last, back to front, over the
///   resolved colour, and are depth-tested against the opaque guard.</description></item>
/// </list>
/// <para>
/// <b>The opaque depth guard</b> is what bounds the memory: the nearest fragment that covers a pixel
/// completely records its key, and any later fragment sorting BEHIND that key is dropped at
/// insertion.  The output cannot change, because reaching such a fragment in the resolve would mean
/// passing the covering one first — and that one takes the accumulated alpha to 1, where the walk
/// stops.
/// </para>
/// <para>
/// <b>There are no depth biases.</b> They existed to break coplanar ties in a depth-buffered painter
/// (<c>SceneRenderer.LayerBiasPerPriority</c>, <c>EdgeBias</c>, <c>BackFacePenalty</c>,
/// <c>InfinityDepthBias</c>); the SORT KEY does that job with <see cref="DisplayPrimitive.Layer"/>,
/// <see cref="DisplayPrimitive.Priority"/> and <see cref="DisplayPrimitive.SubmissionIndex"/>.
/// </para>
/// <para>
/// <b>THE CONTRACT THAT MAKES TILING EXACT</b>: this class
/// rasterises in ABSOLUTE target coordinates and merely RESTRICTS its loops to the tile rectangle.
/// It never translates a vertex by the tile origin — an integer offset would change the
/// floating-point rounding of an edge crossing or a depth-plane evaluation and the picture would
/// then depend on the tile size — and no per-pixel quantity may be a function of anything
/// accumulated across pixels (which is why the coverage is a pure per-pixel clip-and-shoelace and
/// not a signed-area sweep).  The same law is why the retro dither indexes its matrix
/// by the absolute pixel.  It reads and writes only pixels inside the rectangle, so tiles need no
/// synchronisation on the target.
/// </para>
/// <para>
/// <b>The terminal background</b> is whatever the target pixel already holds — the horizon fill and
/// the analytic ground layer still paint before the display list, and the resolve composites onto
/// them (<c>C += (1 − A)·dst</c>).  Folding those into the list as
/// <see cref="DrawLayer.Background"/> fills comes later.
/// </para>
/// <para>
/// <b>One compositing law.</b>  The final write goes through <see cref="Blend.Over"/>, which the
/// analytic ground layer uses too, so a 50 % layer is the same colour wherever it is painted.
/// The fragment resolve accumulates in <c>double</c> and quantises once, at the end.
/// </para>
/// <para>
/// <b>The two looks</b> are frame-wide choices carried in <see cref="ResolveStyle"/> and applied to
/// the fragment's TWO independent terms, which is why the fragment carries them separately
/// (<see cref="Emit"/>):
/// </para>
/// <list type="bullet">
///   <item><description><see cref="ResolveStyle.Dither"/> quantises the TRANSLUCENCY alpha to 0/1
///   through an 8×8 screen-space ordered matrix at the host's own pixel pitch
///   (<see cref="OrderedDither"/>).  Every EDGE stays analytic; a 50 % record draws the
///   checkerboard its <c>0x5A</c> selector drew, a soft puff draws the classic radial gradient of
///   dots.</description></item>
///   <item><description><see cref="ResolveStyle.Edges"/> = <see cref="EdgeMode.Hard"/> quantises
///   the AREA term instead: 1 where the pixel's CENTRE is inside the primitive, 0 elsewhere.  With
///   the dither it is the full retro look.</description></item>
/// </list>
/// <para>
/// Every buffer is grow-only; a steady-state frame allocates nothing on any worker.
/// </para>
/// </remarks>
internal sealed class FragmentRaster
{
    /// <summary>How many segments the smallest polygonised disc gets.</summary>
    private const int MinDiscSegments = 8;

    /// <summary>And the largest — a cost guard, not an accuracy one.</summary>
    private const int MaxDiscSegments = 512;

    /// <summary>
    /// The largest radial error a polygonised disc may have, in target pixels: 1/16.
    /// </summary>
    private const double DiscRimTolerance = 1.0 / 16.0;

    /// <summary>How many bits of <see cref="Fragment.Meta"/> the overlap group occupies.</summary>
    private const int GroupBits = 28;

    /// <summary>The group's mask inside <see cref="Fragment.Meta"/>.</summary>
    private const int GroupMask = (1 << GroupBits) - 1;

    private readonly TileCoverage _coverage = new();

    private Fragment[] _pool = new Fragment[4096];
    private int _poolCount;

    private int[] _head = [];
    private int[] _length = [];

    // Per TILE COLUMN, the first and last row a fragment reached.  Outside that span the column
    // is the background and nothing else, so it is a Span.Fill of one colour per zone instead of
    // a per-pixel evaluation — which is what keeps a sky tile as cheap as a memset.
    private int[] _columnFirst = [];
    private int[] _columnLast = [];
    private ulong[] _guardKey = [];
    private float[] _guardDepth = [];

    // THE OPAQUE SPRITE SLOT.  A fully-covering, depth-writing sprite pixel is the nearest opaque
    // thing at its pixel more often than not (the bitmap explosion, 0.5 M pixels at 1080p and 2.2 M
    // at 4K, every one a fragment), and a fragment that is the guard itself needs no pool entry and
    // no list walk: it is the pixel's TERMINAL colour.  So such a pixel is written here — key +
    // colour — and the resolve composites the list's fragments in front of it (key < slot) over it,
    // exactly as it composites them over the background.  Pixels the slot serves alone never enter
    // Resolve at all.  Bit-identical to the list path by construction
    // (FragmentRasterTests.AnOpaqueSpriteThroughTheSlotMatchesTheListPath).
    private ulong[] _slotKey = [];
    private uint[] _slotColor = [];
    private int[] _spriteRows = [];

    // THE VOLUMETRIC ACCUMULATORS (AlphaMode.Volumetric): per tile pixel, the optical depth τ = Σ
    // σᵢ·Lᵢ of every ball the pixel's ray passes through (clipped at the pixel's opaque depth),
    // the τ-weighted colour sums, and the τ-weighted mid-chord depth that places the smoke layers
    // the resolve composites (front and back, see _nearest).  No fragment is stored.
    private TauCell[] _tau = [];

    // The NEAREST stored fragment's 1/z per tile pixel (0 = none): the depth the volumetric smoke
    // is SPLIT at.  An anti-aliased polygon edge covers its pixel partially, so it never sets the
    // opaque guard; a single smoke layer at a mean depth would sit in FRONT of the edge.  So the
    // chord's part in front of the nearest fragment goes to the FRONT layer and the rest to the
    // BACK layer, which the resolve places behind that fragment.
    // Translucent fragments drawn after the balls still see one layer.
    private float[] _nearest = [];

    // THE SPLAT BUFFER (SmokeRender.Splat): per tile a
    // grid of cells SmokeScale pixels wide, with a one-cell apron all round for the bilinear
    // upsample, indexed in ABSOLUTE cell coordinates so a cell straddling two tiles is the same
    // cell (and the same value) in both.  Each ball is a screen-space sprite composited front to
    // back into the cells it covers.  The touched rectangle is cleared in EndTile, like every other
    // per-tile datum.  For SIMD it is a STRUCTURE OF ARRAYS in float, ROW-major (a row of cells
    // is contiguous), padded by a lane group at the end so a masked 4-wide store never runs off
    // the array.
    private float[] _spTau = [];
    private float[] _spR = [];
    private float[] _spG = [];
    private float[] _spB = [];
    private float[] _spW = [];
    private float[] _spZ = [];
    private float[] _spZf = [];
    private float[] _spZb = [];
    private int _splatCellX0, _splatCellY0, _splatCellsX, _splatCellsY;
    private int _splatMinX = int.MaxValue, _splatMaxX = -1, _splatMinY = int.MaxValue, _splatMaxY = -1;

    /// <summary>Whether the frame's look is the splat (<see cref="ResolveStyle.Splat"/>).</summary>
    public bool SplatMode => _style.Splat;
    private double[] _rayU = [];
    private double[] _rayV = [];
    private double[] _rayInvDd = [];      // 1 / |d|² per tile pixel — the loop's only division, hoisted
    private bool _rayTableValid;
    private int _rayTableOriginX = -1;
    private int _rayTableOriginY = -1;

    /// <summary>
    /// The optical depth at which the smoke is treated as opaque: <c>−ln(1 − WalkSaturation)</c>.
    /// A pixel past it takes no more ball work — the ray terminates, as in a path tracer.
    /// </summary>
    internal static readonly double TauCutoff = -Math.Log(1.0 - Blend.WalkSaturation);

    // THE OPACITY LUT: 1 − e^−τ over [0, TauCutoff] in 4096 steps, linearly interpolated (max
    // error ~2e-7, far below a LSB): it replaces a Math.Exp call per smoke pixel.
    private const int OpacityLutSteps = 4096;
    private static readonly double[] OpacityLut = BuildOpacityLut();
    private static readonly double OpacityLutScale = OpacityLutSteps / TauCutoff;

    private static double[] BuildOpacityLut()
    {
        double[] lut = new double[OpacityLutSteps + 2];
        for (int i = 0; i < lut.Length; i++)
        {
            lut[i] = 1.0 - Math.Exp(-i * TauCutoff / OpacityLutSteps);
        }

        return lut;
    }

    /// <summary>1 − e^−τ for τ in [0, TauCutoff], from the LUT with linear interpolation.</summary>
    private static double OpacityOf(double tau)
    {
        double scaled = tau * OpacityLutScale;
        int i = (int)scaled;
        if (i >= OpacityLutSteps)
        {
            return OpacityLut[OpacityLutSteps];
        }

        double f = scaled - i;
        return OpacityLut[i] + ((OpacityLut[i + 1] - OpacityLut[i]) * f);
    }

    /// <summary>Test seam: route opaque sprites through the list instead of the slot.</summary>
    internal bool UseSpriteSlot { get; set; } = true;
    private int[] _glow = new int[16];

    private ScreenVertex[] _shape = new ScreenVertex[MinDiscSegments];

    private float[] _depth = [];
    private int _height;
    private ResolveStyle _style = ResolveStyle.Default;

    /// <summary>The frame's TERMINAL FUNCTION: shared, read-only.</summary>
    private BackgroundField? _background;
    private InteriorMask? _mask;
    private long _seamPixels;

    /// <summary>
    /// How far apart in <c>1/z</c>, relative to the nearer, two Add-group members may be and
    /// still count as ADJACENT faces of one surface at an interior pixel: 2 %.  Faces that share
    /// the edge a pixel straddles differ by a sliver; the fuselage a wing crease is seen against
    /// sits feet behind it.
    /// </summary>
    internal const float AdjacentDepthTolerance = 0.02f;

    private bool SameAddGroup(int k, int group)
    {
        ref Fragment member = ref _pool[k];
        return !member.Consumed
            && (CombineRule)((member.Meta >> GroupBits) & 7) == CombineRule.Add
            && (member.Meta & GroupMask) == group;
    }

    private long _backgroundPixels;

    private int _originX;
    private int _originY;
    private int _tileWidth;
    private int _tileHeight;
    private int _clipX0;
    private int _clipX1 = -1;
    private int _clipY0;
    private int _clipY1 = -1;

    private ulong _keyBase;
    private bool _keyUsesDepth;
    private int _keyGroup;
    private CombineRule _keyCombine;
    private TracerHalo _halo = TracerHalo.Default;

    private long _inserted;
    private long _candidates;
    private long _dropped;
    private long _trivialAccepts;
    private int _maxList;

    /// <summary>
    /// How many fragments this rasteriser has emitted since <see cref="BeginFrame"/>.
    /// </summary>
    /// <remarks>
    /// The fragment raster writes its pixels in <see cref="EndTile"/>, long after the <c>Fill…</c>
    /// call that produced them, so a per-primitive PIXEL count is not available where the tile
    /// worker brackets its calls.  What IS available, and is what the census
    /// actually wants, is how many pixels a primitive CONTRIBUTED to: its fragments.  A fragment
    /// the opaque guard drops is not counted — it could never have been visible.
    /// </remarks>
    public long PixelsWritten => _inserted;

    /// <summary>The fragment buffer's own census.</summary>
    public FragmentStats Fragments =>
        new(_inserted, _dropped, _maxList, _backgroundPixels, _trivialAccepts, _seamPixels, _candidates);

    /// <summary>
    /// The TOTAL INK the frame has emitted: the sum of every kept fragment's coverage.
    /// </summary>
    /// <remarks>
    /// A diagnostic, not an output: it is how the invariance tests state coverage conservation — a
    /// polygon's summed coverage is its area, and a sub-pixel translation moves the picture without
    /// changing the total.  Summed in <c>double</c> in emission order, so it is stable for one
    /// worker and only approximately so across several; nothing the renderer draws depends on it.
    /// </remarks>
    public double EmittedCoverage { get; private set; }

    /// <summary>Starts a frame.</summary>
    /// <param name="depth">The frame's shared <c>1/z</c> buffer, already cleared.</param>
    /// <param name="targetWidth">The target's width.</param>
    /// <param name="targetHeight">Its height.</param>
    /// <param name="style">the frame's look: the retro dither and the edge rule.</param>
    /// <param name="background">
    /// The frame's TERMINAL FUNCTION: the colour of a pixel no fragment covers
    /// (<see cref="BackgroundField"/>).  Every worker shares one instance and only reads it, so it
    /// needs no lock; it replaces the resolve's former read of the pixel as it stood, and with it
    /// the last <c>Clear</c> in the world path.
    /// </param>
    public void BeginFrame(
        float[] depth,
        int targetWidth,
        int targetHeight,
        in ResolveStyle style,
        BackgroundField background,
        InteriorMask? mask = null)
    {
        ArgumentNullException.ThrowIfNull(depth);
        ArgumentNullException.ThrowIfNull(background);
        _depth = depth;
        _height = targetHeight;
        _style = style;
        _background = background;
        _mask = mask is { IsActive: true } ? mask : null;
        _seamPixels = 0;
        _inserted = 0;
        _candidates = 0;
        _dropped = 0;
        _maxList = 0;
        _backgroundPixels = 0;
        _trivialAccepts = 0;
        EmittedCoverage = 0.0;

        // Until the first BeginTile the clip rectangle is EMPTY, so a fill issued outside a tile
        // paints nothing rather than indexing a fragment buffer that has not been sized.
        _clipX0 = 0;
        _clipX1 = -1;
        _clipY0 = 0;
        _clipY1 = -1;
    }

    /// <summary>Starts one tile: an empty fragment buffer over its pixels.</summary>
    /// <param name="originX">The tile's left column, in absolute target pixels.</param>
    /// <param name="originY">Its top row.</param>
    /// <param name="width">Its width.</param>
    /// <param name="height">Its height.</param>
    /// <remarks>
    /// Nothing is cleared here.  <see cref="EndTile"/> resets exactly the pixels it resolved and the
    /// buffers are born empty, so the invariant "every head is −1 when a tile starts" holds without
    /// a per-tile memset — which at 4K would have been tens of megabytes of it per frame.
    /// </remarks>
    public void BeginTile(int originX, int originY, int width, int height)
    {
        _originX = originX;
        _originY = originY;
        _tileWidth = width;
        _tileHeight = height;
        _clipX0 = originX;
        _clipX1 = originX + width - 1;
        _clipY0 = originY;
        _clipY1 = originY + height - 1;
        _poolCount = 0;

        GrowTileBuffers(width * height);
        GrowColumnBuffers(width);

        Array.Fill(_columnFirst, int.MaxValue, 0, width);
        Array.Fill(_columnLast, -1, 0, width);

        _coverage.BeginTile(originY, height);
        _rayTableValid = false;

        if (_style.Splat)
        {
            int scale = _style.SmokeScale;
            _splatCellX0 = FloorDiv(originX, scale) - 1;
            _splatCellY0 = FloorDiv(originY, scale) - 1;
            _splatCellsX = FloorDiv(originX + width - 1, scale) + 1 - _splatCellX0 + 1;
            _splatCellsY = FloorDiv(originY + height - 1, scale) + 1 - _splatCellY0 + 1;
            int cells = (_splatCellsX * _splatCellsY) + Vector128<float>.Count;
            if (_spTau.Length < cells)
            {
                _spTau = new float[cells];
                _spR = new float[cells];
                _spG = new float[cells];
                _spB = new float[cells];
                _spW = new float[cells];
                _spZ = new float[cells];
                _spZf = new float[cells];
                _spZb = new float[cells];
            }
        }
    }

    private static int FloorDiv(int a, int b) => (a >= 0 ? a : a - b + 1) / b;

    /// <summary>
    /// The sizes of this raster's five LAZILY GROWN scratch buffers.
    /// </summary>
    /// <param name="TilePixels">
    /// The per-pixel fragment heads, lengths and opaque guards (<c>tileWidth × tileHeight</c>).
    /// </param>
    /// <param name="TileColumns">The per-column first/last touched row (<c>tileWidth</c>).</param>
    /// <param name="Fragments">The fragment pool.</param>
    /// <param name="Glow">The per-pixel glow list the resolve collects on its way down.</param>
    /// <param name="ShapeVertices">The polygonised-disc / sprite-quad vertex scratch.</param>
    /// <remarks>
    /// See <see cref="EnsureScratch"/> for why this is public to the drawer at all.
    /// </remarks>
    internal readonly record struct ScratchCapacity(
        int TilePixels, int TileColumns, int Fragments, int Glow, int ShapeVertices)
    {
        /// <summary>The element-wise maximum of two capacities.</summary>
        /// <param name="a">One.</param>
        /// <param name="b">The other.</param>
        public static ScratchCapacity Max(in ScratchCapacity a, in ScratchCapacity b) =>
            new(
                Math.Max(a.TilePixels, b.TilePixels),
                Math.Max(a.TileColumns, b.TileColumns),
                Math.Max(a.Fragments, b.Fragments),
                Math.Max(a.Glow, b.Glow),
                Math.Max(a.ShapeVertices, b.ShapeVertices));
    }

    /// <summary>How big this raster's scratch buffers have grown.</summary>
    internal ScratchCapacity Scratch =>
        new(_head.Length, _columnFirst.Length, _pool.Length, _glow.Length, _shape.Length);

    /// <summary>
    /// Grows this raster's scratch to at least <paramref name="capacity"/>, and to no more than the
    /// element-wise maximum of that and what it already holds.
    /// </summary>
    /// <param name="capacity">The sizes to reach.</param>
    /// <remarks>
    /// <para>
    /// <b>Why it exists.</b> Every one of these buffers grows on demand from whatever the worker's
    /// own tiles have needed so far — the fragment pool from the busiest tile's fragment count, the
    /// head/guard arrays from the largest tile — and the
    /// scheduler decides which worker meets which tile (<see cref="Pipeline.TileScheduler"/>: "every
    /// worker takes the NEXT tile").  So a worker that had drawn only sky tiles for twenty frames
    /// would allocate the first time the dynamic schedule handed it the horizon, on any frame,
    /// however warm the renderer was.
    /// </para>
    /// <para>
    /// The drawer therefore equalises every worker's scratch to the frame's maximum once per frame,
    /// on the calling thread, between dispatches.  The buffers hold nothing across a tile — the
    /// pool is reset by <see cref="BeginTile"/> and the heads by <c>EndTile</c> — so growing one is
    /// a fresh array, never a copy, and the invariants the fill establishes are re-established here.
    /// After it, a schedule change cannot allocate: what any worker has needed, all of them have.
    /// </para>
    /// <para>
    /// <b>The levelling converges only because this is EXACT.</b> The drawer feeds every worker the
    /// largest capacity any worker holds, so any slack added here becomes the next frame's maximum,
    /// which every other worker is then levelled to, with slack again.  Growth by doubling would
    /// level a worker holding more than half the maximum to twice its own size, doubling the
    /// capacity every two frames without bound.  Every buffer here is therefore sized to exactly
    /// what is asked
    /// (<c>TileInvarianceTests.LevellingScratchReachesTheFrameMaximumAndNeverPassesIt</c>).
    /// </para>
    /// </remarks>
    internal void EnsureScratch(in ScratchCapacity capacity)
    {
        GrowTileBuffers(capacity.TilePixels);
        GrowColumnBuffers(capacity.TileColumns);

        if (_pool.Length < capacity.Fragments)
        {
            _pool = new Fragment[capacity.Fragments];
        }

        if (_glow.Length < capacity.Glow)
        {
            _glow = new int[capacity.Glow];
        }

        if (_shape.Length < capacity.ShapeVertices)
        {
            _shape = new ScreenVertex[capacity.ShapeVertices];
        }
    }

    /// <summary>Sizes the per-PIXEL tile buffers, with the invariants a fresh tile expects.</summary>
    /// <param name="pixels">How many pixels the buffers must hold.</param>
    /// <remarks>
    /// Sized to EXACTLY <paramref name="pixels"/>, never by doubling.  The demand is one tile's area,
    /// which the tile size bounds, so there is no open-ended growth to amortise: a worker meets at
    /// most the four areas of a target's tile grid (full, right edge, bottom edge, corner).  And
    /// <see cref="EnsureScratch"/> passes through here, where a doubling would feed the per-frame
    /// levelling back into itself.
    /// </remarks>
    private void GrowTileBuffers(int pixels)
    {
        if (_head.Length >= pixels)
        {
            return;
        }

        _head = new int[pixels];
        Array.Fill(_head, -1);
        _length = new int[pixels];
        _guardKey = new ulong[pixels];
        Array.Fill(_guardKey, ulong.MaxValue);
        _guardDepth = new float[pixels];
        _slotKey = new ulong[pixels];
        Array.Fill(_slotKey, ulong.MaxValue);
        _slotColor = new uint[pixels];
        _tau = new TauCell[pixels];
        _nearest = new float[pixels];
        _rayInvDd = new double[pixels];
    }

    /// <summary>Sizes the per-COLUMN tile buffers (their contents are filled per tile).</summary>
    /// <param name="columns">How many columns the buffers must hold.</param>
    /// <remarks>Exactly <paramref name="columns"/>, for the reason <see cref="GrowTileBuffers"/>
    /// gives.</remarks>
    private void GrowColumnBuffers(int columns)
    {
        if (_columnFirst.Length >= columns)
        {
            return;
        }

        // Padded to at least 64 entries: the workers' small per-tile arrays are allocated back to back,
        // and a line shared between two workers' column bounds is written per (primitive, column)
        // by both — false sharing that grows with the thread count.
        int padded = Math.Max(columns, 64);
        _columnFirst = new int[padded];
        _columnLast = new int[padded];
        _rayU = new double[padded];
    }

    /// <summary>THE RESOLVE: turns the tile's fragments into pixels.</summary>
    /// <param name="target">The pixels.</param>
    /// <remarks>
    /// <para>
    /// One pass over EVERY pixel of the tile, in the target's own column-major order.  A pixel that
    /// received fragments has its list walked front-to-back in key order — each combine group's run
    /// merged, coverage composited as alpha, the walk stopping at <c>A ≥ 0.999</c> — and is finished
    /// against the TERMINAL FUNCTION (<see cref="BackgroundField"/>); the glow fragments collected
    /// on the way are applied afterwards, back to front, over the resolved colour.  A pixel that
    /// received none is the terminal function alone.
    /// </para>
    /// <para>
    /// The walk covers the whole tile: with no background pass in front of the list, EVERY pixel
    /// of the frame is written exactly once, here.  No list of touched pixels is kept — a
    /// pixel's per-pixel state is reset exactly when it is read, and the guard/length arrays can
    /// only be non-default where <c>_head</c> is set, so nothing needs a clear.
    /// </para>
    /// </remarks>
    public void EndTile(in PixelTarget target)
    {
        BackgroundField background = _background!;
        int tileEnd = _originY + _tileHeight;
        for (int lx = 0; lx < _tileWidth; lx++)
        {
            int x = _originX + lx;
            BackgroundColumn column = background.Column(x);
            Span<uint> pixels = target.Column(x);
            int columnBase = lx * _tileHeight;

            // The rows a fragment reached; outside them the column IS the background.
            int firstRow = _columnFirst[lx];
            int lastRow = _columnLast[lx];
            if (lastRow < firstRow)
            {
                PaintBackground(pixels, background, in column, _originY, tileEnd);
                continue;
            }

            PaintBackground(pixels, background, in column, _originY, _originY + firstRow);
            PaintBackground(pixels, background, in column, _originY + lastRow + 1, tileEnd);

            for (int ly = firstRow; ly <= lastRow; ly++)
            {
                int index = columnBase + ly;
                int head = _head[index];
                int y = _originY + ly;
                ulong slotKey = _slotKey[index];
                // The pixel's smoke: from the volumetric cell, or sampled from the splat buffer
                // (bilinear, faded against this pixel's own opaque depth and split at its nearest
                // fragment).
                SmokeLayer front = default, back = default;
                if (_style.Splat)
                {
                    SampleSplat(x, y, index, _guardDepth[index], _nearest[index], out front, out back);
                }
                else if (_tau[index].Tau > 0.0 || _tau[index].BackTau > 0.0)
                {
                    ref TauCell cell = ref _tau[index];
                    front = Layer(x, y, cell.Tau, cell.R, cell.G, cell.B, cell.W, cell.Z);
                    back = Layer(x, y, cell.BackTau, cell.BackR, cell.BackG, cell.BackB, cell.BackW, cell.BackZ);
                    cell = default;
                }

                double tau = front.Alpha + back.Alpha;
                if (head < 0 && tau <= 0.0)
                {
                    if (slotKey == ulong.MaxValue)
                    {
                        pixels[y] = background.At(in column, y);
                        _backgroundPixels++;
                        continue;
                    }

                    // The slot alone: the pixel IS the sprite texel, and the guard it set is the
                    // pixel's depth.
                    pixels[y] = _slotColor[index];
                    _depth[(x * _height) + y] = _guardDepth[index];
                    _slotKey[index] = ulong.MaxValue;
                    _guardKey[index] = ulong.MaxValue;
                    _guardDepth[index] = 0f;
                    _nearest[index] = 0f;
                    continue;
                }

                ulong guard = _guardKey[index];
                float guardDepth = _guardDepth[index];
                if (_length[index] > _maxList)
                {
                    _maxList = _length[index];
                }

                _head[index] = -1;
                _length[index] = 0;
                _guardKey[index] = ulong.MaxValue;
                _guardDepth[index] = 0f;
                _slotKey[index] = ulong.MaxValue;
                _nearest[index] = 0f;
                if (guard != ulong.MaxValue)
                {
                    _depth[(x * _height) + y] = guardDepth;
                }

                Resolve(target, x, y, head, guardDepth, slotKey, _slotColor[index], background, in column, in front, in back);
            }
        }

        _poolCount = 0;

        if (_style.Splat && _splatMaxX >= _splatMinX)
        {
            int count = _splatMaxX - _splatMinX + 1;
            for (int cy = _splatMinY; cy <= _splatMaxY; cy++)
            {
                int start = ((cy - _splatCellY0) * _splatCellsX) + (_splatMinX - _splatCellX0);
                Array.Clear(_spTau, start, count);
                Array.Clear(_spR, start, count);
                Array.Clear(_spG, start, count);
                Array.Clear(_spB, start, count);
                Array.Clear(_spW, start, count);
                Array.Clear(_spZ, start, count);
                Array.Clear(_spZf, start, count);
                Array.Clear(_spZb, start, count);
            }

            _splatMinX = int.MaxValue;
            _splatMaxX = -1;
            _splatMinY = int.MaxValue;
            _splatMaxY = -1;
        }
    }

    /// <summary>
    /// Paints a run of one column from the terminal function alone.
    /// </summary>
    /// <param name="pixels">The target's column.</param>
    /// <param name="background">The frame's background function.</param>
    /// <param name="column">Its constants for this column.</param>
    /// <param name="firstRow">The first absolute row to paint.</param>
    /// <param name="endRow">One past the last.</param>
    /// <remarks>
    /// The column's two flat runs are a <see cref="Span{T}.Fill"/> of one colour each — a
    /// memset — and only the rows between them, where the band ramps
    /// or the split grades, are evaluated per pixel.  That is why folding the background into the
    /// resolve costs a sky tile nothing.
    /// </remarks>
    private void PaintBackground(
        Span<uint> pixels,
        BackgroundField background,
        in BackgroundColumn column,
        int firstRow,
        int endRow)
    {
        if (endRow <= firstRow)
        {
            return;
        }

        int mixedStart = Math.Clamp(column.FirstMixed, firstRow, endRow);
        int mixedEnd = Math.Clamp(column.EndMixed, mixedStart, endRow);
        if (mixedStart > firstRow)
        {
            pixels.Slice(firstRow, mixedStart - firstRow).Fill(column.Above);
        }

        for (int y = mixedStart; y < mixedEnd; y++)
        {
            pixels[y] = background.At(in column, y);
        }

        if (endRow > mixedEnd)
        {
            pixels.Slice(mixedEnd, endRow - mixedEnd).Fill(column.Below);
        }

        _backgroundPixels += endRow - firstRow;
    }

    /// <summary>Announces the sort key every fragment of the next primitive carries.</summary>
    /// <param name="key">Its layer, priority, overlap group, combine rule and submission index.</param>
    /// <remarks>
    /// <para>
    /// The walk order is packed into one <c>ulong</c>, ASCENDING = front to back:
    /// </para>
    /// <list type="table">
    ///   <listheader><term>bits</term><description>meaning</description></listheader>
    ///   <item><term>61…63</term><description><c>7 − Layer</c>: <see cref="DrawLayer.Overlay"/>
    ///   first, then <see cref="DrawLayer.World"/>, then <see cref="DrawLayer.GroundDecal"/>, then
    ///   <see cref="DrawLayer.AtInfinity"/>, then the background</description></item>
    ///   <item><term>30…60</term><description>in <see cref="DrawLayer.World"/> only, the complement
    ///   of the <c>1/z</c> float's bits — nearest first.  Zero in every other layer, which is how
    ///   "ground decals ignore depth" is expressed</description></item>
    ///   <item><term>22…29</term><description><c>255 − Priority</c>: the original's painter priority,
    ///   highest in front (city 0x05 under airport 0x06 under road 0x14 under urban 0x15 under
    ///   river 0x28)</description></item>
    ///   <item><term>0…21</term><description>the complement of the submission index: later-submitted
    ///   is in front, which is painter's order and the final tie-break</description></item>
    /// </list>
    /// <para>
    /// A non-negative <c>float</c>'s bit pattern orders exactly as its value does, and <c>1/z</c> is
    /// never negative, so its sign bit is free and 31 bits are enough for the depth.
    /// </para>
    /// </remarks>
    public void BeginPrimitive(in PrimitiveKey key)
    {
        _keyBase = ((ulong)(7 - (int)key.Layer) << 61)
            | ((ulong)(255 - Math.Clamp(key.Priority, 0, 255)) << 22)
            | ((ulong)(uint)~key.SubmissionIndex & 0x3FFFFFUL);
        _keyUsesDepth = key.Layer == DrawLayer.World;
        _keyGroup = key.Group & GroupMask;
        _keyCombine = key.Combine;
    }

    /// <summary>Fills a projected polygon with exact area coverage.</summary>
    /// <param name="target">The pixels (unused: the resolve writes them).</param>
    /// <param name="polygon">Its projected vertices, in order; at least three.</param>
    /// <param name="depth">Its <c>1/z</c> plane, evaluated at each pixel's centre.</param>
    /// <param name="paint">Its colour and coverage.</param>
    /// <param name="writeDepth">Whether a fully-covering fragment may set the opaque guard.</param>
    public void FillPolygon(
        in PixelTarget target,
        ReadOnlySpan<ScreenVertex> polygon,
        DepthPlane depth,
        Paint paint,
        bool writeDepth)
    {
        _ = target;
        FillPolygon(polygon, depth, paint, writeDepth, new FlatShade(paint.Packed));
    }

    /// <summary>
    /// VECTOR MARKINGS — fills a projected polygon whose colour is computed PER PIXEL by a surface
    /// shader.
    /// </summary>
    /// <param name="target">The pixels (unused: the resolve writes them).</param>
    /// <param name="polygon">Its projected vertices, in order; at least three.</param>
    /// <param name="depth">Its <c>1/z</c> plane.</param>
    /// <param name="paint">Its coverage (its packed colour is the skin the shader starts from).</param>
    /// <param name="writeDepth">Whether a fully-covering fragment may set the opaque guard.</param>
    /// <param name="shade">The per-pixel colour rule.</param>
    /// <remarks>
    /// The SAME loops as the flat fill — trivial accept, the hard centre rule, the exact-area strip
    /// walk — through one struct-generic core, so coverage, the depth key, the group and the combine
    /// rule are untouched and only the colour handed to <c>Emit</c> differs.  The flat fill goes
    /// through the same core with a constant, which the JIT inlines to what it was.
    /// </remarks>
    public void FillPolygon(
        in PixelTarget target,
        ReadOnlySpan<ScreenVertex> polygon,
        DepthPlane depth,
        Paint paint,
        bool writeDepth,
        in MarkedShade shade)
    {
        _ = target;
        FillPolygon(polygon, depth, paint, writeDepth, shade);
    }

    private void FillPolygon<TShade>(
        ReadOnlySpan<ScreenVertex> polygon,
        DepthPlane depth,
        Paint paint,
        bool writeDepth,
        TShade shade)
        where TShade : struct, IPixelShade
    {
        if (polygon.Length < 3 || !(paint.Coverage > 0.0))
        {
            return;
        }

        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (ScreenVertex v in polygon)
        {
            if (!double.IsFinite(v.X) || !double.IsFinite(v.Y))
            {
                return;
            }

            minX = Math.Min(minX, v.X);
            maxX = Math.Max(maxX, v.X);
            minY = Math.Min(minY, v.Y);
            maxY = Math.Max(maxY, v.Y);
        }

        int x0 = Math.Max(_clipX0, (int)Math.Floor(minX));
        int x1 = Math.Min(_clipX1, (int)Math.Ceiling(maxX) - 1);
        int y0 = Math.Max(_clipY0, (int)Math.Floor(minY));
        int y1 = Math.Min(_clipY1, (int)Math.Ceiling(maxY) - 1);
        if (x1 < x0 || y1 < y0)
        {
            return;
        }

        // Trivial accept: a tile lying wholly inside the polygon gets coverage 1 on every pixel
        // with no edge work at all — the big win for the screen-spanning decals and for the
        // sky/ground fills that come later.  Bit-identical to the general path, which
        // gives an unmarked interior pixel coverage exactly 1.0 — under BOTH edge rules, since a
        // pixel wholly inside the polygon also has its centre inside it.
        if (TileCoverage.Contains(polygon, x0, y0, x1 + 1, y1 + 1))
        {
            _trivialAccepts++;
            for (int x = x0; x <= x1; x++)
            {
                for (int y = y0; y <= y1; y++)
                {
                    double invZ = depth.At(x, y);
                    Emit(
                        x, y, 1.0, paint.Coverage, invZ, shade.Color(x, y, invZ), _keyCombine,
                        writeDepth);
                }
            }

            return;
        }

        // The HARD edge rule: the area term is the classic centre sample, so the exact-area
        // machinery is not run at all and one winding test per pixel is the whole cost.  Coverage
        // conservation deliberately does not hold under it — that IS the retro look, and
        // RetroDitherTests asserts the centre rule directly instead.
        bool hard = _style.Edges == EdgeMode.Hard;

        for (int x = x0; x <= x1; x++)
        {
            if (_coverage.ClipToStrip(polygon, x) < 3)
            {
                continue;
            }

            int rowLo = Math.Max(y0, (int)Math.Floor(_coverage.StripMinY));
            int rowHi = Math.Min(y1, (int)Math.Floor(_coverage.StripMaxY));
            if (rowHi < rowLo)
            {
                continue;
            }

            if (hard)
            {
                for (int y = rowLo; y <= rowHi; y++)
                {
                    // The strip clip only cuts the polygon at x and x+1, and the sample is inside
                    // that strip, so the winding of the clipped polygon at it IS the winding of the
                    // whole polygon at it.
                    if (_coverage.Inside(x + 0.5, y + 0.5))
                    {
                        double invZ = depth.At(x, y);
                        Emit(
                            x, y, 1.0, paint.Coverage, invZ, shade.Color(x, y, invZ), _keyCombine,
                            writeDepth);
                    }
                }

                continue;
            }

            _coverage.MarkBoundaryRows(x, rowLo, rowHi);
            bool inside = false;
            bool known = false;
            for (int y = rowLo; y <= rowHi; y++)
            {
                double area;
                if (_coverage.IsBoundaryRow(y))
                {
                    area = _coverage.RowArea(y);
                    known = false;
                }
                else
                {
                    if (!known)
                    {
                        // No edge crosses this run of rows inside this column, so the winding is
                        // constant over the whole run: one test settles all of it.
                        inside = _coverage.Inside(x + 0.5, y + 0.5);
                        known = true;
                    }

                    area = inside ? 1.0 : 0.0;
                }

                if (!(area > 0.0))
                {
                    continue;
                }

                double invZ = depth.At(x, y);
                Emit(
                    x, y, area, paint.Coverage, invZ, shade.Color(x, y, invZ), _keyCombine,
                    writeDepth);
            }
        }
    }

    /// <summary>Fills a screen-space disc at one depth.</summary>
    /// <param name="target">The pixels (unused).</param>
    /// <param name="centre">Its projected centre.</param>
    /// <param name="radius">Its screen radius in target pixels.</param>
    /// <param name="paint">Its colour and coverage.</param>
    /// <param name="writeDepth">Whether it may set the opaque guard.</param>
    /// <remarks>
    /// <para>
    /// A HARD disc is polygonised and goes through the exact-area path, at a segment count chosen
    /// from the radius so the rim never deviates by more than 1/16 of a pixel, and at the
    /// AREA-PRESERVING radius <c>R·√(θ/sin θ)</c> so the polygon has exactly the disc's area
    /// whatever <c>n</c> is.  A disc SMALLER than a pixel therefore contributes its true area to the
    /// pixels it touches instead of the whole-pixel block a centre-sampled point paints — this is
    /// "distant objects are precisely averaged" and it is where the port stops flickering.
    /// </para>
    /// <para>
    /// A SOFT disc (<see cref="Paint.Soft"/>) already falls to zero at its rim, so its coverage is
    /// the profile <c>1 − (d/R)²</c> at the pixel's centre times the record's own coverage and its
    /// edge needs no area term.
    /// </para>
    /// </remarks>
    public void FillDisc(
        in PixelTarget target,
        ScreenVertex centre,
        double radius,
        Paint paint,
        bool writeDepth)
    {
        if (!(radius > 0.0) || !double.IsFinite(radius) || !(paint.Coverage > 0.0)
            || !double.IsFinite(centre.X) || !double.IsFinite(centre.Y))
        {
            return;
        }

        if (paint.Soft)
        {
            SoftDisc(centre, radius, paint);
            return;
        }

        int segments = SegmentsFor(radius);
        if (_shape.Length < segments)
        {
            _shape = new ScreenVertex[Math.Max(segments, _shape.Length * 2)];
        }

        double step = 2.0 * Math.PI / segments;
        double equalArea = radius * Math.Sqrt(step / Math.Sin(step));
        for (int i = 0; i < segments; i++)
        {
            double angle = i * step;
            _shape[i] = new ScreenVertex(
                centre.X + (equalArea * Math.Cos(angle)),
                centre.Y + (equalArea * Math.Sin(angle)),
                centre.InvZ);
        }

        FillPolygon(
            target,
            _shape.AsSpan(0, segments),
            new DepthPlane(0.0, 0.0, centre.InvZ),
            paint,
            writeDepth);
    }

    /// <summary>Writes the block one point record paints — as an exactly-covered square.</summary>
    /// <param name="target">The pixels (unused).</param>
    /// <param name="vertex">Its projected position.</param>
    /// <param name="paint">Its colour and coverage.</param>
    /// <param name="writeDepth">Whether it may set the opaque guard.</param>
    /// <remarks>
    /// One pixel square CENTRED on the sample, through the polygon path — so a point that falls between two pixels contributes its
    /// true share to each instead of jumping from one to the other.
    /// </remarks>
    public void DrawPoint(
        in PixelTarget target, ScreenVertex vertex, Paint paint, bool writeDepth)
    {
        if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y))
        {
            return;
        }

        const double half = 0.5;
        Quad(
            vertex.X - half, vertex.Y - half, vertex.X + half, vertex.Y + half, vertex.InvZ);
        FillPolygon(
            target,
            _shape.AsSpan(0, 4),
            new DepthPlane(0.0, 0.0, vertex.InvZ),
            paint,
            writeDepth);
    }

    // There is no line fill: every line the game draws has a real width, and a zero-width
    // segment is a degenerate capsule and paints nothing.

    /// <summary>Blits a palette-indexed billboard at a constant depth.</summary>
    /// <param name="target">The pixels (unused).</param>
    /// <param name="sprite">The source raster and its colour key.</param>
    /// <param name="centre">Its projected centre.</param>
    /// <param name="width">The destination width in target pixels.</param>
    /// <param name="height">The destination height.</param>
    /// <param name="opacity">A coverage multiplier, 0…1.</param>
    /// <param name="palette">The 256 packed colours, in the target's channel order.</param>
    /// <param name="writeDepth">Whether it may set the opaque guard.</param>
    /// <remarks>
    /// One fragment per covered pixel, its colour the NEAREST source sample and its
    /// coverage the billboard's opacity.  Area-sampling the source and anti-aliasing the
    /// billboard's own rectangle are refinements that can be added later without changing anything
    /// above this call.
    /// </remarks>
    public void DrawSprite(
        in PixelTarget target,
        SpriteImage sprite,
        ScreenVertex centre,
        double width,
        double height,
        double opacity,
        ReadOnlySpan<uint> palette,
        bool writeDepth)
    {
        ArgumentNullException.ThrowIfNull(sprite);
        _ = target;
        if (width < 1.0 || height < 1.0 || palette.Length < 256)
        {
            return;
        }

        double coverage = Math.Clamp(opacity, 0.0, 1.0);
        if (!(coverage > 0.0))
        {
            return;
        }

        double left = centre.X - (width / 2.0);
        double top = centre.Y - (height / 2.0);
        int xStart = Math.Max(_clipX0, (int)Math.Ceiling(left));
        int xEnd = Math.Min(_clipX1, (int)Math.Floor(left + width) - 1);
        int yStart = Math.Max(_clipY0, (int)Math.Ceiling(top));
        int yEnd = Math.Min(_clipY1, (int)Math.Floor(top + height) - 1);
        if (xEnd < xStart || yEnd < yStart)
        {
            return;
        }

        if (UseSpriteSlot && writeDepth && coverage >= Blend.OpaqueCoverage)
        {
            DrawSpriteOpaque(sprite, centre.InvZ, left, top, width, height, xStart, xEnd, yStart, yEnd, palette);
            return;
        }

        for (int x = xStart; x <= xEnd; x++)
        {
            int sx = (int)((x + 0.5 - left) * sprite.Width / width);
            for (int y = yStart; y <= yEnd; y++)
            {
                int sy = (int)((y + 0.5 - top) * sprite.Height / height);
                byte index = sprite.At(sx, sy);
                if (index == sprite.ColorKey)
                {
                    continue;
                }

                Emit(x, y, 1.0, coverage, centre.InvZ, palette[index], _keyCombine, writeDepth);
            }
        }
    }

    /// <summary>
    /// An OPAQUE, depth-writing sprite through the slot (see the field's remarks): the same texel
    /// selection as the general loop, the same key, the same guard rule, and no fragment.  The
    /// dither is irrelevant here: at alpha 1 <see cref="OrderedDither.Quantise"/> is 1 at every
    /// pixel, so the retro look sees exactly what it saw.
    /// </summary>
    private void DrawSpriteOpaque(
        SpriteImage sprite,
        double invZ,
        double left,
        double top,
        double width,
        double height,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        ReadOnlySpan<uint> palette)
    {
        // The key and the depth are the SAME for every pixel of a billboard (Emit's own arithmetic,
        // hoisted): it is one screen-parallel plane.
        float z = (float)invZ;
        if (!(z > 0f))
        {
            z = 0f;
        }

        ulong key = _keyUsesDepth
            ? _keyBase | ((ulong)(~BitConverter.SingleToUInt32Bits(z) & 0x7FFFFFFFu) << 30)
            : _keyBase;

        int rows = yEnd - yStart + 1;
        if (_spriteRows.Length < rows)
        {
            _spriteRows = new int[Math.Max(rows, _spriteRows.Length * 2)];
        }

        for (int y = yStart; y <= yEnd; y++)
        {
            _spriteRows[y - yStart] = (int)((y + 0.5 - top) * sprite.Height / height);
        }

        byte colorKey = sprite.ColorKey;
        int localY0 = yStart - _originY;
        for (int x = xStart; x <= xEnd; x++)
        {
            int sx = (int)((x + 0.5 - left) * sprite.Width / width);
            int localX = x - _originX;
            int columnBase = localX * _tileHeight;
            int first = int.MaxValue;
            int last = -1;
            for (int y = yStart; y <= yEnd; y++)
            {
                byte index = sprite.At(sx, _spriteRows[y - yStart]);
                if (index == colorKey)
                {
                    continue;
                }

                int localY = localY0 + (y - yStart);
                int cell = columnBase + localY;
                if (key > _guardKey[cell])
                {
                    _dropped++;
                    continue;
                }

                _slotKey[cell] = key;
                _slotColor[cell] = palette[index];
                _guardKey[cell] = key;
                _guardDepth[cell] = z;
                if (z > _nearest[cell])
                {
                    _nearest[cell] = z;
                }
                _inserted++;
                EmittedCoverage += 1.0;
                if (localY < first)
                {
                    first = localY;
                }

                last = localY;
            }

            if (last >= 0)
            {
                if (first < _columnFirst[localX])
                {
                    _columnFirst[localX] = first;
                }

                if (last > _columnLast[localX])
                {
                    _columnLast[localX] = last;
                }
            }
        }
    }

    /// <summary>Blends a radial glow along one projected segment.</summary>
    /// <param name="target">The pixels (unused).</param>
    /// <param name="a">Its first endpoint.</param>
    /// <param name="b">Its second.</param>
    /// <param name="radiusA">The glow radius at <paramref name="a"/>, in target pixels.</param>
    /// <param name="radiusB">The glow radius at <paramref name="b"/>.</param>
    /// <param name="color">The glow colour, already in the target's channel order.</param>
    /// <param name="halo">The radial profile and its compositing law.</param>
    /// <returns>How many fragments it emitted.</returns>
    /// <remarks>
    /// The geometry is H17's — the distance to the SEGMENT, an
    /// interpolated radius and an interpolated depth — but the weight becomes a
    /// <see cref="CombineRule.Glow"/> fragment instead of a pixel write, and the depth TEST moves to
    /// the resolve, where it is made against the opaque guard.
    /// </remarks>
    public long BlendHaloSegment(
        in PixelTarget target,
        ScreenVertex a,
        ScreenVertex b,
        double radiusA,
        double radiusB,
        uint color,
        TracerHalo halo)
    {
        _ = target;
        double maxRadius = Math.Max(radiusA, radiusB);
        if (!halo.Enabled || !(maxRadius > 0.0) || !double.IsFinite(maxRadius))
        {
            return 0;
        }

        _halo = halo;
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lengthSquared = (dx * dx) + (dy * dy);

        int xStart = Math.Max(_clipX0, (int)Math.Ceiling(Math.Min(a.X, b.X) - maxRadius - 0.5));
        int xEnd = Math.Min(_clipX1, (int)Math.Floor(Math.Max(a.X, b.X) + maxRadius - 0.5));
        int yStart = Math.Max(_clipY0, (int)Math.Ceiling(Math.Min(a.Y, b.Y) - maxRadius - 0.5));
        int yEnd = Math.Min(_clipY1, (int)Math.Floor(Math.Max(a.Y, b.Y) + maxRadius - 0.5));
        if (xEnd < xStart || yEnd < yStart)
        {
            return 0;
        }

        long touched = 0;
        for (int x = xStart; x <= xEnd; x++)
        {
            double px = x + 0.5;
            for (int y = yStart; y <= yEnd; y++)
            {
                double py = y + 0.5;
                double t = lengthSquared > 0.0
                    ? Math.Clamp((((px - a.X) * dx) + ((py - a.Y) * dy)) / lengthSquared, 0.0, 1.0)
                    : 0.0;
                double cx = a.X + (dx * t);
                double cy = a.Y + (dy * t);
                double distance = Math.Sqrt(((px - cx) * (px - cx)) + ((py - cy) * (py - cy)));
                double radius = radiusA + ((radiusB - radiusA) * t);
                if (!(radius > 0.0))
                {
                    continue;
                }

                double weight = TracerHalo.Profile(distance / radius);
                if (!(weight > 0.0))
                {
                    continue;
                }

                // A glow is NOT an alpha (it is a relative lightening of the destination), so its
                // weight rides the AREA channel and the retro dither leaves it alone: a speckled
                // tracer halo would be a defect, not a look.
                if (Emit(
                    x, y, weight, 1.0, a.InvZ + ((b.InvZ - a.InvZ) * t), color, CombineRule.Glow,
                    guard: false))
                {
                    touched++;
                }
            }
        }

        return touched;
    }

    /// <summary>
    /// The soft (radial-profile) disc: coverage is the profile at each pixel's centre.
    /// </summary>
    private void SoftDisc(ScreenVertex centre, double radius, Paint paint)
    {
        double inverseSquared = 1.0 / (radius * radius);
        int xStart = Math.Max(_clipX0, (int)Math.Ceiling(centre.X - radius - 0.5));
        int xEnd = Math.Min(_clipX1, (int)Math.Floor(centre.X + radius - 0.5));
        for (int x = xStart; x <= xEnd; x++)
        {
            double dx = x + 0.5 - centre.X;
            double half = (radius * radius) - (dx * dx);
            if (half <= 0.0)
            {
                continue;
            }

            half = Math.Sqrt(half);
            int yStart = Math.Max(_clipY0, (int)Math.Ceiling(centre.Y - half - 0.5));
            int yEnd = Math.Min(_clipY1, (int)Math.Floor(centre.Y + half - 0.5));
            for (int y = yStart; y <= yEnd; y++)
            {
                double dy = y + 0.5 - centre.Y;
                double fade = 1.0 - (((dx * dx) + (dy * dy)) * inverseSquared);
                if (!(fade > 0.0))
                {
                    continue;
                }

                // A soft disc has no area term: its shape IS its alpha, so the whole profile
                // goes through the translucency channel and the retro dither turns it into the
                // classic radial gradient of dots.
                Emit(
                    x, y, 1.0, paint.Coverage * fade, centre.InvZ, paint.Packed, _keyCombine,
                    guard: false);
            }
        }
    }

    /// <summary>Emits one fragment, or drops it behind the pixel's opaque guard.</summary>
    /// <param name="x">Its absolute column.</param>
    /// <param name="y">Its absolute row.</param>
    /// <param name="area">
    /// The fraction of the pixel's AREA the primitive's geometry covers — the analytic anti-aliasing
    /// term, 1 for a kind that has no edge of its own at this pixel (a soft disc, a sprite).
    /// </param>
    /// <param name="alpha">
    /// Its TRANSLUCENCY alpha: the record's own <c>popcount(selector)/8</c> times the instance's
    /// opacity, times the radial profile for a soft disc.  Kept SEPARATE from
    /// <paramref name="area"/> because the retro look quantises this one and only this one.
    /// </param>
    /// <param name="invZ">Its <c>1/z</c> at the pixel's centre.</param>
    /// <param name="color">Its colour, packed in the target's channel order.</param>
    /// <param name="combine">How it combines with the rest of its group.</param>
    /// <param name="guard">Whether a fully-covering fragment may move the opaque guard.</param>
    /// <returns>Whether the fragment was kept.</returns>
    /// <remarks>
    /// <b>Where the retro look happens.</b> The quantiser runs HERE, at insertion, rather than in
    /// <see cref="Resolve"/>, and that is a choice with three consequences worth stating: the
    /// absolute pixel and both terms are in hand at exactly this point; a fragment the pattern
    /// clears is never inserted at all (so it costs no memory and no walk, exactly as the mask used
    /// to cost nothing); and the resolve keeps ONE code path, with no per-fragment branch in the hot
    /// loop.  It is still a RESOLVE-TIME rule in the sense means — a presentation choice applied to
    /// the fragment, not to the geometry — because the area term, the sort key, the opaque guard and
    /// every combine rule are untouched by it.
    /// </remarks>
    private bool Emit(
        int x,
        int y,
        double area,
        double alpha,
        double invZ,
        uint color,
        CombineRule combine,
        bool guard)
    {
        _candidates++;   // Every pixel a primitive EVALUATED, kept or not
        if (_style.Dither)
        {
            alpha = OrderedDither.Quantise(x, y, alpha);
        }

        double coverage = area * alpha;
        if (!(coverage > 0.0))
        {
            return false;
        }

        if (coverage > 1.0)
        {
            coverage = 1.0;
        }

        float z = (float)invZ;
        if (!(z > 0f))
        {
            z = 0f;
        }

        ulong key = _keyUsesDepth
            ? _keyBase | ((ulong)(~BitConverter.SingleToUInt32Bits(z) & 0x7FFFFFFFu) << 30)
            : _keyBase;

        int localX = x - _originX;
        int localY = y - _originY;
        int index = (localX * _tileHeight) + localY;
        if (key > _guardKey[index])
        {
            _dropped++;
            return false;
        }

        if (_poolCount == _pool.Length)
        {
            Array.Resize(ref _pool, _pool.Length * 2);
        }

        if (z > _nearest[index])
        {
            _nearest[index] = z;
        }

        int slot = _poolCount++;
        ref Fragment fragment = ref _pool[slot];
        fragment.Key = key;
        fragment.Coverage = (float)coverage;
        fragment.Depth = z;
        fragment.Color = color;
        fragment.Meta = _keyGroup | ((int)combine << GroupBits);
        fragment.Consumed = false;

        if (localY < _columnFirst[localX])
        {
            _columnFirst[localX] = localY;
        }

        if (localY > _columnLast[localX])
        {
            _columnLast[localX] = localY;
        }

        int head = _head[index];
        if (head < 0)
        {
            fragment.Next = -1;
            _head[index] = slot;
        }
        else if (key <= _pool[head].Key)
        {
            fragment.Next = head;
            _head[index] = slot;
        }
        else
        {
            int previous = head;
            while (_pool[previous].Next >= 0 && _pool[_pool[previous].Next].Key < key)
            {
                previous = _pool[previous].Next;
            }

            fragment.Next = _pool[previous].Next;
            _pool[previous].Next = slot;
        }

        _length[index]++;
        _inserted++;
        EmittedCoverage += coverage;

        if (guard && coverage >= Blend.OpaqueCoverage && key < _guardKey[index])
        {
            _guardKey[index] = key;
            _guardDepth[index] = z;
        }

        return true;
    }

    /// <summary>Composites one pixel's fragments and writes it.</summary>
    /// <param name="target">The pixels.</param>
    /// <param name="x">Its column.</param>
    /// <param name="y">Its row.</param>
    /// <param name="head">The first fragment, nearest first.</param>
    /// <param name="guardDepth">The <c>1/z</c> of the nearest fully-covering fragment, or 0.</param>
    /// <param name="background">the frame's terminal function.</param>
    /// <param name="column">Its constants for this column.</param>
    private void Resolve(
        in PixelTarget target,
        int x,
        int y,
        int head,
        float guardDepth,
        ulong slotKey,
        uint slotColor,
        BackgroundField background,
        in BackgroundColumn column,
        in SmokeLayer front = default,
        in SmokeLayer smoke = default)
    {
        double accR = 0.0, accG = 0.0, accB = 0.0, alpha = 0.0;
        int glowCount = 0;

        // The FRONT smoke layer is in front of every stored fragment by construction (it is the
        // chords' parts nearer than the nearest of them), so it opens the walk.
        if (front.Alpha > 0.0)
        {
            accR = front.Alpha * front.R;
            accG = front.Alpha * front.G;
            accB = front.Alpha * front.B;
            alpha = front.Alpha;
        }

        bool smokePending = smoke.Alpha > 0.0;

        for (int f = head; f >= 0 && alpha < Blend.WalkSaturation;)
        {
            ref Fragment fragment = ref _pool[f];

            // The BACK smoke layer sits at its τ-weighted depth: it goes in front of the first
            // stored fragment that is farther than that depth.  (Its chords were clipped at the
            // opaque depth, so it always precedes the opaque guard.)
            if (smokePending && fragment.Depth < smoke.InvZ)
            {
                double smokeContribution = (1.0 - alpha) * smoke.Alpha;
                accR += smokeContribution * smoke.R;
                accG += smokeContribution * smoke.G;
                accB += smokeContribution * smoke.B;
                alpha += smokeContribution;
                smokePending = false;
                continue;    // re-test the walk's stop condition before touching the fragment
            }

            // The opaque sprite slot: the list is key-sorted, so the first fragment behind the
            // slot ends the walk — the slot is what a list fragment of the same key would have
            // been, an opaque layer everything farther is hidden by.  (slotKey is MaxValue when
            // there is none, and nothing is behind that.)
            if (fragment.Key > slotKey)
            {
                break;
            }

            if (fragment.Consumed)
            {
                f = fragment.Next;
                continue;
            }

            CombineRule combine = (CombineRule)((fragment.Meta >> GroupBits) & 7);
            if (combine == CombineRule.Glow)
            {
                if (glowCount == _glow.Length)
                {
                    Array.Resize(ref _glow, _glow.Length * 2);
                }

                _glow[glowCount++] = f;
                f = fragment.Next;
                continue;
            }

            int group = fragment.Meta & GroupMask;
            double layerAlpha;
            double r, g, b;

            if (combine == CombineRule.Add && group != 0)
            {
                // A tessellated surface: consecutive fragments of the group are ONE layer whose
                // coverage is the sum and whose colour is the coverage-weighted mean.  The run stops
                // at 1, where a full-coverage fragment has simply won. at an INTERIOR pixel of the
                // masked instance (InteriorMask) the run is also cut where the depth stops being
                // ADJACENT: two faces that meet at an edge leave the pixel short, and a face of the
                // same aeroplane much farther back (the fuselage behind a wing crease) must not be
                // what fills the gap — that is the dotted line — so the adjacent faces are made
                // whole instead.  A single adjacent face over a far one is an internal silhouette
                // and keeps its blend.
                double sum = 0.0, wr = 0.0, wg = 0.0, wb = 0.0;
                bool interior = _mask is { } m && group == m.Group && m.IsInterior(x, y);
                float nearDepth = fragment.Depth;
                int adjacentMembers = 0;
                bool healed = false;
                int k = f;
                while (k >= 0)
                {
                    ref Fragment member = ref _pool[k];
                    if (member.Key > slotKey
                        || member.Consumed
                        || (CombineRule)((member.Meta >> GroupBits) & 7) != CombineRule.Add
                        || (member.Meta & GroupMask) != group)
                    {
                        break;
                    }

                    if (interior)
                    {
                        bool adjacent = Math.Abs(member.Depth - nearDepth) <= AdjacentDepthTolerance * nearDepth;
                        if (!adjacent && sum < 1.0 && adjacentMembers >= 2)
                        {
                            healed = true;
                            break;
                        }

                        if (adjacent)
                        {
                            adjacentMembers++;
                        }
                    }

                    double weight = member.Coverage;
                    sum += weight;
                    wr += weight * ((member.Color >> 16) & 0xFF);
                    wg += weight * ((member.Color >> 8) & 0xFF);
                    wb += weight * (member.Color & 0xFF);
                    k = member.Next;
                    if (sum >= 1.0)
                    {
                        break;
                    }
                }

                layerAlpha = sum >= 1.0 ? 1.0 : sum;

                // THE SEAM RULE'S SECOND HALF (InteriorMask): a pixel strictly inside the masked
                // instance's silhouette is the instance's, whatever two faces left it short — the
                // shortfall is a seam, and the layer is made whole.  The colour is still the
                // coverage-weighted mean of what was there.
                if (layerAlpha < 1.0 && interior && (healed || k < 0 || !SameAddGroup(k, group)))
                {
                    layerAlpha = 1.0;
                    _seamPixels++;
                }

                r = wr / sum;
                g = wg / sum;
                b = wb / sum;
                f = k;
            }
            else if (combine == CombineRule.Max && group != 0)
            {
                // An overlap group: the pixel takes the largest coverage anywhere in the group and
                // the front-most member's colour — one layer, however many parts overlap.
                double largest = fragment.Coverage;
                uint color = fragment.Color;
                for (int k = fragment.Next; k >= 0;)
                {
                    ref Fragment member = ref _pool[k];
                    if (member.Key > slotKey)
                    {
                        break;
                    }

                    if (!member.Consumed
                        && (CombineRule)((member.Meta >> GroupBits) & 7) == CombineRule.Max
                        && (member.Meta & GroupMask) == group)
                    {
                        if (member.Coverage > largest)
                        {
                            largest = member.Coverage;
                        }

                        member.Consumed = true;
                    }

                    k = member.Next;
                }

                layerAlpha = largest;
                r = (color >> 16) & 0xFF;
                g = (color >> 8) & 0xFF;
                b = color & 0xFF;
                f = fragment.Next;
            }
            else
            {
                layerAlpha = fragment.Coverage;
                r = (fragment.Color >> 16) & 0xFF;
                g = (fragment.Color >> 8) & 0xFF;
                b = fragment.Color & 0xFF;
                f = fragment.Next;
            }

            double contribution = (1.0 - alpha) * layerAlpha;
            accR += contribution * r;
            accG += contribution * g;
            accB += contribution * b;
            alpha += contribution;
        }

        if (smokePending && alpha < Blend.WalkSaturation)
        {
            double smokeContribution = (1.0 - alpha) * smoke.Alpha;
            accR += smokeContribution * smoke.R;
            accG += smokeContribution * smoke.G;
            accB += smokeContribution * smoke.B;
            alpha += smokeContribution;
        }

        // The TERMINAL FUNCTION, evaluated ONLY where the resolve reaches it: a pixel the fragments
        // already cover opaquely never pays for it, and the arithmetic is the same either way
        // (Blend.Over at α ≥ 0.999 rounds its weight to 256/256 and returns the source exactly), so
        // this is a cost saving and not a second rule.
        uint result;
        if (alpha >= Blend.WalkSaturation)
        {
            // Saturated at Blend.WalkSaturation (0.99): the colour is renormalised by the
            // accumulated alpha, at most 2.6 LSB from the full walk.
            result = Pack(accR / alpha, accG / alpha, accB / alpha);
        }
        else if (slotKey != ulong.MaxValue)
        {
            // The opaque sprite is the terminal — folded in as the fully-covering layer the list
            // path would have walked to, in the SAME double accumulator, so a translucent
            // fragment over a slot pixel packs to exactly what it packs to over a list pixel.
            // (Blend.Over, the background's fixed-point blend, lands one LSB lower per channel.)
            double contribution = 1.0 - alpha;
            accR += contribution * ((slotColor >> 16) & 0xFF);
            accG += contribution * ((slotColor >> 8) & 0xFF);
            accB += contribution * (slotColor & 0xFF);
            alpha += contribution;
            result = Pack(accR / alpha, accG / alpha, accB / alpha);
        }
        else
        {
            result = background.At(in column, y);
            _backgroundPixels++;
            if (alpha > 0.0)
            {
                uint source = Pack(accR / alpha, accG / alpha, accB / alpha);
                result = Blend.Over(result, source, alpha);
            }
        }

        // The glow is a relative lightening of what is already there, so it is applied over the
        // resolved colour, BACK TO FRONT (the walk collected it front to back), and only where it is
        // in front of the nearest opaque surface — the depth test the scan raster made per pixel.
        for (int i = glowCount - 1; i >= 0; i--)
        {
            ref Fragment fragment = ref _pool[_glow[i]];
            if (fragment.Depth <= guardDepth)
            {
                continue;
            }

            result = _halo.Composite(result, fragment.Color, fragment.Coverage);
        }

        target.SetPixel(x, y, result);
    }

    /// <summary>Packs three 0…255 channels back into the target's channel order.</summary>
    private static uint Pack(double r, double g, double b) =>
        ((uint)Math.Clamp((int)Math.Round(r), 0, 255) << 16)
        | ((uint)Math.Clamp((int)Math.Round(g), 0, 255) << 8)
        | (uint)Math.Clamp((int)Math.Round(b), 0, 255);

    /// <summary>
    /// How many segments a disc of a given radius is polygonised with, so the rim never deviates by
    /// more than <see cref="DiscRimTolerance"/> of a pixel.
    /// </summary>
    /// <param name="radius">The screen radius in target pixels.</param>
    /// <remarks>
    /// A regular <c>n</c>-gon on a circle of radius <c>R</c> deviates from it by about
    /// <c>R·θ²/8</c> with <c>θ = 2π/n</c>, so <c>n ≈ 2π·√(R / 8·tol)</c> — 9 segments at one pixel
    /// of radius, 89 at a hundred, 281 at a thousand.  The work is <c>O(n)</c> against the
    /// <c>O(R²)</c> pixels the disc covers, so it is never the cost.
    /// </remarks>
    private static int SegmentsFor(double radius)
    {
        double n = 2.0 * Math.PI * Math.Sqrt(radius / (8.0 * DiscRimTolerance));
        if (!(n > MinDiscSegments))
        {
            return MinDiscSegments;
        }

        return n >= MaxDiscSegments ? MaxDiscSegments : (int)Math.Ceiling(n);
    }

    /// <summary>Fills the shape scratch with an axis-aligned quad.</summary>
    private void Quad(double x0, double y0, double x1, double y1, double invZ)
    {
        _shape[0] = new ScreenVertex(x0, y0, invZ);
        _shape[1] = new ScreenVertex(x1, y0, invZ);
        _shape[2] = new ScreenVertex(x1, y1, invZ);
        _shape[3] = new ScreenVertex(x0, y1, invZ);
    }

    /// <summary>One pixel's resolved volumetric smoke: alpha, colour (0…255) and 1/z.</summary>
    private readonly record struct SmokeLayer(double Alpha, double R, double G, double B, float InvZ);

    /// <summary>
    /// THE SPLAT (<see cref="SmokeRender.Splat"/>): one ball as a screen-space sprite, composited
    /// front to back into the tile's reduced-resolution cells.
    /// </summary>
    /// <param name="centre">The ball's centre in view space.</param>
    /// <param name="radius">Its radius in world units.</param>
    /// <param name="color">Its colour, packed.</param>
    /// <param name="density">The optical depth through its centre, <c>−ln(1 − c)</c>.</param>
    /// <remarks>
    /// The sprite is the circle of radius <c>r = R·f/z</c> about the projected centre, with the same
    /// profile the volumetric look uses (<c>n² = 1 − (d/r)²</c>, raised to <c>p/2</c>), and its
    /// alpha <c>1 − e^−k·w</c> from the LUT.  A cell's centre is sampled once per ball — no ray, no
    /// square root per cell — and the cell keeps, besides the front-to-back accumulators, the
    /// nearest and farthest depth any ball reached there (<c>z ∓ R·(1 − q)</c>), which is what the
    /// per-pixel depth fade in <see cref="SampleSplat"/> works from.  Every quantity is a function
    /// of the ABSOLUTE cell and the ball, and a ball is binned into every tile whose apron it
    /// touches (<c>SceneRenderer.EmitBallRecord</c>), so a cell computes the same in both tiles it
    /// belongs to: the picture stays tile- and thread-invariant.
    /// </remarks>
    public void SplatBall(Vec3 centre, double radius, uint color, double density)
    {
        RayModel ray = _style.Ray;
        if (!ray.IsValid || !(radius > 0.0) || !(density > 0.0) || !(centre.Z > 1.0))
        {
            return;
        }

        int scale = _style.SmokeScale;
        double invZ = 1.0 / centre.Z;
        double cx = ray.CentreX + (centre.X * ray.Focal * invZ);
        double cy = ray.CentreY - (centre.Y * ray.Focal * invZ);
        double r = radius * ray.Focal * invZ;
        if (r < 0.5 * scale)
        {
            r = 0.5 * scale;                         // a far puff still lands on one cell
        }

        // The cells whose centres (j + ½)·s, (i + ½)·s lie inside the circle, within the window.
        int iLo = Math.Max(_splatCellY0, (int)Math.Ceiling(((cy - r) / scale) - 0.5));
        int iHi = Math.Min(_splatCellY0 + _splatCellsY - 1, (int)Math.Floor(((cy + r) / scale) - 0.5));
        if (iHi < iLo)
        {
            return;
        }

        // SIMD — four cells of a row per step (Vector128<float>: NEON on ARM64, SSE on x86),
        // every lane through ONE code path: a lane outside the circle, past the row's end
        // or already saturated is MASKED and its cell stored back unchanged, so the picture does
        // not depend on where a row's groups fall.  The alpha 1 − e^−τ is a branch-free exp2
        // polynomial (Exp2Negative) rather than the table: no gather, no division.
        float invR2 = (float)(1.0 / (r * r));
        float k = (float)density;
        float cz = (float)centre.Z;
        float rad = (float)radius;
        float cr = (color >> 16) & 0xFF, cg = (color >> 8) & 0xFF, cb = color & 0xFF;
        int profile = _style.SmokeProfile;
        Vector128<float> lane = Vector128.Create(0f, 1f, 2f, 3f) * scale;
        Vector128<float> vInvR2 = Vector128.Create(invR2);
        Vector128<float> vK = Vector128.Create(k);
        Vector128<float> vCz = Vector128.Create(cz);
        Vector128<float> vRad = Vector128.Create(rad);
        Vector128<float> vCr = Vector128.Create(cr), vCg = Vector128.Create(cg), vCb = Vector128.Create(cb);
        Vector128<float> vSat = Vector128.Create((float)Blend.WalkSaturation);
        Vector128<float> one = Vector128<float>.One;
        Vector128<float> zero = Vector128<float>.Zero;
        Vector128<float> tileX0 = Vector128.Create((float)_originX), tileX1 = Vector128.Create((float)(_originX + _tileWidth));
        float tileY0 = _originY, tileY1 = _originY + _tileHeight;

        long candidates = 0, hits = 0;
        int minX = int.MaxValue, maxX = -1;
        float[] spTau = _spTau, spR = _spR, spG = _spG, spB = _spB, spW = _spW, spZ = _spZ, spZf = _spZf, spZb = _spZb;
        int cellsX = _splatCellsX;
        for (int i = iLo; i <= iHi; i++)
        {
            double dyD = ((i + 0.5) * scale) - cy;
            double d2 = (r * r) - (dyD * dyD);
            if (!(d2 > 0.0))
            {
                continue;
            }

            double half = Math.Sqrt(d2);
            int jLo = Math.Max(_splatCellX0, (int)Math.Ceiling(((cx - half) / scale) - 0.5));
            int jHi = Math.Min(_splatCellX0 + _splatCellsX - 1, (int)Math.Floor(((cx + half) / scale) - 0.5));
            if (jHi < jLo)
            {
                continue;
            }

            if (jLo < minX)
            {
                minX = jLo;
            }

            if (jHi > maxX)
            {
                maxX = jHi;
            }

            float rowY = (float)((i + 0.5) * scale);
            bool rowOwned = rowY >= tileY0 && rowY < tileY1;
            Vector128<float> vDy2 = Vector128.Create((float)(dyD * dyD));
            int rowBase = (i - _splatCellY0) * cellsX;
            candidates += jHi - jLo + 1;
            for (int j = jLo; j <= jHi; j += Vector128<float>.Count)
            {
                int index = rowBase + (j - _splatCellX0);
                Vector128<float> centreX = Vector128.Create((float)((j + 0.5) * scale)) + lane;
                Vector128<float> dx = centreX - Vector128.Create((float)cx);
                Vector128<float> q = ((dx * dx) + vDy2) * vInvR2;
                Vector128<float> tau = Vector128.LoadUnsafe(ref spTau[index]);
                Vector128<float> inRow = Vector128.LessThanOrEqual(Vector128.Create((float)j) + Vector128.Create(0f, 1f, 2f, 3f), Vector128.Create((float)jHi));
                Vector128<float> mask = Vector128.LessThan(q, one) & Vector128.LessThan(tau, vSat) & inRow;
                if (mask == zero)
                {
                    continue;
                }

                Vector128<float> n2 = Vector128.Max(one - q, zero);
                Vector128<float> weight = profile switch
                {
                    1 => Vector128.Sqrt(n2),
                    2 => n2,
                    4 => n2 * n2,
                    _ => n2 * n2 * n2,
                };
                Vector128<float> alpha = one - Exp2Negative(vK * weight);
                Vector128<float> contribution = Vector128.ConditionalSelect(mask, (one - tau) * alpha, zero);

                Vector128<float> w = Vector128.LoadUnsafe(ref spW[index]);
                Vector128<float> touched = Vector128.GreaterThan(w, zero);
                Vector128<float> halfChord = vRad * n2;
                Vector128<float> zf = vCz - halfChord, zb = vCz + halfChord;
                Vector128<float> oldZf = Vector128.LoadUnsafe(ref spZf[index]);
                Vector128<float> oldZb = Vector128.LoadUnsafe(ref spZb[index]);
                Vector128<float> newZf = Vector128.ConditionalSelect(touched, Vector128.Min(oldZf, zf), zf);
                Vector128<float> newZb = Vector128.ConditionalSelect(touched, Vector128.Max(oldZb, zb), zb);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(mask, newZf, oldZf), ref spZf[index]);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(mask, newZb, oldZb), ref spZb[index]);

                Vector128.StoreUnsafe(tau + contribution, ref spTau[index]);
                Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref spR[index]) + (contribution * vCr), ref spR[index]);
                Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref spG[index]) + (contribution * vCg), ref spG[index]);
                Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref spB[index]) + (contribution * vCb), ref spB[index]);
                Vector128.StoreUnsafe(w + contribution, ref spW[index]);
                Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref spZ[index]) + (contribution * vCz), ref spZ[index]);

                // The census counts a cell for the ONE tile that owns its centre (an apron cell is
                // computed by two tiles): rows are decided per row, columns per lane.
                if (rowOwned)
                {
                    Vector128<float> owned = mask & Vector128.GreaterThanOrEqual(centreX, tileX0) & Vector128.LessThan(centreX, tileX1);
                    hits += System.Numerics.BitOperations.PopCount(owned.ExtractMostSignificantBits());
                }
            }
        }

        if (maxX >= 0)
        {
            if (minX < _splatMinX)
            {
                _splatMinX = minX;
            }

            if (maxX > _splatMaxX)
            {
                _splatMaxX = maxX;
            }

            if (iLo < _splatMinY)
            {
                _splatMinY = iLo;
            }

            if (iHi > _splatMaxY)
            {
                _splatMaxY = iHi;
            }

            // The tile PIXELS this sprite can reach through the upsample: its circle plus one cell.
            int pxLo = Math.Max(_clipX0, (int)Math.Floor(cx - r - scale));
            int pxHi = Math.Min(_clipX1, (int)Math.Ceiling(cx + r + scale));
            int pyLo = Math.Max(_clipY0, (int)Math.Floor(cy - r - scale)) - _originY;
            int pyHi = Math.Min(_clipY1, (int)Math.Ceiling(cy + r + scale)) - _originY;
            for (int x = pxLo; x <= pxHi; x++)
            {
                int localX = x - _originX;
                if (pyLo < _columnFirst[localX])
                {
                    _columnFirst[localX] = pyLo;
                }

                if (pyHi > _columnLast[localX])
                {
                    _columnLast[localX] = pyHi;
                }
            }
        }

        _candidates += candidates;
        _inserted += hits;
    }

    /// <summary>
    /// <c>e^−t</c> for <c>t ≥ 0</c>, four lanes, branch-free: <c>2^x</c> with <c>x = −t·log₂e</c> split
    /// into its integer part (into the float's exponent field) and a degree-4 polynomial of the
    /// fraction (max error ~4e-6 — far below a LSB after the alpha).  No division, no table.
    /// </summary>
    private static Vector128<float> Exp2Negative(Vector128<float> t)
    {
        Vector128<float> x = Vector128.Max(t * Vector128.Create(-1.4426950409f), Vector128.Create(-126f));
        Vector128<float> xi = Vector128.Floor(x);
        Vector128<float> f = x - xi;
        // 2^f ≈ 1 + f·(0.6931472 + f·(0.2402265 + f·(0.0555041 + f·0.0096181)))
        Vector128<float> p = Vector128.Create(0.0096181f);
        p = (p * f) + Vector128.Create(0.0555041f);
        p = (p * f) + Vector128.Create(0.2402265f);
        p = (p * f) + Vector128.Create(0.6931472f);
        p = (p * f) + Vector128<float>.One;
        Vector128<int> exponent = Vector128.ShiftLeft(Vector128.ConvertToInt32(xi) + Vector128.Create(127), 23);
        return p * exponent.AsSingle();
    }

    /// <summary>
    /// One pixel's smoke from the splat buffer: bilinear over the four cells about the pixel's
    /// centre, then faded against the pixel's opaque depth and split at its nearest fragment by
    /// the fraction of the smoke's depth extent in front of each — the soft-particle law, which
    /// never pops.
    /// </summary>
    private void SampleSplat(int x, int y, int index, float guard, float nearest, out SmokeLayer front, out SmokeLayer back)
    {
        _ = index;
        front = default;
        back = default;
        int scale = _style.SmokeScale;
        double fx = ((x + 0.5) / scale) - 0.5;
        double fy = ((y + 0.5) / scale) - 0.5;
        int j0 = (int)Math.Floor(fx), i0 = (int)Math.Floor(fy);
        double tx = fx - j0, ty = fy - i0;
        int c00 = ((i0 - _splatCellY0) * _splatCellsX) + (j0 - _splatCellX0);
        int c10 = c00 + 1, c01 = c00 + _splatCellsX, c11 = c01 + 1;
        double w00 = (1.0 - tx) * (1.0 - ty), w10 = tx * (1.0 - ty), w01 = (1.0 - tx) * ty, w11 = tx * ty;

        double alpha = (w00 * _spTau[c00]) + (w10 * _spTau[c10]) + (w01 * _spTau[c01]) + (w11 * _spTau[c11]);
        if (!(alpha > 0.0))
        {
            return;
        }

        double r = (w00 * _spR[c00]) + (w10 * _spR[c10]) + (w01 * _spR[c01]) + (w11 * _spR[c11]);
        double g = (w00 * _spG[c00]) + (w10 * _spG[c10]) + (w01 * _spG[c01]) + (w11 * _spG[c11]);
        double b = (w00 * _spB[c00]) + (w10 * _spB[c10]) + (w01 * _spB[c01]) + (w11 * _spB[c11]);
        double w = (w00 * _spW[c00]) + (w10 * _spW[c10]) + (w01 * _spW[c01]) + (w11 * _spW[c11]);
        double z = (w00 * _spZ[c00]) + (w10 * _spZ[c10]) + (w01 * _spZ[c01]) + (w11 * _spZ[c11]);
        double zFront = double.MaxValue, zBack = 0.0;
        Extent(c00, ref zFront, ref zBack);
        Extent(c10, ref zFront, ref zBack);
        Extent(c01, ref zFront, ref zBack);
        Extent(c11, ref zFront, ref zBack);
        double zMean = z / w;
        double thickness = Math.Max(zBack - zFront, 1e-6);

        // The fraction of the smoke's depth extent in front of a plane at z.
        double visible = guard > 0f ? Math.Clamp(((1.0 / guard) - zFront) / thickness, 0.0, 1.0) : 1.0;
        double frontFraction = nearest > 0f ? Math.Min(Math.Clamp(((1.0 / nearest) - zFront) / thickness, 0.0, 1.0), visible) : visible;
        double inv = 1.0 / alpha;
        front = LayerOf(x, y, alpha * frontFraction, r * inv, g * inv, b * inv, 0f);
        double backAlpha = alpha * (visible - frontFraction);
        if (backAlpha > 0.0)
        {
            // Behind the nearest fragment by construction: placed at the smoke's mean depth or
            // just behind that fragment, whichever is farther.
            float invZ = (float)Math.Min(1.0 / Math.Max(zMean, 1.0), nearest * 0.999);
            back = LayerOf(x, y, backAlpha, r * inv, g * inv, b * inv, invZ);
        }
    }

    private void Extent(int cell, ref double zFront, ref double zBack)
    {
        if (_spW[cell] > 0f)
        {
            if (_spZf[cell] < zFront)
            {
                zFront = _spZf[cell];
            }

            if (_spZb[cell] > zBack)
            {
                zBack = _spZb[cell];
            }
        }
    }

    /// <summary>A smoke layer from an alpha and a colour (0…255), dithered under the retro look.</summary>
    private SmokeLayer LayerOf(int x, int y, double alpha, double r, double g, double b, float invZ)
    {
        if (!(alpha > 0.0))
        {
            return default;
        }

        double shown = _style.Dither ? OrderedDither.Quantise(x, y, alpha) : alpha;
        return shown > 0.0 ? new SmokeLayer(shown, r, g, b, invZ) : default;
    }

    /// <summary>
    /// One tile pixel's volumetric accumulators, FRONT (in front of the pixel's nearest stored
    /// fragment, or all of it) and BACK: τ and the τ-weighted colour and depth sums.
    /// </summary>
    private struct TauCell
    {
        /// <summary>1 − transmittance so far (0 = untouched): the front layer's alpha.</summary>
        public double Tau;
        public double R;
        public double G;
        public double B;
        public double W;      // Σ contributions, for the depth's weighting
        public double Z;      // Σ contribution × mid-chord depth
        public double BackTau;
        public double BackR;
        public double BackG;
        public double BackB;
        public double BackW;
        public double BackZ;
    }

    /// <summary>
    /// One smoke layer from its accumulators — <paramref name="alpha"/> is already <c>1 − T</c> and
    /// the colour sums are premultiplied by the contributions, so the colour is their ratio; a zero
    /// alpha is no layer.  Under the retro look the alpha is quantised through the ordered matrix
    /// at the pixel, exactly as a disc's would be.
    /// </summary>
    private SmokeLayer Layer(int x, int y, double alpha, double r, double g, double b, double w, double z)
    {
        if (!(alpha > 0.0) || !(w > 0.0))
        {
            return default;
        }

        double shown = _style.Dither ? OrderedDither.Quantise(x, y, alpha) : alpha;
        if (!(shown > 0.0))
        {
            return default;
        }

        double inv = 1.0 / alpha;
        return new SmokeLayer(shown, r * inv, g * inv, b * inv, (float)(w / z));
    }

    /// <summary>
    /// THE VOLUMETRIC BALL (<see cref="AlphaMode.Volumetric"/>): accumulates, into every tile
    /// pixel whose ray passes through the ball, the optical depth of the chord.
    /// </summary>
    /// <param name="centre">The ball's centre in view space.</param>
    /// <param name="radius">Its radius in world units.</param>
    /// <param name="color">Its colour, packed in the target's channel order.</param>
    /// <param name="density">
    /// The optical depth through the ball's centre, <c>k = −ln(1 − c)</c> for the record's alpha
    /// <c>c</c> (<c>popcount/8 × opacity × density</c>, <c>DisplayPrimitive.BallDensity</c>): so a
    /// lone ball seen through its centre has exactly alpha <c>c</c>, and the profile
    /// <c>n^p</c> of the normalised chord shapes it towards the rim.
    /// </param>
    /// <remarks>
    /// Per pixel: the ray <c>(u, v, 1)·t</c> (<see cref="RayModel"/>) meets the sphere where
    /// <c>t = (b ∓ √(b² − |d|²(|C|² − R²))) / |d|²</c>, <c>b = d·C</c>; the chord's z-interval is
    /// clipped to the near plane and to the pixel's OPAQUE depth (the guard, 1/z), so an aeroplane
    /// inside the column occludes exactly the smoke behind it.  τ accumulates ADDITIVELY over the
    /// balls (independent puffs overlapping are denser), the colour by
    /// τ-weight, and the chord's mid-depth by τ-weight for the layer's placement.  A pixel whose τ
    /// has reached <see cref="TauCutoff"/> is skipped — the ray has terminated.  Every quantity is
    /// a pure function of the absolute pixel and the ball, so the picture is tile- and
    /// thread-invariant like everything else in this raster.
    /// </remarks>
    public void AccumulateBall(Vec3 centre, double radius, uint color, double density)
    {
        RayModel ray = _style.Ray;
        if (!ray.IsValid || !(radius > 0.0) || !(density > 0.0) || !(centre.Z > 0.0))
        {
            return;
        }

        double k = density;                            // the optical depth through the centre
        double rr = radius * radius;
        double cc = centre.Dot(centre) - rr;           // |C|² − R²; > 0 while the eye is outside
        if (!(cc > 0.0))
        {
            return;                                    // the eye is inside the ball: not drawn (WHAT rule)
        }

        // THE EXACT SILHOUETTE.  A ray (u, v, 1) meets the sphere iff disc(u, v) = b² − |d|²·cc > 0
        // with b = u·Cx + v·Cy + Cz, |d|² = 1 + u² + v².  In v that is a quadratic
        //   (Cy² − cc)·v² + 2·A·Cy·v + (A² − cc·(1 + u²)) > 0,  A = u·Cx + Cz,
        // and the rows of a column are exactly the v between its roots; its own discriminant,
        // 4·cc·[A² + (Cy² − cc)(1 + u²)] > 0, is a quadratic in u whose roots bound the columns:
        //   (R² − Cz²)·u² + 2·Cx·Cz·u + (R² − Cx²) > 0.
        // So no pixel outside the ball's outline is ever visited — the candidate count IS the
        // silhouette's area, as the soft disc's is.
        EnsureRayTable(ray);
        double au = rr - (centre.Z * centre.Z);
        double bu = 2.0 * centre.X * centre.Z;
        double gu = rr - (centre.X * centre.X);
        if (!(au < 0.0))
        {
            return;                                    // the ball reaches past the eye plane: skip (never emitted)
        }

        double du = (bu * bu) - (4.0 * au * gu);
        if (!(du > 0.0))
        {
            return;
        }

        double sq = Math.Sqrt(du);
        double uLo = (-bu + sq) / (2.0 * au);          // au < 0: the roots come out swapped
        double uHi = (-bu - sq) / (2.0 * au);
        int xStart = Math.Max(_clipX0, (int)Math.Floor(ray.CentreX + (uLo * ray.Focal) - 0.5));
        int xEnd = Math.Min(_clipX1, (int)Math.Ceiling(ray.CentreX + (uHi * ray.Focal) - 0.5));
        if (xEnd < xStart)
        {
            return;
        }

        double r = (color >> 16) & 0xFF, g = (color >> 8) & 0xFF, b = color & 0xFF;
        double av = (centre.Y * centre.Y) - cc;        // < 0 whenever au < 0 (Cz² > R² ⇒ Cx²+Cz² > R²)
        double invRr = 1.0 / rr;
        bool mayClipNear = centre.Z - radius < 1.0;
        int profile = _style.SmokeProfile;
        long candidates = 0, hits = 0;    // the counters stay in registers; the fields take them once
        TauCell[] cells = _tau;
        float[] guardDepth = _guardDepth;
        float[] nearest = _nearest;
        double[] rayV = _rayV;
        double[] rayInvDd = _rayInvDd;
        for (int x = xStart; x <= xEnd; x++)
        {
            int localX = x - _originX;
            double u = _rayU[localX];
            double aa = (u * centre.X) + centre.Z;
            double bv = 2.0 * aa * centre.Y;
            double gv = (aa * aa) - (cc * (1.0 + (u * u)));
            double dv = (bv * bv) - (4.0 * av * gv);
            if (!(dv > 0.0))
            {
                continue;
            }

            double sv = Math.Sqrt(dv);
            double vLo = (-bv + sv) / (2.0 * av);      // av < 0: swapped roots, vLo < vHi
            double vHi = (-bv - sv) / (2.0 * av);
            // screen y = CentreY − v·f − ½ ⇒ larger v is a SMALLER y
            int yStart = Math.Max(_clipY0, (int)Math.Ceiling(ray.CentreY - (vHi * ray.Focal) - 0.5));
            int yEnd = Math.Min(_clipY1, (int)Math.Floor(ray.CentreY - (vLo * ray.Focal) - 0.5));
            if (yEnd < yStart)
            {
                continue;
            }

            int columnBase = localX * _tileHeight;
            int first = int.MaxValue, last = -1;
            for (int y = yStart; y <= yEnd; y++)
            {
                int localY = y - _originY;
                int index = columnBase + localY;
                candidates++;
                ref TauCell cell = ref cells[index];
                if (cell.Tau >= Blend.WalkSaturation)
                {
                    continue;    // the ray has terminated (the front layer alone is opaque)
                }

                double v = rayV[localY];
                double invDd = rayInvDd[index];
                double dd = 1.0 + (u * u) + (v * v);
                double bb = (u * centre.X) + (v * centre.Y) + centre.Z;
                double disc = (bb * bb) - (dd * cc);
                if (!(disc > 0.0))
                {
                    continue;
                }

                // n² = (chord / 2R)² = disc / (|d|²·R²) — the profile needs no square root for an
                // even exponent, and the chord's midpoint b/|d|² places the layer without one either.
                double n2 = disc * invDd * invRr;
                double weight = profile switch
                {
                    1 => Math.Sqrt(n2),
                    2 => n2,
                    4 => n2 * n2,
                    6 => n2 * n2 * n2,
                    _ => Math.Pow(n2, 0.5 * profile),
                };
                double mid = bb * invDd;
                double tau = k * weight;

                // Clipping and splitting — only where an opaque surface, a stored fragment or the
                // near plane cuts the chord (the silhouette pixels of whatever is in the smoke).
                float guard = guardDepth[index];
                float split = nearest[index];
                if (guard > 0f || split > 0f || mayClipNear)
                {
                    double s = Math.Sqrt(disc);
                    double t0 = (bb - s) * invDd;
                    double t1 = (bb + s) * invDd;
                    double full = t1 - t0;
                    if (t0 < 1.0)
                    {
                        t0 = 1.0;
                    }

                    if (guard > 0f)
                    {
                        double opaqueZ = 1.0 / guard;
                        if (t1 > opaqueZ)
                        {
                            t1 = opaqueZ;
                        }
                    }

                    if (!(t1 > t0))
                    {
                        continue;
                    }

                    double perLength = tau / full;
                    if (split > 0f)
                    {
                        double splitZ = 1.0 / split;
                        if (splitZ < t1)
                        {
                            // The part behind the nearest fragment → the BACK layer, composited
                            // front to back in its own accumulators.
                            double b0 = Math.Max(t0, splitZ);
                            double backAlpha = OpacityOf(perLength * (t1 - b0));
                            double backContribution = (1.0 - cell.BackTau) * backAlpha;
                            cell.BackTau += backContribution;
                            cell.BackR += backContribution * r;
                            cell.BackG += backContribution * g;
                            cell.BackB += backContribution * b;
                            cell.BackW += backContribution;
                            cell.BackZ += backContribution * 0.5 * (b0 + t1);
                            t1 = splitZ;
                            if (!(t1 > t0))
                            {
                                hits++;
                                continue;
                            }
                        }
                    }

                    tau = perLength * (t1 - t0);
                    mid = 0.5 * (t0 + t1);
                }

                // FRONT TO BACK: the balls arrive near → far, so this ball's alpha 1 − e^−τ is
                // weighted by what is still transmitted, T = 1 − Tau, and Tau grows by it.
                double layerAlpha = OpacityOf(tau);
                double contribution = (1.0 - cell.Tau) * layerAlpha;
                cell.Tau += contribution;
                cell.R += contribution * r;
                cell.G += contribution * g;
                cell.B += contribution * b;
                cell.W += contribution;
                cell.Z += contribution * mid;
                hits++;
                if (localY < first)
                {
                    first = localY;
                }

                last = localY;
            }

            if (last >= 0)
            {
                if (first < _columnFirst[localX])
                {
                    _columnFirst[localX] = first;
                }

                if (last > _columnLast[localX])
                {
                    _columnLast[localX] = last;
                }
            }
        }

        _candidates += candidates;
        _inserted += hits;
    }

    /// <summary>The per-column <c>u</c> and per-row <c>v</c> of the tile's pixel rays, built once per tile.</summary>
    private void EnsureRayTable(in RayModel ray)
    {
        if (_rayTableValid && _rayTableOriginX == _originX && _rayTableOriginY == _originY)
        {
            return;
        }

        if (_rayV.Length < _tileHeight)
        {
            _rayV = new double[Math.Max(_tileHeight, 64)];
        }

        for (int lx = 0; lx < _tileWidth; lx++)
        {
            _rayU[lx] = (_originX + lx + 0.5 - ray.CentreX) / ray.Focal;
        }

        for (int ly = 0; ly < _tileHeight; ly++)
        {
            _rayV[ly] = -(_originY + ly + 0.5 - ray.CentreY) / ray.Focal;
        }

        for (int lx = 0; lx < _tileWidth; lx++)
        {
            double u = _rayU[lx];
            int columnBase = lx * _tileHeight;
            for (int ly = 0; ly < _tileHeight; ly++)
            {
                double v = _rayV[ly];
                _rayInvDd[columnBase + ly] = 1.0 / (1.0 + (u * u) + (v * v));
            }
        }

        _rayTableValid = true;
        _rayTableOriginX = _originX;
        _rayTableOriginY = _originY;
    }

    /// <summary>One (primitive, pixel) pair: what the resolve composites.</summary>
    private struct Fragment
    {
        /// <summary>The walk order — see <see cref="BeginPrimitive"/>.</summary>
        public ulong Key;

        /// <summary>The fraction of the pixel it covers, times the primitive's own coverage.</summary>
        public float Coverage;

        /// <summary><c>1/z</c> at the pixel's centre.</summary>
        public float Depth;

        /// <summary>Its colour, packed in the target's channel order.</summary>
        public uint Color;

        /// <summary>The overlap group in the low bits, the combine rule above them.</summary>
        public int Meta;

        /// <summary>The next fragment of this pixel, further back; −1 at the end.</summary>
        public int Next;

        /// <summary>Whether an earlier <see cref="CombineRule.Max"/> layer already took it in.</summary>
        public bool Consumed;
    }
}
