using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.Flight;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Mission;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// WHEN THE SORTIE IS OVER, and what the debrief says: the host-side watcher that turns the fate
/// machine's verdict and the mission module's <c>get_debrief_text</c> into the screen the original
/// shows after a flight.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the original does.</b>  <c>mission_state_machine</c> leaves the flight loop when
/// <c>g_session_end_deadline_frame [0xC390]</c> expires, calls <c>flight_session_end
/// @image@0x30328</c>, then <c>ui_post_death_message @image@0x25BAF</c> and
/// <c>ui_post_mission_stats_screen @image@0x26138</c>.  The first of those branches on
/// <c>g_object_destroyed_flag [0xEE58]</c>: destroyed ⇒ the random "you died" blurb and mode 6;
/// alive ⇒ the module's own verdict and mode 4 or 5.  <see cref="MissionDebrief"/> is that decision.
/// </para>
/// <para>
/// <b>Winning does not end the flight.</b>  The module raises <c>[0xB562]</c>, the dispatch fires
/// advisory <c>0x12</c>, and the sortie carries on — the pilot flies home.  So this watcher ends the
/// sortie on the two things that really end it: the player's own death (the fate machine) and a
/// LANDING.  An EJECTION ends on the end-deadline word the original's loop reads, when the pilot lands
/// or the fatal coin flip's grace runs out — not on the fate machine's wreck; see <see cref="EjectedEnd"/>.
/// </para>
/// <para>
/// <b>(open) — the landing end.</b>  Which byte ends a sortie by landing is not decoded: the
/// original's own live path scores a landing (<c>ui_post_death_message</c>'s tail compares the
/// frame time against <c>alt_object[+0x0A:+0x0C]</c> and then calls
/// <c>landing_zone_bbox_distance</c>), but what LEAVES the flight loop after a successful landing is
/// not one of the writers the port has named.  The host therefore uses its own rule —
/// <see cref="LandedSeconds"/> seconds stopped on the ground inside a landing zone with the gear
/// down — and says so.
/// </para>
/// </remarks>
public sealed class MissionOutcome
{
    private readonly UiStringCatalogDto _strings;
    private double _stoppedSeconds;
    private bool _airborne;

    /// <summary>Builds a watcher over the string catalogue the death blurbs come from.</summary>
    /// <param name="strings">The tree's <c>strings.json</c>.</param>
    public MissionOutcome(UiStringCatalogDto strings)
    {
        ArgumentNullException.ThrowIfNull(strings);
        _strings = strings;
    }

    /// <summary>
    /// How long the aeroplane must sit still in a landing zone before the sortie counts as over —
    /// the host's own rule, not the original's.
    /// </summary>
    public const double LandedSeconds = 3.0;

    /// <summary>Below this ground speed the aeroplane counts as stopped, in ft/s.</summary>
    public const int StoppedFps = 12;

    /// <summary>
    /// How far above its resting height the aeroplane may be and still count as ON THE GROUND, in
    /// the kernel's 1/256-ft units — one foot.
    /// </summary>
    /// <remarks>
    /// A parked aeroplane rests at exactly <c>master[+0x116]</c>, its class ground clearance
    /// (mission 44 measures <c>Player.Y == 4864 == AirspeedB</c> with the wheels on the runway), and
    /// <see cref="PlayerFate"/> rests a wreck at the same height.  A foot of slack absorbs the
    /// gear's own travel without letting a low pass read as a landing.
    /// </remarks>
    public const int GroundSlack = 256;

    /// <summary>The debrief, once the sortie is over; null while it is still flying.</summary>
    public MissionDebrief? Debrief { get; private set; }

    /// <summary>The simulated second the sortie ended, or −1.</summary>
    public double EndedAtSeconds { get; private set; } = -1.0;

    /// <summary>
    /// The player's world position on the step the sortie ended, or null while it is flying: what the
    /// Ace's Challenge's altitude and home-box tests read (<c>image@0x25CC5..0x25D06</c>), since the port
    /// keeps stepping behind the debrief overlay.  Nothing in the sim reads it.
    /// </summary>
    public (int X, int Y, int Z)? EndPosition { get; private set; }

    /// <summary>Whether the sortie ended because the aeroplane was landed and stopped.</summary>
    public bool EndedByLanding { get; private set; }

    /// <summary>
    /// Whether the aeroplane has LEFT THE GROUND at least once this sortie.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A sortie may only be ended by a landing once there has been a take-off.  Several missions
    /// START the player parked — mission 44 "Going Downtown" opens on the runway at 19 ft and 0 ft/s,
    /// inside the theatre's own landing zone — so without this latch <see cref="Landed"/> holds from
    /// the first step and the sortie ends itself <see cref="LandedSeconds"/> later, before the pilot
    /// has touched the throttle.
    /// </para>
    /// <para>
    /// The test is the altitude half of <see cref="Landed"/> — above the aeroplane's own
    /// <c>master[+0x116]</c> ground clearance — so TAXIING is not a take-off and an aborted roll
    /// cannot end the sortie either.  A mission that starts in the air latches on its first step.
    /// </para>
    /// </remarks>
    public bool HasBeenAirborne => _airborne;

    /// <summary>Whether the sortie is over.</summary>
    public bool Ended => Debrief is not null;

    /// <summary>Reads the session after one simulation step.  It writes nothing into the sim.</summary>
    /// <param name="session">The host's session.</param>
    public void Observe(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Ended || session.Mission is not { } mission)
        {
            return;
        }

        // ── an EJECTED pilot's end is read off the end-deadline word, not the wreck ─────────────
        //   The original keeps flying until the PILOT object lands: per_object_tick writes
        //   [0xC390] := 0 (image@0x2C9E5) and the frame-top test `cmp [0xF0C8],[0xC390] / ja`
        //   (image@0x00B4B..0x00B4F) leaves the loop that frame.  The wreck's fall is for the picture only.
        if (EjectedEnd(session, mission) is { } ejected)
        {
            if (ejected != EjectedVerdict.StillFlying)
            {
                EndedByEjectDeadline = true;
                End(session, mission,
                    ejected == EjectedVerdict.Survived ? MissionDebriefOutcome.Survived : MissionDebriefOutcome.Killed);
            }

            return;
        }

        // ── the player's own end (the fate machine, which already models all four causes) ──────
        //   A SAFE ejection is not a death: ui_post_death_message branches on [0xEE58] alone
        //   (image@0x25BC2), and the eject arm sets it only on the fatal coin flip (image@0x01314 →
        //   image@0x1004A); a pilot who left the aeroplane safely takes the SURVIVOR arm.  An ejection
        //   with a Shift-E slot is handled above; this test covers one without a slot.
        if (session.Fate is { Enabled: true, Passive: false, Phase: PlayerFatePhase.Ended } fate)
        {
            bool safeEjection = fate.Cause == PlayerFateCause.Ejected
                && mission.Combat.Registers.Byte(PlayerEject.PlayerSlotDestroyedFlag) == 0;
            End(session, mission, safeEjection ? MissionDebriefOutcome.Survived : MissionDebriefOutcome.Killed);
            return;
        }

        // ── the take-off latch: a landing can only END what a take-off began ──────────────────
        _airborne |= Airborne(session);

        // ── landed and stopped ───────────────────────────────────────────────────────────────
        if (_airborne && Landed(session))
        {
            _stoppedSeconds += FlightSession.StepSeconds;
            if (_stoppedSeconds >= LandedSeconds)
            {
                EndedByLanding = true;
                End(session, mission, MissionDebriefOutcome.Survived);
            }

            return;
        }

        _stoppedSeconds = 0;
    }

    /// <summary>Where an ejected sortie stands after a step.</summary>
    private enum EjectedVerdict
    {
        /// <summary>The pilot is still in the air (or the coin flip's grace has not run out).</summary>
        StillFlying,

        /// <summary>The deadline expired with <c>[0xEE58] == 0</c>: the survivor arm.</summary>
        Survived,

        /// <summary>The deadline expired with <c>[0xEE58] != 0</c>: the death arm, mode 6.</summary>
        Killed,
    }

    /// <summary>
    /// Whether the sortie ended this step, on the end-deadline word, because the pilot EJECTED; null
    /// when the sortie is not an ejection (the caller then applies its other rules).
    /// </summary>
    /// <param name="session">The host's session.</param>
    /// <param name="mission">Its mission session.</param>
    /// <remarks>
    /// <para>
    /// <b>The original.</b>  After Shift-E the flight keeps running: the abandoned aircraft falls and hits the
    /// ground (loss state <c>[0xC316] = 2</c>) without marking the player destroyed, and the sortie ends when
    /// the pilot object finishes — <c>per_object_tick</c>'s ground branch writes
    /// <c>g_session_end_deadline_frame [0xC390] := 0</c> (<c>image@0x2C9E5</c>), retiring the destruction slot
    /// in the same pass (<c>image@0x2C94C..0x2C954</c>), and <c>mission_state_machine</c>'s frame-top test
    /// <c>mov ax,[0xC390] / cmp [0xF0C8],ax / ja</c> (<c>image@0x00B48..0x00B4F</c>, unsigned and strict)
    /// leaves the loop.  A lost 500-mph coin flip instead arms <c>[0xEE58] := 1</c> and
    /// <c>[0xC390] := [0xF0C8] + 4</c> (<c>image@0x10051..0x1005C</c>, called from <c>image@0x01314</c>), so the
    /// same test fires once the clock passes clock + 4.  Then <c>ui_post_death_message</c> branches on
    /// <c>[0xEE58]</c> alone (<c>image@0x25BC2</c>).  Eject-to-debrief therefore depends on the drop: about
    /// 5 s from 450 ft, 10 s parked, a minute from 3,000 ft, nearly three minutes from 30,000 ft.
    /// </para>
    /// <para>
    /// <b>Why the reader also looks at the slot.</b>  The original's word holds <c>0xFFFF</c> ("never") from
    /// <c>mov word [0xC390],0xFFFF</c> (<c>image@0x00B23</c>, just before the frame loop) until a writer arms it.
    /// The port does not run that store (it would change the register file of every recorded sortie), so its
    /// word reads 0 from the first step, and a landing's 0 cannot be told from it by value.  The reader
    /// therefore takes the word as ARMED only once one of the eject path's own writers has demonstrably run:
    /// <c>[0xEE58] != 0</c> (the coin flip's <c>image@0x10051</c>, or a landing outside the chute,
    /// <c>image@0x2C7D4</c>), or the Shift-E slot no longer active (the landing's retirement, which travels
    /// with the <c>image@0x2C9E5</c> store).  It writes nothing.
    /// </para>
    /// </remarks>
    private static EjectedVerdict? EjectedEnd(FlightSession session, MissionSession mission)
    {
        if (session.Fate is not { Enabled: true, Passive: false, Cause: PlayerFateCause.Ejected }
            || session.LastEject is not { Ejected: true, SlotAddress: not 0 } eject)
        {
            return null;
        }

        Core.Sim.Combat.CombatRegisters registers = mission.Combat.Registers;
        bool destroyed = registers.Byte(PlayerEject.PlayerSlotDestroyedFlag) != 0;
        bool pilotDown = registers.Byte(eject.SlotAddress + ObjectSlotPool.ActiveFlag) == 0;
        if (!destroyed && !pilotDown)
        {
            return EjectedVerdict.StillFlying;      // the word is still the original's 0xFFFF (image@0x00B23)
        }

        ushort deadline = registers.Word(PlayerEject.SessionEndDeadlineFrame);              // image@0x00B48
        if (registers.MasterFrameCounter <= deadline)                                        // image@0x00B4B ja
        {
            return EjectedVerdict.StillFlying;
        }

        return destroyed ? EjectedVerdict.Killed : EjectedVerdict.Survived;                 // image@0x25BC2
    }

    /// <summary>
    /// Whether the sortie ended on the end-deadline word after an ejection (the pilot landed, or the
    /// fatal coin flip's clock + 4 ran out), rather than on any of the host's other rules.
    /// </summary>
    public bool EndedByEjectDeadline { get; private set; }

    /// <summary>
    /// Whether the sortie is over for the host's restart and statistics gates: the fate machine's
    /// <see cref="PlayerFatePhase.Ended"/>, except that an EJECTED pilot's sortie is over only when this
    /// watcher says so (the wreck rests long before the parachute lands).
    /// </summary>
    /// <param name="session">The host's session.</param>
    public static bool FateSortieOver(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Fate is { Enabled: true, Passive: false, Ended: true } fate
            && !(fate.Cause == PlayerFateCause.Ejected && session.Outcome is { Ended: false });
    }

    /// <summary>Whether the aeroplane is off the ground right now.</summary>
    /// <param name="session">The host's session.</param>
    /// <remarks>
    /// The altitude test is <see cref="Landed"/>'s own, negated: <c>Player.Y</c> above the
    /// aeroplane's class ground clearance <c>master[+0x116]</c>, in the same 1/256-ft units.
    /// </remarks>
    public static bool Airborne(FlightSession session) => !OnGround(session);

    /// <summary>Whether the wheels are on the ground right now — the altitude test, alone.</summary>
    /// <param name="session">The host's session.</param>
    /// <remarks>
    /// <c>master[+0x116]</c> is already in the kernel's 1/256-ft units, the same units as
    /// <c>Player.Y</c>, so it is compared unshifted, with <see cref="GroundSlack"/> on top.
    /// </remarks>
    public static bool OnGround(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.State.Player.Y <= session.State.Aircraft.AirspeedB + GroundSlack;
    }

    /// <summary>Whether the aeroplane is down, slow and in a landing zone right now.</summary>
    /// <param name="session">The host's session.</param>
    public static bool Landed(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Aircraft aircraft = session.State.Aircraft;
        return aircraft.ActiveState != 0
            && OnGround(session)
            && aircraft.CurrentAirspeedFps <= StoppedFps
            && session.World.Zones is { } zones
            && zones.Contains(session.State.Player.X, session.State.Player.Z);
    }

    /// <summary>Ends the sortie now, with the outcome the caller decided (a host command).</summary>
    /// <param name="session">The host's session.</param>
    /// <param name="outcome">Which arm of <c>ui_post_death_message</c> to take.</param>
    public void ForceEnd(FlightSession session, MissionDebriefOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!Ended && session.Mission is { } mission)
        {
            End(session, mission, outcome);
        }
    }

    private void End(FlightSession session, MissionSession mission, MissionDebriefOutcome outcome)
    {
        EndedAtSeconds = session.SimulatedSeconds;
        EndPosition = (session.State.Player.X, session.State.Player.Y, session.State.Player.Z);
        if (outcome == MissionDebriefOutcome.Killed)
        {
            // The draw is the port's, derived from the sortie's own length so a replayed flight
            // shows the same blurb (DeathBlurbDraw.FromSeed's labelled deviation).
            Debrief = MissionDebrief.ForDeath(
                _strings, DeathBlurbDraw.FromSeed((ulong)session.StepsRun));
            return;
        }

        ApplyEjectOverride(mission);
        Debrief = mission.ScoredModule is { } module
            ? MissionDebrief.ForSurvivor(module.GetDebriefText())
            : MissionDebrief.ForUnmodelled(mission.Combat.Mission.AssetName);
    }

    /// <summary>
    /// The altitude the survivor arm writes over an EJECTED pilot's aeroplane before it asks the module:
    /// 10,000 ft, <c>0x00271000</c> in 1/256-ft units (<c>les bx,[0xC0]</c> @<c>image@0x25C34</c>,
    /// <c>mov word es:[bx+0xA],0x1000</c> @<c>image@0x25C38</c>, <c>mov word es:[bx+0xC],0x27</c> @<c>image@0x25C3E</c>).
    /// </summary>
    public const int EjectOverrideAltitude = 0x0027_1000;

    /// <summary>
    /// <c>ui_post_death_message</c>'s eject override (<c>image@0x25C2D..0x25C3E</c>): when the pilot
    /// ejected (<c>g_player_not_flying_flag [0xC32F] ≠ 0</c>, set by the Shift-E arm at
    /// <c>image@0x0132B</c>, <see cref="PlayerEject"/>), the player object's altitude becomes 10,000 ft
    /// before slot 4 runs, so a landing mission debriefs as a failure however the flight went.
    /// </summary>
    /// <remarks>
    /// The write goes into the POOL object the module reads through (<c>[0xC2]:[0xC0]</c> +0xA), so no
    /// module needs a special case.  It is the sortie's last write: the flight is over.
    /// </remarks>
    private void ApplyEjectOverride(MissionSession mission)
    {
        Core.Sim.Combat.CombatRegisters registers = mission.Combat.Registers;
        ushort player = registers.PlayerObjectRef;
        if (registers.Byte(PlayerEject.PlayerNotFlyingFlag) == 0                       // image@0x25C2D
            || player == 0
            || !mission.Combat.Arena.Covers((ushort)(player + 0x0A), 4))
        {
            return;
        }

        mission.Combat.Arena.SetWord((ushort)(player + 0x0A), unchecked((ushort)EjectOverrideAltitude));   // image@0x25C38
        mission.Combat.Arena.SetWord((ushort)(player + 0x0C), (ushort)(EjectOverrideAltitude >> 16));     // image@0x25C3E
        EjectOverrideApplied = true;
    }

    /// <summary>
    /// Whether the survivor arm wrote the eject override before it asked the module (the pilot had
    /// ejected, <c>[0xC32F] ≠ 0</c>).
    /// </summary>
    /// <remarks>
    /// The override is the altitude the MODULE reads; the port keeps stepping the simulation behind the
    /// debrief overlay, so the pool word is overwritten again a step later — this flag is the record.
    /// </remarks>
    public bool EjectOverrideApplied { get; private set; }
}
