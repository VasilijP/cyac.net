using System.Security.Cryptography;
using CYAC.Port.Core.Primitives;

namespace CYAC.Port.Core.Sim.Combat.Geometry;

/// <summary>
/// Which per-node <c>rate · dt &gt;&gt; 8</c> product a <see cref="NodeDtCarry"/> remainder belongs to. One channel
/// per CALL SITE, not per quantity: Case 9 steps the elevation twice a pass on two different words (<c>[0xED50]</c>
/// and the swapped <c>[0xED89]</c>), and each keeps its own fraction.
/// </summary>
public enum NodeDtChannel : byte
{
    /// <summary><see cref="EngagementSlotAngleUpdate"/> — the heading turn (<c>image@0x06851</c>).</summary>
    Heading,

    /// <summary><see cref="EngagementSlotAngleUpdate"/> — the elevation step (<c>image@0x0699A</c>).</summary>
    Elevation,

    /// <summary><see cref="EngagementSlotAngleUpdate"/> — the bank step (<c>image@0x06B6D</c>).</summary>
    Bank,

    /// <summary>Case 7, the evasive break's climb (<c>image@0x0440C</c>).</summary>
    EvasiveElevation,

    /// <summary>Case 7, the evasive break's roll-out (<c>image@0x04415</c>).</summary>
    EvasiveBank,

    /// <summary>Case 8, the shallow pursuit's nose-down nudge (<c>image@0x04539</c>).</summary>
    NudgeElevation,

    /// <summary>Case 9, the elevation step on the swapped <c>[0xED89]</c> word (<c>image@0x045E0</c>).</summary>
    LoiterShadowElevation,

    /// <summary>Case 9, the live elevation step (<c>image@0x04600</c>).</summary>
    LoiterElevation,

    /// <summary>Case 9, the heading walk to 0 (<c>image@0x04603</c>).</summary>
    LoiterHeading,

    /// <summary>Case 9, the roll-out (<c>image@0x04619</c>).</summary>
    LoiterBank,

    /// <summary>Case 9, the <c>0x32 · dt</c> walk toward the sentinel X (<c>image@0x04676</c>).</summary>
    LoiterWalk,

    /// <summary><see cref="EngagementSpeed.StepToward"/> — the pre-decay above the ceiling (<c>image@0x04A74</c>).</summary>
    SpeedDecay,

    /// <summary><see cref="EngagementSpeed.StepToward"/> — the increase arm (<c>image@0x04AF1</c>).</summary>
    SpeedIncrease,

    /// <summary><see cref="EngagementSlotAngleUpdate"/>'s arc decay unit (<c>image@0x06BE4</c>).</summary>
    ArcDecay,

    /// <summary>Phase 6 (<see cref="EnemySpawnAngleInit"/>) — the tumble's heading.</summary>
    TumbleHeading,

    /// <summary>Phase 6 — the tumble's elevation (either arm).</summary>
    TumbleElevation,

    /// <summary>Phase 6 — the tumble's bank.</summary>
    TumbleBank,

    /// <summary>Phase 6, default arm — the shadow heading <c>[0xED86]</c>.</summary>
    TumbleShadowHeading,

    /// <summary>Phase 6, default arm — the elevation step on the swapped shadow <c>[0xED88]</c>.</summary>
    TumbleShadowElevation,
}

/// <summary>
/// The AI's SUB-UNIT CARRY (quirk <c>ai-dt-carry</c>): every per-node <c>rate · dt &gt;&gt; 8</c> the manoeuvring
/// engine scales by <c>g_engagement_node_dt_i16 [0xEDAE]</c> keeps the fraction the shift throws away and adds it to
/// the node's next product, so a slow rate still moves the aircraft.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> The original runs a far node every 2–4 s, so its dt is some 512–1,024 frame-time units and the
/// truncation is noise.  The port's play profile runs every node every step (<c>--ai-sleep-cap 0</c>), where dt is 5,
/// and <c>rate · 5 &gt;&gt; 8</c> is ZERO for every rate below 52.  For example an F-86 parked in phase
/// <c>0x0B</c> at its floor speed has base <c>[0xED8E]</c> = 156, so the elevation rate
/// (<see cref="EngagementAngleSteppers.BankSinScale"/>) is 39 and <c>39 · 5 &gt;&gt; 8 = 0</c> every step: it
/// holds its climb for the rest of the sortie.  With the carry it gets <c>39 · 5 / 256 ≈ 0.76</c> of a unit a
/// step, as the rate intends.
/// </para>
/// <para>
/// <b>The arithmetic.</b>  <c>q = ⌊(rate · dt + r) / 256⌋</c>, <c>r' = rate · dt + r − 256 q</c> with
/// <c>0 ≤ r' &lt; 256</c>.  The shift is arithmetic (a floor), so with <c>r = 0</c> this is the original's own product,
/// and over any run the sum of the steps is the floor of the sum of the exact products, whatever the sign.  A
/// channel is SETTLED (its remainder dropped) whenever its quantity reaches its target, so a fraction that was not
/// needed does not leak into the next manoeuvre.
/// </para>
/// <para>
/// <b>Identity.</b>  A node is its own pool object, <c>[0xED56]</c> (the engagement block's <c>+0x02</c>, staged by
/// <c>EngagementStateCopy.Snapshot</c>; the same word <c>EnemySpawnAngleInit</c> hands the destruction pool as the
/// owner).  A reused object reference can inherit a stale remainder, which is below one unit: harmless.
/// </para>
/// <para>
/// <b>Not the original.</b>  Off by default here, so verification and every existing recording run the
/// original's arithmetic; the host turns it on for play and records the choice in the session log.  When on, the remainders are
/// simulation state and are folded into <see cref="Recording.SessionStateHash"/>.
/// </para>
/// </remarks>
public sealed class NodeDtCarry
{
    private readonly Dictionary<uint, int> _remainders = [];

    /// <summary>Whether products carry their fraction; off = the original's truncation.</summary>
    public bool Enabled { get; set; }

    /// <summary>How many products the carry changed (a unit the plain shift would have dropped). Census only.</summary>
    public long Promotions { get; private set; }

    /// <summary>How many remainders are held now.</summary>
    public int Count => _remainders.Count;

    /// <summary>The slot of <paramref name="channel"/> for the node whose registers <paramref name="view"/> stages.</summary>
    /// <param name="view">The staged node.</param>
    /// <param name="channel">The call site.</param>
    /// <returns>The slot, or the plain (truncating) slot when the carry is off.</returns>
    public NodeDtCarrySlot For(EngagementAngleView view, NodeDtChannel channel) =>
        Enabled ? new NodeDtCarrySlot(this, Key(view.Registers.Word(0xED56), channel)) : default;

    /// <summary>Drops every remainder (a new sortie).</summary>
    public void Clear() => _remainders.Clear();

    /// <summary>Folds the remainders into a state hash, in key order.</summary>
    /// <param name="hash">The hash.</param>
    public void AppendTo(IncrementalHash hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        Span<byte> entry = stackalloc byte[8];
        foreach (KeyValuePair<uint, int> pair in _remainders.OrderBy(p => p.Key))
        {
            BitConverter.TryWriteBytes(entry, pair.Key);
            BitConverter.TryWriteBytes(entry[4..], pair.Value);
            hash.AppendData(entry);
        }
    }

    /// <summary><c>⌊(product + r) / 256⌋</c>, keeping the new remainder.</summary>
    internal int Shr8(uint key, int product)
    {
        _remainders.TryGetValue(key, out int remainder);
        int total = unchecked(product + remainder);
        int quotient = total >> 8;
        int left = total - (quotient << 8);
        if (left == 0)
        {
            _remainders.Remove(key);
        }
        else
        {
            _remainders[key] = left;
        }

        if (quotient != product >> 8)
        {
            Promotions++;
        }

        return quotient;
    }

    /// <summary>Drops one remainder: the quantity reached its target.</summary>
    internal void Settle(uint key) => _remainders.Remove(key);

    private static uint Key(ushort node, NodeDtChannel channel) => ((uint)node << 8) | (byte)channel;
}

/// <summary>
/// One node's remainder for one call site, or (the default value) the original's plain truncation.
/// </summary>
public readonly struct NodeDtCarrySlot
{
    private readonly NodeDtCarry? _carry;
    private readonly uint _key;

    internal NodeDtCarrySlot(NodeDtCarry carry, uint key)
    {
        _carry = carry;
        _key = key;
    }

    /// <summary>
    /// <c>muldiv16_signed_shr8 @image@0x11980</c>'s <c>(short)(a · b &gt;&gt; 8)</c>, carrying the fraction when the slot
    /// is live.
    /// </summary>
    /// <param name="a">The rate.</param>
    /// <param name="b">The per-node dt.</param>
    public short MulDiv16SignedShr8(short a, short b) =>
        _carry is null ? Fixed.MulDiv16SignedShr8(a, b) : unchecked((short)_carry.Shr8(_key, a * b));

    /// <summary>A 32-bit product's <c>&gt;&gt; 8</c>, carrying the fraction when the slot is live.</summary>
    /// <param name="product">The product.</param>
    public int Shr8(int product) => _carry is null ? product >> 8 : _carry.Shr8(_key, product);

    /// <summary>The quantity reached its target: drop the remainder.</summary>
    public void Settle() => _carry?.Settle(_key);
}
