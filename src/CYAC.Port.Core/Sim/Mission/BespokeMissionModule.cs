using System.Security.Cryptography;
using System.Text;
using CYAC.Port.Core.Model.Mission;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Lifecycle;

namespace CYAC.Port.Core.Sim.Mission;

/// <summary>The five shipped missions whose module the win-rule IR does not cover.</summary>
public enum BespokeMission
{
    /// <summary><c>ALONE.S</c> — "Alone, Unarmed, Unafraid": land at place 1.</summary>
    Alone,

    /// <summary><c>BOLO.S</c> — "Bolo": two F-4 kills; a radio call armed by the wingman's acquisition.</summary>
    Bolo,

    /// <summary><c>GAUNTLET.S</c> — "Gauntlet": land at place 0; a word kill counter only lectures.</summary>
    Gauntlet,

    /// <summary><c>INSTR.S</c> — "Instructor": two Sabre kills; three radio calls; damage-triggered group release.</summary>
    Instr,

    /// <summary><c>MOOLAH.S</c> — "Project Moolah": land at place 0; two timed radio calls.</summary>
    Moolah,
}

/// <summary>
/// The five BESPOKE mission modules (ALONE, BOLO, GAUNTLET, INSTR, MOOLAH), transcribed by hand from their
/// shipped x86 and run against the port's live sim state.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where the semantics come from.</b> The shipped module bytes; every poll's win flag, radio call and
/// pool write and every debrief match an 8086 run of the shipped blocks.  The widths are the module's own: byte counters that wrap, an
/// <c>i8</c> win compare, a 16-bit Manhattan sum, the split altitude test, signed and unsigned clock
/// compares exactly where the bytes put them.
/// </para>
/// <para>
/// <b>What it reads.</b>  The seams the IR evaluator uses: the player object in the pool arena
/// (<c>i32</c> x/y/z at <c>+0x6</c>/<c>+0xA</c>/<c>+0xE</c>, 1/256 ft), the named-place table
/// <c>g_named_place_coord_table [0xEE74]</c> (12 B per place) and the slot near-pointer table
/// <c>g_spawn_slot_nearptr_table [0xEE5A]</c> in the register file, the actors' engagement overlay at
/// object <c>+0x18</c> (hp <c>+0x1C</c>, acquisition target <c>+0x33</c>), and the class prototype's
/// <c>+9</c> initial hit points.  <b>What it writes:</b> the win flag through the pointer the hook passes,
/// and — INSTR only — the engine's own script-abort pair (<c>+0x3A := 0xFFFF</c>, <c>+0x26 := 0</c>) into
/// the pool records of a released group.  Nothing else.
/// </para>
/// <para>
/// <b>Live, not stored.</b>  The original's <c>get_debrief_text</c> re-runs the position test through the
/// player pointer the last poll stored; a debrief before the first poll reads <c>0000:0000</c>
/// (and fails safely).  The port reads the LIVE player object instead: the null read is an environment
/// accident, not a rule.  The pointer the last poll stored IS the live player object in
/// every other case, so the two agree from the first poll on.
/// </para>
/// <para>
/// <b>Texts</b> are never in this file: every radio call and debrief is read out of the shipped module
/// block (<c>data.trailer[].module_hex</c> of the mission document) at the module's own constant
/// <c>(offset, length)</c> pairs, which are the <c>iw</c>/<c>cx</c> immediates of its
/// <c>mov si,…</c> / <c>mov cx,…</c> copies.  A block whose SHA-256 is not the shipped one is not
/// recognised (<see cref="Recognises"/>): the offsets would then point into somebody else's bytes.
/// </para>
/// </remarks>
public sealed class BespokeMissionModule : IScoredMissionModule
{
    /// <summary>The named-place table <c>g_named_place_coord_table [0xEE74]</c>: 13 × (x, y, z) i32.</summary>
    public const int NamedPlaceTableAddress = LifecycleOffsets.SlotNearPtrTableEnd;

    /// <summary>Bytes per named place: three <c>i32</c>.</summary>
    public const int NamedPlaceBytes = 12;

    /// <summary>
    /// The Manhattan bound of the land-at-place helper, in 256-ft "hi" units: <c>cmp ax,0x2E / jg</c>
    /// (<c>asset:2b/ALONE.S@B+0x48</c>, B = 0xC4) — about 11,776 ft.
    /// </summary>
    public const short HomeDiamondHiUnits = 0x2E;

    /// <summary>
    /// The feet-byte bound of the split altitude test: <c>cmp byte es:[si+0xB],0x32 / ja</c>
    /// (<c>asset:2b/ALONE.S@B+0x25</c>) — so 0 ≤ y &lt; 51 ft passes on the ground side.
    /// </summary>
    public const byte HomeFeetByteLimit = 0x32;

    private static readonly Dictionary<string, (BespokeMission Mission, string Sha256)> Shipped =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // SHA-256 of each shipped module block (2b.lib, DOS v1.0 — v1.1 ships the same five).
            // Constants: they name the bytes, they are not them.
            ["ALONE.S"] = (BespokeMission.Alone, "b7cac8de4bbe5091c75481ba57b5a00bf15b5ac35f99a81242c89db6e5ad9fa4"),
            ["BOLO.S"] = (BespokeMission.Bolo, "f34a82f7dc85215d3a1ae27515f7aff2dc240f95741b1aac09c2dde1a15f2d3c"),
            ["GAUNTLET.S"] = (BespokeMission.Gauntlet, "5c7d597711f214205b98a5e9f822ee5f15c4117bd9f56b10b77a2bbb3d3dbd41"),
            ["INSTR.S"] = (BespokeMission.Instr, "3e47b45ccd764f68490f5e69579f9746f0868f184294866493087c9e3a08a6ec"),
            ["MOOLAH.S"] = (BespokeMission.Moolah, "3fc1dc94eb7fc1a3f6dd5c0abb27ed4341ed5b9a9937da634ed29d9046c25732"),
        };

    private readonly byte[] _block;
    private readonly HashSet<int> _radioOffsets;

    // ---- the module's own data (every variable starts at its file value: each load copies fresh bytes,
    //      image@0x0A343) ----------------------------------------------------------------------------
    private byte _kills;              // BOLO B+0x0C (byte)
    private ushort _killsWord;        // GAUNTLET B+0x0C (WORD)
    private byte _fired;              // BOLO B+0x3F
    private ushort _deadline = 0xFFFF; // BOLO B+0x40, file bytes FF FF = not armed
    private byte _k4;                 // INSTR B+0x0C
    private byte _k2;                 // INSTR B+0x0D
    private byte _said1;              // INSTR B+0x0E / MOOLAH B+0x0C
    private byte _said2;              // INSTR B+0x0F / MOOLAH B+0x0D
    private byte _said3;              // INSTR B+0x10
    private byte _released4;          // INSTR B+0x11
    private byte _released2;          // INSTR B+0x12

    /// <summary>Builds the module for one of the five.</summary>
    /// <param name="mission">Which of the five.</param>
    /// <param name="block">The shipped module block (the mission document's <c>module_hex</c>).</param>
    /// <param name="registers">The combat register file (win flag, slot table, place table).</param>
    /// <param name="arena">The object pool (player pose, actor overlays, INSTR's release writes).</param>
    /// <param name="prototypes">The class prototypes (<c>+9</c> initial hit points, INSTR).</param>
    public BespokeMissionModule(
        BespokeMission mission,
        ReadOnlySpan<byte> block,
        CombatRegisters? registers = null,
        PoolArena? arena = null,
        IEngagementPrototypes? prototypes = null)
    {
        Mission = mission;
        AssetName = mission switch
        {
            BespokeMission.Alone => "ALONE.S",
            BespokeMission.Bolo => "BOLO.S",
            BespokeMission.Gauntlet => "GAUNTLET.S",
            BespokeMission.Instr => "INSTR.S",
            _ => "MOOLAH.S",
        };
        _block = block.ToArray();
        _radioOffsets = [.. RadioOffsetsOf(mission)];
        Registers = registers;
        Arena = arena;
        Prototypes = prototypes;
    }

    /// <summary>
    /// The module for a mission, or null when the mission is not one of the five or its block is not the
    /// shipped one.
    /// </summary>
    /// <param name="definition">The mission.</param>
    /// <param name="registers">The combat register file.</param>
    /// <param name="arena">The object pool.</param>
    /// <param name="prototypes">The class prototypes.</param>
    public static BespokeMissionModule? TryCreate(
        MissionDefinition definition,
        CombatRegisters? registers = null,
        PoolArena? arena = null,
        IEngagementPrototypes? prototypes = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (ModuleBytes(definition) is not { } block || !Recognises(definition.AssetName, block))
        {
            return null;
        }

        return new BespokeMissionModule(Shipped[definition.AssetName].Mission, block, registers, arena, prototypes);
    }

    /// <summary>Whether the asset name is one of the five and the block is the one it shipped with.</summary>
    /// <param name="assetName">An asset name such as <c>"BOLO.S"</c> (case-insensitive).</param>
    /// <param name="block">The module block.</param>
    public static bool Recognises(string assetName, ReadOnlySpan<byte> block)
    {
        ArgumentNullException.ThrowIfNull(assetName);
        return Shipped.TryGetValue(assetName, out (BespokeMission Mission, string Sha256) entry)
            && string.Equals(Convert.ToHexStringLower(SHA256.HashData(block)), entry.Sha256, StringComparison.Ordinal);
    }

    /// <summary>The module block of a mission document's trailer, or null.</summary>
    /// <param name="definition">The mission.</param>
    public static byte[]? ModuleBytes(MissionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        foreach (Data.MissionTrailerItemDto item in definition.Model.Trailer ?? [])
        {
            if (item.ModuleHex is { Length: > 0 } hex)
            {
                return Convert.FromHexString(hex);
            }
        }

        return null;
    }

    /// <summary>Which of the five this is.</summary>
    public BespokeMission Mission { get; }

    /// <inheritdoc/>
    public string AssetName { get; }

    /// <summary>The register file (win flag, slot table, place table).</summary>
    public CombatRegisters? Registers { get; set; }

    /// <summary>The object pool.</summary>
    public PoolArena? Arena { get; set; }

    /// <summary>The class prototypes.</summary>
    public IEngagementPrototypes? Prototypes { get; set; }

    /// <summary>A module IS loaded for every mission (<c>image@0x0A322</c>).</summary>
    public bool IsInstalled => true;

    // ------------------------------------------------------------------------------- the census

    /// <inheritdoc/>
    public int CheckWinCalls { get; private set; }

    /// <summary>How many polls wrote the win flag.</summary>
    public int WinFlagWrites { get; private set; }

    /// <summary>Whether the LAST poll wrote the win flag (the original's per-call pulse).</summary>
    public bool LastPollWon { get; private set; }

    /// <inheritdoc/>
    public bool HasWon { get; private set; }

    /// <summary>How many <c>on_slot_destroyed</c> dispatches reached the module.</summary>
    public int SlotDestroyedCalls { get; private set; }

    /// <summary>How many <c>on_secondary_event</c> dispatches did (every body is empty).</summary>
    public int SecondaryEventCalls { get; private set; }

    /// <summary>How many radio calls the polls returned.</summary>
    public int RadioCalls { get; private set; }

    /// <summary>INSTR: how many actor records the group releases wrote.</summary>
    public int ReleaseWrites { get; private set; }

    /// <summary>
    /// The module's own variables at their block offsets — the readout's view (<c>MSEG:000C</c> …).
    /// </summary>
    public IReadOnlyList<(int Offset, int Value)> Variables => Mission switch
    {
        BespokeMission.Bolo => [(0x0C, _kills), (0x3F, _fired), (0x40, _deadline)],
        BespokeMission.Gauntlet => [(0x0C, _killsWord)],
        BespokeMission.Instr =>
        [
            (0x0C, _k4), (0x0D, _k2), (0x0E, _said1), (0x0F, _said2), (0x10, _said3),
            (0x11, _released4), (0x12, _released2),
        ],
        BespokeMission.Moolah => [(0x0C, _said1), (0x0D, _said2)],
        _ => [],
    };

    // ------------------------------------------------------------------------------- the exports

    /// <inheritdoc/>
    /// <remarks>
    /// <c>vtable[+0x02]</c>, the victim's slot index (<c>image@0x08CA2</c>).  Any attacker's kill reaches
    /// it, the BOLO wingman's included.
    /// </remarks>
    public void OnSlotDestroyed(ushort slotIndex)
    {
        SlotDestroyedCalls++;
        switch (Mission)
        {
            case BespokeMission.Bolo:
                // B+0x1A8: cmp word [bp+6],2 / jl — a SIGNED word compare; then inc byte cs:[0xC].
                if ((short)slotIndex >= 2)
                {
                    _kills = unchecked((byte)(_kills + 1));
                }

                break;

            case BespokeMission.Gauntlet:
                // B+0x258: inc word cs:[0xC] — every dispatched destruction, a WORD counter.
                _killsWord = unchecked((ushort)(_killsWord + 1));
                break;

            case BespokeMission.Instr:
                // B+0x2F6: cmp byte [bp+6],2 / jb, cmp byte [bp+6],5 / ja — the LOW BYTE, unsigned;
                // then inc byte cs:[0xC] (B+0x302) or inc byte cs:[0xD] (B+0x309).  +1 either way, as in
                // DOS.
                byte low = (byte)slotIndex;
                if (low < 2)
                {
                    break;
                }

                if (low <= 5)
                {
                    _k4 = unchecked((byte)(_k4 + 1));
                }
                else
                {
                    _k2 = unchecked((byte)(_k2 + 1));
                }

                break;

            default:
                // ALONE / MOOLAH: slot 1 is a frame with no body (B+0x1C0 / B+0x248).
                break;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Every one of the five slot-2 bodies is empty.</remarks>
    public void OnSecondaryEvent(ushort argument) => SecondaryEventCalls++;

    /// <inheritdoc/>
    /// <remarks>
    /// <c>vtable[+0x06]</c>, polled at clock 4, 8, 12, … (<c>image@0x08BF6..0x08C05</c>).  The win flag is
    /// written through <see cref="MissionHookArgs.AdvisoryFlagAddress"/> (<c>mov byte ss:[bx],1</c>); a
    /// radio call returns <c>DX:AX</c> = the evaluator's <see cref="WinRuleEvaluator.SyntheticModuleSegment"/>
    /// : the text's block offset — the same far-pointer path as the 46 IR missions.
    /// </remarks>
    public uint CheckWinCondition(in MissionHookArgs args)
    {
        CheckWinCalls++;
        LastPollWon = false;
        ushort clock = args.FrameCounter;
        ushort text = Mission switch
        {
            BespokeMission.Alone => PollLandAt(in args, place: 1, radio: false),
            BespokeMission.Gauntlet => PollLandAt(in args, place: 0, radio: false),
            BespokeMission.Moolah => PollLandAt(in args, place: 0, radio: true),
            BespokeMission.Bolo => PollBolo(in args, clock),
            _ => PollInstr(in args, clock),
        };

        if (text == 0)
        {
            return 0;
        }

        RadioCalls++;
        return ((uint)WinRuleEvaluator.SyntheticModuleSegment << 16) | text;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <c>vtable[+0x08]</c>, asked once after the flight loop when the pilot was not destroyed
    /// (<c>image@0x25BC2</c>).  It re-evaluates NOW — not latched.
    /// The position test reads the live player object (<see cref="CombatRegisters.PlayerObjectRef"/>) and
    /// the place table at its fixed address; the module's own arguments are ignored, as the original
    /// ignores them.
    /// </remarks>
    public WinRuleDebrief GetDebriefText()
    {
        ushort player = Registers?.PlayerObjectRef ?? 0;
        return Mission switch
        {
            // B+0x3E4..B+0x401: one of two texts.
            BespokeMission.Alone => AtPlace(player, NamedPlaceTableAddress, 1)
                ? Debrief(1, (0x22B, 0xB1))
                : Debrief(0, (0x2DC, 0xF9)),

            // B+0x444..B+0x464.
            BespokeMission.Bolo => BoloWon
                ? Debrief(1, (0x241, 0x149))
                : Debrief(0, (0x38A, 0xAC)),

            // B+0x498..B+0x4D0: part 1, the "However…" paragraph only when the WORD counter is non-zero,
            // then the one-byte NUL at B+0x3EB; AX = 1 either way.
            BespokeMission.Gauntlet => AtPlace(player, NamedPlaceTableAddress, 0)
                ? _killsWord != 0
                    ? Debrief(1, (0x2B9, 0x7C), (0x335, 0xB6), (0x3EB, 1))
                    : Debrief(1, (0x2B9, 0x7C), (0x3EB, 1))
                : Debrief(0, (0x3EC, 0x9E)),

            // B+0x6D4..B+0x705: success B as soon as one kill came from the four.
            BespokeMission.Instr => InstrWon
                ? _k4 != 0
                    ? Debrief(1, (0x558, 0xDB))
                    : Debrief(1, (0x4B8, 0xA0))
                : Debrief(0, (0x633, 0x92)),

            // B+0x590..B+0x5AD.
            _ => AtPlace(player, NamedPlaceTableAddress, 0)
                ? Debrief(1, (0x2E7, 0x1E2))
                : Debrief(0, (0x4C9, 0xB8)),
        };
    }

    /// <inheritdoc/>
    public string? ResolveText(uint farPointer)
    {
        if ((ushort)(farPointer >> 16) != WinRuleEvaluator.SyntheticModuleSegment)
        {
            return null;
        }

        int offset = (int)(farPointer & 0xFFFF);
        if (!_radioOffsets.Contains(offset) || offset >= _block.Length)
        {
            return null;
        }

        int end = Array.IndexOf(_block, (byte)0, offset);
        return Encoding.Latin1.GetString(_block, offset, (end < 0 ? _block.Length : end) - offset);
    }

    /// <summary>The block offsets of a mission's radio texts (the module's own <c>mov ax,iw</c>).</summary>
    /// <param name="mission">Which of the five.</param>
    public static IReadOnlyList<int> RadioOffsetsOf(BespokeMission mission) => mission switch
    {
        BespokeMission.Bolo => [0x0D],                 // B+0x22D
        BespokeMission.Instr => [0x13, 0x47, 0x84],    // B+0x44F / B+0x479 / B+0x4A3
        BespokeMission.Moolah => [0x0E, 0x3D],         // B+0x2B8 / B+0x2D2
        _ => [],
    };

    // ------------------------------------------------------------------------------ the five polls

    /// <summary>ALONE / GAUNTLET / MOOLAH's slot 3: store, test, (MOOLAH) two timed calls.</summary>
    private ushort PollLandAt(in MissionHookArgs args, int place, bool radio)
    {
        // ALONE B+0x1FE..B+0x21A, GAUNTLET B+0x28C..B+0x2AE, MOOLAH B+0x286..B+0x2A2: the far player
        // pointer and the places argument are stored, then `call at_home; jae; mov byte ss:[bx],1`.
        if (AtPlace(args.PlayerObjectOffset, args.NamedPlaceTable, place))
        {
            RaiseWin(in args);
        }

        if (!radio)
        {
            return 0;
        }

        // MOOLAH B+0x2A6..B+0x2D8: unsigned `jb` against 10 and 30, one call per poll.
        if (_said1 == 0 && args.FrameCounter >= 10)
        {
            _said1++;
            return 0x0E;
        }

        if (_said2 == 0 && args.FrameCounter >= 30)
        {
            _said2++;
            return 0x3D;
        }

        return 0;
    }

    /// <summary>BOLO's slot 3 (B+0x1D4..B+0x240).</summary>
    private ushort PollBolo(in MissionHookArgs args, ushort clock)
    {
        if (BoloWon)                                                    // B+0x1E2
        {
            RaiseWin(in args);
        }

        if (_fired != 0)                                                // B+0x1EE
        {
            return 0;
        }

        if (_deadline == 0xFFFF)                                        // B+0x1F6 cmp word cs:[0x40],-1
        {
            // B+0x1FE..B+0x210: the wingman = actor slot 1, its overlay +0x1B = object +0x33.
            ushort wing = SlotRef(in args, 1);
            if (ArenaWord(wing, 0x33) is { } target && target != 0)
            {
                _deadline = unchecked((ushort)(clock + 0x19));          // B+0x212..B+0x218
            }

            return 0;
        }

        if ((short)clock < (short)_deadline)                            // B+0x21E..B+0x226, signed jl
        {
            return 0;
        }

        _fired = unchecked((byte)(_fired + 1));                         // B+0x228
        return 0x0D;
    }

    /// <summary>INSTR's slot 3 (B+0x330..B+0x4B7, 111 instructions).</summary>
    private ushort PollInstr(in MissionHookArgs args, ushort clock)
    {
        if (InstrWon)                                                   // B+0x33E..B+0x346
        {
            RaiseWin(in args);
        }

        // B+0x350..B+0x3E4: the four (slots 2–5), released once, the first time any member's hp differs
        // from its prototype's initial hp.
        if (_released4 == 0 && (Damaged(in args, 2) || Damaged(in args, 3) || Damaged(in args, 4) || Damaged(in args, 5)))
        {
            _released4++;
            Release(in args, 2);
            Release(in args, 3);
            Release(in args, 4);
            Release(in args, 5);
        }

        // B+0x3EA..B+0x437: the pair (slots 6–7).
        if (_released2 == 0 && (Damaged(in args, 6) || Damaged(in args, 7)))
        {
            _released2++;
            Release(in args, 6);
            Release(in args, 7);
        }

        // B+0x43D..B+0x4A9: three one-shot calls; clock and altitude compares all UNSIGNED.
        if (_said1 == 0 && clock >= 0x14)
        {
            _said1++;
            return 0x13;
        }

        if (_said2 == 0 && clock >= 0x1B && clock <= 0x21 && PlayerAltitudeHi(args.PlayerObjectOffset) >= 0x71)
        {
            _said2++;
            return 0x47;
        }

        if (_said3 == 0 && clock >= 0x3C && clock <= 0x46 && PlayerAltitudeHi(args.PlayerObjectOffset) >= 0x61)
        {
            _said3++;
            return 0x84;
        }

        return 0;
    }

    // ------------------------------------------------------------------------------ the predicates

    /// <summary>BOLO's helper (B+0x42): <c>cmp byte cs:[0xC],2 / jl</c> — a SIGNED byte compare.</summary>
    private bool BoloWon => (sbyte)_kills >= 2;

    /// <summary>INSTR's helper (B+0xBC): <c>mov al,[0xC] / add al,[0xD] / cmp al,2 / jl</c>.</summary>
    private bool InstrWon => (sbyte)unchecked((byte)(_k4 + _k2)) >= 2;

    /// <summary>
    /// The land-at-place helper (ALONE B+0x12, GAUNTLET B+0x14, MOOLAH B+0x76): "on the deck near place k".
    /// </summary>
    /// <remarks>
    /// <code>
    /// cmp word es:[si+0xC],0 / jg  NO      ; altitude hi word (signed) &gt; 0
    /// cmp byte es:[si+0xB],0x32 / ja NO    ; feet byte (unsigned) &gt; 50
    /// mov ax,ss:[bx+2] / sub ax,es:[si+8] / jns / neg ax     ; |Δx hi|, 16-bit
    /// mov cx,ss:[bx+0xA] / sub cx,es:[si+0x10] / jns / neg cx ; |Δz hi|, 16-bit
    /// add ax,cx / cmp ax,0x2E / jg NO
    /// </code>
    /// A position test: a low pass counts.  The split altitude test is the DOS rule.
    /// </remarks>
    private bool AtPlace(ushort playerRef, ushort placeTable, int place)
    {
        if (Registers is not { } registers || Arena is not { } arena || !arena.Covers(playerRef, 0x12))
        {
            return false;
        }

        if ((short)arena.Word((ushort)(playerRef + 0x0C)) > 0)
        {
            return false;
        }

        if (arena.Byte((ushort)(playerRef + 0x0B)) > HomeFeetByteLimit)
        {
            return false;
        }

        int entry = placeTable + (NamedPlaceBytes * place);
        short dx = unchecked((short)(registers.Word(entry + 2) - arena.Word((ushort)(playerRef + 0x08))));
        if (dx < 0)
        {
            dx = unchecked((short)-dx);                                 // neg: 0x8000 stays negative
        }

        short dz = unchecked((short)(registers.Word(entry + 0x0A) - arena.Word((ushort)(playerRef + 0x10))));
        if (dz < 0)
        {
            dz = unchecked((short)-dz);
        }

        return unchecked((short)(dx + dz)) <= HomeDiamondHiUnits;
    }

    /// <summary>INSTR's inlined hit-point test: <c>mov al,es:[si+0x1C] / mov si,es:[si+0x18] / cmp al,ss:[si+9]</c>.</summary>
    private bool Damaged(in MissionHookArgs args, int slot)
    {
        ushort actor = SlotRef(in args, slot);
        if (Arena is not { } arena || Prototypes is not { } prototypes || actor == 0 || !arena.Covers(actor, 0x3C))
        {
            // A port guard: the five's registered slots are never 0.  The original would read the pool's
            // first record through a 0 pointer.
            return false;
        }

        return arena.Byte((ushort)(actor + 0x1C)) != prototypes.InitialHitPoints(arena.Word((ushort)(actor + 0x18)));
    }

    /// <summary>
    /// INSTR's release: the engine's own script-abort pair (<c>image@0x04E2C</c> / <c>image@0x04E32</c>)
    /// written into the actor's POOL record — <c>overlay+0x22</c> script PC := −1, <c>overlay+0x0E</c> := 0.
    /// </summary>
    private void Release(in MissionHookArgs args, int slot)
    {
        ushort actor = SlotRef(in args, slot);
        if (Arena is not { } arena || actor == 0 || !arena.Covers(actor, 0x3C))
        {
            return;
        }

        arena.SetWord((ushort)(actor + 0x3A), 0xFFFF);
        arena.SetWord((ushort)(actor + 0x26), 0);
        ReleaseWrites++;
    }

    private void RaiseWin(in MissionHookArgs args)
    {
        LastPollWon = true;
        HasWon = true;
        WinFlagWrites++;
        Registers?.SetByte(args.AdvisoryFlagAddress, 1);                // mov byte ss:[bx],1
    }

    private ushort SlotRef(in MissionHookArgs args, int slot) =>
        Registers?.Word(args.SlotNearPtrTable + (2 * slot)) ?? 0;

    private ushort? ArenaWord(ushort objectRef, int offset) =>
        Arena is { } arena && objectRef != 0 && arena.Covers((ushort)(objectRef + offset), 2)
            ? arena.Word((ushort)(objectRef + offset))
            : null;

    /// <summary>The player's altitude hi word, <c>word es:[bx+0xC]</c>, compared UNSIGNED by INSTR.</summary>
    private ushort PlayerAltitudeHi(ushort playerRef) => ArenaWord(playerRef, 0x0C) ?? 0;

    private WinRuleDebrief Debrief(ushort ax, params ReadOnlySpan<(int Offset, int Length)> pieces)
    {
        StringBuilder key = new StringBuilder();
        List<byte> bytes = [];
        foreach ((int offset, int length) in pieces)
        {
            if (key.Length > 0)
            {
                key.Append('+');
            }

            key.Append(offset.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
            bytes.AddRange(_block.AsSpan(offset, length));
        }

        return new WinRuleDebrief(key.ToString(), Encoding.Latin1.GetString([.. bytes]), ax);
    }
}
