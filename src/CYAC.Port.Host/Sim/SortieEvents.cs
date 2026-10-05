using System.Globalization;
using System.Text.Json;
using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Host.Sim;

/// <summary>What kind of moment a <see cref="SortieEvent"/> is (the JSON <c>kind</c> word in brackets).</summary>
public enum SortieEventKind
{
    /// <summary>[<c>kill</c>] The kill tally <c>[0xF106]</c> went up: an enemy was shot down.</summary>
    Kill,

    /// <summary>[<c>hit</c>] The player was hit: <c>g_player_damage_accum [0xF1CC]</c> went up.</summary>
    Hit,

    /// <summary>[<c>ejection</c>] Someone bailed out: a jettisoned CANOPY (<c>canopy [0x5030]</c>) appeared.</summary>
    Ejection,

    /// <summary>[<c>impact</c>] A falling wreck reached the ground and left the world (a bandit's crash).</summary>
    Impact,

    /// <summary>[<c>player</c>] The player's own fate machine left "flying": shot down, crashed, rammed or ejected.</summary>
    PlayerFate,

    /// <summary>[<c>landing</c>] The sortie ended with the aeroplane landed and stopped in a landing zone.</summary>
    Landing,

    /// <summary>[<c>radio</c>] a line reached the HUD message slot: a wingman's call, a script line, a damage or fire
    /// message (<see cref="Core.Sim.Session.CockpitRadio"/>).</summary>
    Radio,

    /// <summary>[<c>end</c>] The sortie was over: the debrief was decided.</summary>
    End,
}

/// <summary>One interesting moment of a replayed sortie.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Step">The simulation step count at which it was observed (the state after that many steps).</param>
/// <param name="Seconds">That step's simulated second: <c>Step × 5 / 256.1026</c> (the <c>--from</c>/<c>--to</c> clock).</param>
/// <param name="Text">A one-line description.</param>
/// <param name="Subject">The class name of the aeroplane involved (<c>fw190</c>, <c>p51</c>…), or null.</param>
/// <param name="ObjectRef">Its pool object reference, or 0.</param>
public sealed record SortieEvent(SortieEventKind Kind, long Step, double Seconds, string Text, string? Subject, ushort ObjectRef)
{
    /// <summary>The JSON word for <see cref="Kind"/>.</summary>
    public string Word => SortieEvents.WordOf(Kind);

    /// <summary>The console line: <c>  406.38 s  step  20,815  kill    kill #1: fw190 (0x4D05)</c>.</summary>
    public string Line => string.Create(
        CultureInfo.InvariantCulture,
        $"{Seconds,9:F2} s  step {Step,7:N0}  {Word,-9} {Text}");
}

/// <summary>
/// The EVENTS TIMELINE of a replayed sortie (<c>--replay-log &lt;log&gt; --events [out.json]</c>): kills, hits on the
/// player, ejections, wrecks reaching the ground, the player's own fate and the sortie's end, each with its step and
/// simulated second — how the "interesting spots" for <c>--movie --from/--to</c> are found.
/// </summary>
/// <remarks>
/// <para>
/// <b>Observation only.</b>  <see cref="Observe"/> is called after every step and READS: the combat register file,
/// the pool arena through <see cref="CombatSceneObjects.Live"/> and <see cref="CombatObjectView"/>, the fate machine
/// and the debrief watcher.  It writes nothing, so a replay with the watcher runs the same steps and verifies the same
/// checkpoints as one without it.
/// </para>
/// <para>
/// <b>What each event reads.</b>
/// </para>
/// <list type="bullet">
///   <item><description><b>kill</b> — the kill tally <c>[0xF106]</c> (<see cref="HitCensus.Kills"/>).  The victim is the
///   aeroplane whose engagement block entered the death phase this step (<c>+0x0D</c> = 6,
///   <see cref="SmokeTrail.DeathPhase"/>, <c>EngagementNodePass.Case6 @image@0x04708</c>) or was re-stamped with the
///   crater class by <c>engagement_kill_finalize @image@0x0C36B</c> (<see cref="SmokeTrail.KilledClassRecord"/>);
///   its type is the class record's own name (<see cref="ClassRecord.Name"/>, as it was the step before).  When
///   neither is seen, the victim is "unknown".  (The script VM's <c>0xD5 KILL_ACTOR</c> is NOT a kill: it clears an
///   effect-emitter row, <c>slot_4x19_clear_for_owner @image@0x0B582</c>, so it is not listed.)</description></item>
///   <item><description><b>hit</b> — <c>g_player_damage_accum [0xF1CC]</c> went up
///   (<c>weapon_fire_combat_loop @image@0x0F766</c>); the text gives the debrief's damage percentage
///   (<see cref="HitCensus.DamagePercent"/>).</description></item>
///   <item><description><b>ejection</b> — a new <c>canopy</c> object (<see cref="CombatSubsystemInit.CanopyClassRecord"/>,
///   spawned with the pilot and the seat, <c>image@0x2C32B</c>); who ejected is the aeroplane nearest to it (the
///   player included).</description></item>
///   <item><description><b>impact</b> — an object that was a falling wreck (<see cref="SmokeTrail.IsFallingWreck"/>) left
///   the live list: <c>engagement_slot_impact_and_depart @image@0x08BA6</c> at the ground.</description></item>
///   <item><description><b>player</b> — the fate machine (<see cref="PlayerFate"/>) left <c>Flying</c>, with its
///   cause.</description></item>
///   <item><description><b>landing</b> / <b>end</b> — the debrief watcher (<see cref="MissionOutcome"/>).</description></item>
/// </list>
/// </remarks>
public sealed class SortieEvents
{
    /// <summary>The events document's format string.</summary>
    public const string Format = "cyac-events/1";

    private readonly List<SortieEvent> _events = [];
    private readonly Dictionary<ushort, ushort> _classOf = [];
    private readonly Dictionary<ushort, bool> _dying = [];
    private readonly HashSet<ushort> _wrecks = [];
    private readonly HashSet<ushort> _canopies = [];

    // The combatants that were FLYING (engaged, not dying) at the previous observation: a kill whose victim never
    // entered the death phase is one of these that has vanished — an enemy that flew into the ground.
    private readonly Dictionary<ushort, bool> _flying = [];   // object → it was MOVING (an aeroplane, not a ground target)
    private readonly Dictionary<ushort, string> _names = [];
    private int _kills = -1;
    private int _radioSeen;
    private int _damage = -1;
    private PlayerFatePhase _fate = PlayerFatePhase.Flying;
    private bool _ended;

    /// <summary>Everything observed so far, in step order.</summary>
    public IReadOnlyList<SortieEvent> Events => _events;

    /// <summary>The kills only.</summary>
    public IEnumerable<SortieEvent> Kills => _events.Where(e => e.Kind == SortieEventKind.Kill);

    /// <summary>The JSON word of a kind.</summary>
    /// <param name="kind">The kind.</param>
    public static string WordOf(SortieEventKind kind) => kind switch
    {
        SortieEventKind.Kill => "kill",
        SortieEventKind.Hit => "hit",
        SortieEventKind.Ejection => "ejection",
        SortieEventKind.Impact => "impact",
        SortieEventKind.PlayerFate => "player",
        SortieEventKind.Landing => "landing",
        SortieEventKind.Radio => "radio",
        _ => "end",
    };

    /// <summary>Reads the session after one simulation step.  It writes nothing.</summary>
    /// <param name="session">The session.</param>
    public void Observe(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Mission is not { } mission)
        {
            return;
        }

        long step = session.StepsRun;
        double seconds = step * FlightSession.StepSeconds;
        CombatRegisters registers = mission.Combat.Registers;

        // ── the radio: every line that reached the slot this step ────────────────────────────────
        if (mission.Radio is { } radio)
        {
            for (; _radioSeen < radio.Log.Count; _radioSeen++)
            {
                Add(SortieEventKind.Radio, step, seconds, radio.Log[_radioSeen].Text, null, 0);
            }
        }

        PoolArena arena = mission.Combat.Arena;

        // ── one walk of the live pool: who is dying, which wrecks are falling, which canopies are new ──────────
        List<(ushort Ref, ushort Class, bool Killed)> newlyDying = [];
        List<CombatSceneObject> aircraft = [];
        HashSet<ushort> alive = [];
        HashSet<ushort> wrecksNow = [];
        List<CombatSceneObject> newCanopies = [];
        List<CombatSceneObject> everything = [];
        foreach (CombatSceneObject live in CombatSceneObjects.Live(registers, arena))
        {
            alive.Add(live.ObjectRef);
            everything.Add(live);
            if (live.ClassRecordRef == CombatSubsystemInit.CanopyClassRecord)
            {
                if (_canopies.Add(live.ObjectRef))
                {
                    newCanopies.Add(live);
                }

                continue;
            }

            if (live.IsPlayer)
            {
                aircraft.Add(live);
                continue;
            }

            if (!live.CarriesEngagement)
            {
                continue;
            }

            bool dying = SmokeTrail.IsFallingWreck(arena, live.ObjectRef);
            if (dying)
            {
                wrecksNow.Add(live.ObjectRef);
            }

            bool wasDying = _dying.TryGetValue(live.ObjectRef, out bool before) && before;
            if (dying && !wasDying)
            {
                // The class it had BEFORE the kill (engagement_kill_finalize re-stamps it with the crater's).
                ushort type = _classOf.TryGetValue(live.ObjectRef, out ushort previous) ? previous : live.ClassRecordRef;
                newlyDying.Add((live.ObjectRef, type, true));
            }

            _dying[live.ObjectRef] = dying;
            if (!dying && live.ClassRecordRef != SmokeTrail.KilledClassRecord)
            {
                _classOf[live.ObjectRef] = live.ClassRecordRef;
                aircraft.Add(live);
            }
        }

        // ── kills: the tally, with the victims seen entering the death phase ───────────────────────────────────
        HitCensus hits = mission.Hits;
        if (_kills < 0)
        {
            _kills = hits.Kills;
        }
        else if (hits.Kills > _kills)
        {
            int count = hits.Kills - _kills;
            List<ushort> crashed = [.. _flying.Keys.Where(f => !alive.Contains(f)).Order()];
            for (int k = 0; k < count; k++)
            {
                int number = _kills + k + 1;
                if (k < newlyDying.Count)
                {
                    (ushort victim, ushort type, _) = newlyDying[k];
                    string name = NameOf(type);
                    Add(SortieEventKind.Kill, step, seconds, $"kill #{number}: {name} (object 0x{victim:X4})", name, victim);
                }
                else if (crashed.Count > k - newlyDying.Count)
                {
                    // No death phase: the ground-impact arm of the engagement node pass (image@0x04834..0x04863, the
                    // five-conjunct low-altitude gate, then engagement_kill_tally_and_slot_dispatch @image@0x08738
                    // via image@0x04866) credits [0xF106] for ANY hostile combatant at ground level that departs — an
                    // aeroplane that flies into the ground (shot or not), or a ground target destroyed where it
                    // stands.  The object vanishes that step.
                    ushort victim = crashed[k - newlyDying.Count];
                    string name = _classOf.TryGetValue(victim, out ushort type) ? NameOf(type) : "combatant";
                    string how = _flying[victim] ? "flew into the ground" : "destroyed on the ground";
                    Add(SortieEventKind.Kill, step, seconds, $"kill #{number}: {name} {how} (object 0x{victim:X4})", name, victim);
                }
                else
                {
                    Add(SortieEventKind.Kill, step, seconds, $"kill #{number}: victim unknown", null, 0);
                }
            }

            _kills = hits.Kills;
        }

        _flying.Clear();
        foreach (CombatSceneObject combatant in aircraft.Where(a => !a.IsPlayer))
        {
            _flying[combatant.ObjectRef] = combatant.AirspeedFps > 0;
        }

        // ── hits on the player ─────────────────────────────────────────────────────────────────────────────────
        int accum = unchecked((short)hits.DamageAccum);
        if (_damage < 0)
        {
            _damage = Math.Max(0, accum);
        }
        else if (accum > _damage)
        {
            Add(
                SortieEventKind.Hit,
                step,
                seconds,
                string.Create(CultureInfo.InvariantCulture, $"player hit: +{accum - _damage} damage, now {hits.DamagePercent} %"),
                session.AircraftBasename,
                registers.PlayerObjectRef);
            _damage = accum;
        }

        // ── ejections: a new canopy; WHO is read from its destruction slot, not guessed ────────────────────────
        // A nearest-aircraft guess mis-credits both kinds of bail-out: the pilot's own eject1 object is born at the
        // canopy's very spot, 20 body units ahead of the parent — slot_ext_ptr_init_with_tag @image@0x2C447 — so
        // "nearest" finds the pilot, and a bandit's parent is a FALLING WRECK, which the aircraft list leaves out.
        // The slot says it: the canopy is ext_ptr_c (+0x08) of the s_object_slot that
        // slot_alloc_and_activate @image@0x2C4F6 armed, whose +0x01 is the PLAYER-OWNED byte (mov [si+1],al
        // @image@0x2C537): 1 from the player's Shift-E arm (push 1 before the call at image@0x01338), 0 from a
        // bandit's death phase (the literal 0 pushed in enemy_spawn_with_angle_pos_init, image@0x08ACE..0x08AF8).  A
        // bandit's parent — [0xED56], the engagement's own object in phase 6 — is not stored in the slot, so it is
        // the nearest DYING engagement object (the only phase that allocates, image@0x089C0), else the nearest
        // combatant.
        foreach (CombatSceneObject canopy in newCanopies)
        {
            (ushort slot, bool playerOwned) = SlotOfCanopy(registers, canopy.ObjectRef);
            HashSet<ushort> parts = slot == 0 ? [canopy.ObjectRef] : SlotParts(registers, slot);
            if (playerOwned)
            {
                Add(SortieEventKind.Ejection, step, seconds, $"the player ejects ({session.AircraftBasename})", session.AircraftBasename, registers.PlayerObjectRef);
                continue;
            }

            CombatSceneObject? who = Nearest(canopy, newlyDyingOrWrecks: wrecksNow.Concat(newlyDying.Select(d => d.Ref)).ToHashSet(), aircraft, everything, parts, dyingOnly: true)
                ?? Nearest(canopy, [], aircraft, everything, parts, dyingOnly: false);
            string name = who is { IsPlayer: true }
                ? session.AircraftBasename
                : who is { } bandit
                    ? NameOf(_classOf.TryGetValue(bandit.ObjectRef, out ushort before) ? before : bandit.ClassRecordRef)
                    : "unknown";
            Add(
                SortieEventKind.Ejection,
                step,
                seconds,
                who is { IsPlayer: true }
                    ? $"the player ejects ({name})"
                    : string.Create(CultureInfo.InvariantCulture, $"ejection: {name} pilot bails out{(who is null ? string.Empty : $" (object 0x{who.Value.ObjectRef:X4})")}{(slot == 0 ? " [no slot found]" : string.Empty)}"),
                name,
                who?.ObjectRef ?? 0);
        }

        // ── wrecks that reached the ground ─────────────────────────────────────────────────────────────────────
        foreach (ushort wreck in _wrecks)
        {
            if (!alive.Contains(wreck))
            {
                string name = _classOf.TryGetValue(wreck, out ushort type) ? NameOf(type) : "wreck";
                Add(SortieEventKind.Impact, step, seconds, $"wreck of {name} hits the ground (object 0x{wreck:X4})", name, wreck);
            }
        }

        _wrecks.Clear();
        _wrecks.UnionWith(wrecksNow);
        foreach (ushort gone in _canopies.Where(c => !alive.Contains(c)).ToList())
        {
            _canopies.Remove(gone);
        }

        // ── the player's own fate, and the end ─────────────────────────────────────────────────────────────────
        if (session.Fate is { Enabled: true, Passive: false } fate && fate.Phase != _fate)
        {
            if (_fate == PlayerFatePhase.Flying)
            {
                string cause = fate.Cause switch
                {
                    PlayerFateCause.ShotDown => "shot down",
                    PlayerFateCause.Crash => "crashed",
                    PlayerFateCause.Rammed => "rammed",
                    PlayerFateCause.Ejected => "ejected",
                    _ => "down",
                };
                Add(SortieEventKind.PlayerFate, step, seconds, $"player {cause} ({session.AircraftBasename})", session.AircraftBasename, registers.PlayerObjectRef);
            }

            _fate = fate.Phase;
        }

        if (!_ended && session.Outcome is { Ended: true } outcome)
        {
            _ended = true;
            if (outcome.EndedByLanding)
            {
                Add(SortieEventKind.Landing, step, seconds, "landed and stopped in a landing zone", session.AircraftBasename, registers.PlayerObjectRef);
            }

            // [0xBC31]: 4 accomplished, 5 not, 6 dead (ui_post_death_message @image@0x25BAF).
            string verdict = outcome.Debrief?.PostMissionMode switch
            {
                4 => "mission accomplished",
                5 => "mission not accomplished",
                6 => "the pilot did not come back",
                _ => "ended",
            };
            Add(SortieEventKind.End, step, seconds, $"sortie over: {verdict}", null, 0);
        }
    }

    /// <summary>The events inside a simulated span (a movie's <c>--from..--to</c>).</summary>
    /// <param name="fromSeconds">The first second.</param>
    /// <param name="toSeconds">The last second.</param>
    public IEnumerable<SortieEvent> Within(double fromSeconds, double toSeconds) =>
        _events.Where(e => e.Seconds >= fromSeconds && e.Seconds <= toSeconds);

    /// <summary>The events as a JSON-serialisable list (for the events file and the movie sidecar).</summary>
    /// <param name="events">Which ones.</param>
    public static IReadOnlyList<object> ToJsonList(IEnumerable<SortieEvent> events) =>
    [
        .. (events ?? []).Select(e => (object)new
        {
            step = e.Step,
            t = e.Seconds,
            kind = e.Word,
            text = e.Text,
            subject = e.Subject,
            @object = e.ObjectRef == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"0x{e.ObjectRef:X4}"),
        }),
    ];

    /// <summary>Writes the timeline as a <c>cyac-events/1</c> document.</summary>
    /// <param name="path">The file.</param>
    /// <param name="logPath">The log it came from.</param>
    /// <param name="steps">How many steps the replay ran.</param>
    public void Write(string path, string logPath, long steps)
    {
        object document = new
        {
            format = Format,
            log = Path.GetFullPath(logPath),
            steps,
            simSeconds = steps * FlightSession.StepSeconds,
            stepSeconds = FlightSession.StepSeconds,
            note = "t = simulated seconds = step x stepSeconds, the clock --movie --from/--to take; the state after `step` steps.",
            events = ToJsonList(_events),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    }

    private void Add(SortieEventKind kind, long step, double seconds, string text, string? subject, ushort objectRef) =>
        _events.Add(new SortieEvent(kind, step, seconds, text, subject, objectRef));

    /// <summary>
    /// The <c>s_object_slot</c> whose <c>ext_ptr_c</c> (<c>+0x08</c>, the canopy; <c>object_pool_init_3_slots
    /// @image@0x2C2B6</c>) is <paramref name="canopyRef"/>, and its player-owned byte (<c>+0x01</c>, written at
    /// <c>image@0x2C537</c>); (0, false) when no active slot owns it.
    /// </summary>
    /// <param name="registers">The combat register file (the slot table lives in DGROUP <c>[0xBB4C..0xBC1A]</c>).</param>
    /// <param name="canopyRef">The canopy object.</param>
    internal static (ushort Slot, bool PlayerOwned) SlotOfCanopy(CombatRegisters registers, ushort canopyRef)
    {
        for (int slot = ObjectSlotPool.LastSlot; slot >= ObjectSlotPool.FirstSlot; slot -= ObjectSlotPool.SlotBytes)
        {
            if (registers.Byte(slot + ObjectSlotPool.ActiveFlag) != 0 && registers.Word(slot + ObjectSlotPool.ExtPointerC) == canopyRef)
            {
                return ((ushort)slot, registers.Byte(slot + ObjectSlotPool.PlayerOwnedFlag) != 0);
            }
        }

        return (0, false);
    }

    /// <summary>The slot's three ext objects (pilot, seat, canopy) — never the parent.</summary>
    private static HashSet<ushort> SlotParts(CombatRegisters registers, ushort slot) =>
    [
        registers.Word(slot + ObjectSlotPool.ExtPointerA),
        registers.Word(slot + ObjectSlotPool.ExtPointerB),
        registers.Word(slot + ObjectSlotPool.ExtPointerC),
    ];

    /// <summary>
    /// The combatant nearest to <paramref name="canopy"/>: among the dying ones only (<paramref name="dyingOnly"/>),
    /// or among every engagement-carrying object and the player; the slot's own parts and the other ejection
    /// objects are never candidates.
    /// </summary>
    private static CombatSceneObject? Nearest(
        CombatSceneObject canopy,
        HashSet<ushort> newlyDyingOrWrecks,
        List<CombatSceneObject> aircraft,
        List<CombatSceneObject> everything,
        HashSet<ushort> parts,
        bool dyingOnly)
    {
        IEnumerable<CombatSceneObject> pool = dyingOnly
            ? everything.Where(o => newlyDyingOrWrecks.Contains(o.ObjectRef))
            : aircraft;
        CombatSceneObject? who = null;
        double best = double.MaxValue;
        foreach (CombatSceneObject plane in pool)
        {
            if (parts.Contains(plane.ObjectRef) || IsEjectionPart(plane.ClassRecordRef))
            {
                continue;
            }

            double dx = plane.X - canopy.X, dy = plane.Y - canopy.Y, dz = plane.Z - canopy.Z;
            double d = (dx * dx) + (dy * dy) + (dz * dz);
            if (d < best)
            {
                best = d;
                who = plane;
            }
        }

        return who;
    }

    /// <summary>The five ejection classes: <c>eject1..eject4</c> and the <c>canopy</c> (<see cref="ObjectSlotTick"/>).</summary>
    private static bool IsEjectionPart(ushort classRef) =>
        classRef is EjectionLeafTags.Eject1ClassRecord or ObjectSlotTick.Eject2ClassRecord or ObjectSlotTick.Eject3ClassRecord
            or ObjectSlotTick.Eject4ClassRecord or CombatSubsystemInit.CanopyClassRecord;

    private string NameOf(ushort classRef)
    {
        if (_names.TryGetValue(classRef, out string? known))
        {
            return known;
        }

        string name = string.Create(CultureInfo.InvariantCulture, $"class 0x{classRef:X4}");
        if (ClassRegistry.IsLoaded)
        {
            foreach (ClassRecord record in ClassRegistry.Everything)
            {
                if (record.DgroupOffset == classRef)
                {
                    name = record.Name;
                    break;
                }
            }
        }

        _names[classRef] = name;
        return name;
    }
}
