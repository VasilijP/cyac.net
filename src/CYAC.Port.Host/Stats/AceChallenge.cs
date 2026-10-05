using System.Buffers.Binary;
using CYAC.Port.Core.Model.Mission;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Mission;
using CYAC.Port.Core.Sim.Session;
using CYAC.Port.Host.Sim;

namespace CYAC.Port.Host.Stats;

/// <summary>
/// What the Ace's Challenge test reads at the end of a sortie (manual p.24): the inputs of
/// <c>ui_post_death_message</c>'s tail, <c>image@0x25C97..0x25D0F</c>, plus the port's own difficulty word.
/// </summary>
/// <param name="PostMissionMode"><c>[0xBC31]</c>: 4 = the module said accomplished (<c>image@0x25C79..0x25C82</c>).</param>
/// <param name="TestFlight"><c>g_unscored_mission_flag [0xF0E4]</c> — the port's <c>FlightSession.IsTestFlight</c>.</param>
/// <param name="CustomMission"><c>[0xEE04]</c> — the port's <c>FlightSession.CustomPicks</c> being set.</param>
/// <param name="Difficulty"><c>g_briefing_difficulty_idx [0xF10E]</c>, 0..3 — the port's replacement for <c>[0xE46E]</c>.</param>
/// <param name="Ejected"><c>g_player_not_flying_flag [0xC32F]</c> ≠ 0.</param>
/// <param name="PlayerLossState"><c>[0xC316]</c>: 0 while the player is flying.</param>
/// <param name="Destroyed"><c>[0xEE58]</c> ≠ 0.</param>
/// <param name="Death">The fate machine's cause (the port's own record of a death).</param>
/// <param name="WheelsOnGround">The altitude test, <c>image@0x25CC5..0x25CE4</c>.</param>
/// <param name="HomeBoxDistance">
/// <c>landing_zone_bbox_distance(home, player)</c> (<c>image@0x25CE6..0x25D06</c>): 0 inside the ±32-cell home box.
/// </param>
public readonly record struct AceChallengeInputs(
    int PostMissionMode,
    bool TestFlight,
    bool CustomMission,
    int Difficulty,
    bool Ejected,
    int PlayerLossState,
    bool Destroyed,
    PlayerFateCause Death,
    bool WheelsOnGround,
    int HomeBoxDistance);

/// <summary>
/// THE ACE'S CHALLENGE CHECK MARK: when a scored sortie earns campaign byte 3 (<see cref="MissionSlotState.Ace"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The original</b> (<c>ui_post_death_message</c>, survivor arm, after the module's slot 4 and the
/// +1/clamp-2 write at <c>image@0x25C85..0x25C94</c>):
/// </para>
/// <code>
/// image@0x25C97  or di,di / je out                  ; module AX == 0 (mode 5): no test
/// image@0x25C9B  cmp [0xF0E4],0 / jne out           ; a test flight
/// image@0x25CA2  cmp [0xEE04],0 / jne out           ; a custom mission
/// image@0x25CA9  cmp [0xE46E],0 / jne out           ; help used            ← REPLACED in the port
/// image@0x25CB0  cmp [0xC32F],0 / jne out           ; ejected
/// image@0x25CB7  cmp [0xC316],0 / jne out           ; player lost
/// image@0x25CBE  cmp [0xEE58],0 / jne out           ; destroyed
/// image@0x25CC5  [0xF0AE:F0B0] + [0xF0A6:F0A8] &gt;= player.pos_y (signed i32) ; wheels on the ground
/// image@0x25CE6  landing_zone_bbox_distance(home [0xEE40]/[0xEE48], player x/z) &lt;= 0
/// image@0x25D0F  mov byte [si],3                    ; the check mark
/// </code>
/// <para>
/// <c>[0xF0AE]</c> and <c>[0xF0A6]</c> are <c>g_aircraft_master_struct [0xEF98]</c> <c>+0x116</c> and <c>+0x10E</c>
/// (<c>0xEF98 + 0x116 = 0xF0AE</c>), the pair the flight kernel's own ground-proximity compare sums
/// (<see cref="ControlAxisKernel.GroundProximityFlag"/>, <c>image@0x2C245</c>), with the same signed-high /
/// unsigned-low shape and equality passing.
/// </para>
/// <para>
/// <b>PORT RULE — the difficulty replaces "no help used".</b> The port has no cheats or help features, so
/// <c>[0xE46E]</c> can never be set; in its place the check is earned only when the briefing difficulty
/// <c>[0xF10E]</c> is <see cref="BriefingDifficulty.Hard"/> or <see cref="BriefingDifficulty.Expert"/>.
/// </para>
/// <para>It writes nothing: it reads the session and answers.</para>
/// </remarks>
public static class AceChallenge
{
    /// <summary>The lowest difficulty that earns the mark (the port's rule): Hard.</summary>
    public const int MinimumDifficulty = (int)BriefingDifficulty.Hard;

    /// <summary>
    /// The rule: every original condition but <c>[0xE46E]</c>, plus the port's difficulty condition.
    /// </summary>
    /// <param name="inputs">What the sortie's end looked like.</param>
    public static bool Earned(in AceChallengeInputs inputs) =>
        inputs.PostMissionMode == MissionDebrief.PostMissionModeAccomplished    // image@0x25C97 (AX != 0 ⇔ mode 4)
        && !inputs.TestFlight                                                   // image@0x25C9B [0xF0E4]
        && !inputs.CustomMission                                                // image@0x25CA2 [0xEE04]
        && inputs.Difficulty >= MinimumDifficulty                               // PORT RULE (replaces image@0x25CA9 [0xE46E])
        && inputs.Difficulty <= (int)BriefingDifficulty.Expert
        && !inputs.Ejected                                                      // image@0x25CB0 [0xC32F]
        && inputs.PlayerLossState == 0                                          // image@0x25CB7 [0xC316]
        && !inputs.Destroyed                                                    // image@0x25CBE [0xEE58]
        && inputs.Death == PlayerFateCause.None                                 // the port's fate machine
        && inputs.WheelsOnGround                                                // image@0x25CC5..0x25CE4
        && inputs.HomeBoxDistance <= 0;                                         // image@0x25D0B or ax,ax / jg

    /// <summary>Whether a session's ended sortie earned the mark.</summary>
    /// <param name="session">The session; false while it has no debrief.</param>
    public static bool Earned(FlightSession session) => Inputs(session) is { } inputs && Earned(inputs);

    /// <summary>
    /// Reads the test's inputs off a session whose sortie has a debrief, or null (no debrief, no mission,
    /// no landing-zone table to measure the home box with).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <remarks>
    /// The position is the one <see cref="MissionOutcome.EndPosition"/> captured the step the sortie ended
    /// (the port keeps stepping behind the debrief overlay); the flags are set-only during a flight.
    /// </remarks>
    public static AceChallengeInputs? Inputs(FlightSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Outcome is not { Debrief: { } debrief } outcome
            || session.Mission is not { } mission
            || session.World.Zones is not { } zones)
        {
            return null;
        }

        CombatRegisters registers = mission.Combat.Registers;
        (int x, int y, int z) = outcome.EndPosition
            ?? (session.State.Player.X, session.State.Player.Y, session.State.Player.Z);
        int homeX = BinaryPrimitives.ReadInt32LittleEndian(
            registers.Read(SessionRegisterWindows.HomeBasePosition, 4));                    // [0xEE40] image@0x25CF6
        int homeZ = BinaryPrimitives.ReadInt32LittleEndian(
            registers.Read(SessionRegisterWindows.HomeBasePosition + 8, 4));                // [0xEE48] image@0x25CFE

        // The death arm (mode 6) never reaches the test; the cause itself is SortieRecorder's to name.
        PlayerFateCause death = debrief.Outcome == MissionDebriefOutcome.Killed
            ? (session.Fate is { Cause: var cause and not PlayerFateCause.None } ? cause : PlayerFateCause.Crash)
            : PlayerFateCause.None;

        return new AceChallengeInputs(
            debrief.PostMissionMode,
            session.IsTestFlight,
            session.CustomPicks is not null,
            registers.Byte(CombatColdStart.DifficultyLevel),
            registers.Byte(PlayerEject.PlayerNotFlyingFlag) != 0,
            registers.Byte(SceneResetDoors.ActiveAircraftLoadAck),
            registers.Byte(PlayerEject.PlayerSlotDestroyedFlag) != 0,
            death,
            ControlAxisKernel.GroundProximityFlag(session.State.Aircraft, y) != 0,
            zones.BoxDistance(x, z, homeX, homeZ));
    }
}
