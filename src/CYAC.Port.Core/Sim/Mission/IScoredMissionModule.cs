using CYAC.Port.Core.Sim.Combat.Lifecycle;

namespace CYAC.Port.Core.Sim.Mission;

/// <summary>
/// A mission module the host can SCORE: the three combat exports of <see cref="IMissionModule"/>
/// plus the two things the host side asks for — the radio text behind a returned far pointer, and the
/// debrief (<c>vtable[+0x08] get_debrief_text</c>).
/// </summary>
/// <remarks>
/// <para>
/// Two implementations: <see cref="WinRuleEvaluator"/>, which interprets the win-rule IR of the 46
/// missions whose modules the IR re-emits byte for byte, and <see cref="BespokeMissionModule"/>, the hand
/// transcription of the five modules the IR does not cover (ALONE, BOLO, GAUNTLET, INSTR, MOOLAH).
/// <see cref="Session.MissionSession"/> and the host's debrief read either through this interface, so
/// neither needs to know which one a mission got.
/// </para>
/// <para>
/// <b>Not latched.</b>  <see cref="HasWon"/> is the port's own latch for the in-flight readout; the
/// original keeps none (<c>[0xB562]</c> is cleared before every dispatch, <c>image@0x08C0F</c>).  The
/// debrief is a fresh evaluation at the end: a win raised in flight debriefs as a failure once the
/// player has left home.
/// </para>
/// </remarks>
public interface IScoredMissionModule : IMissionModule
{
    /// <summary>The mission's asset name, e.g. <c>"BOLO.S"</c>.</summary>
    string AssetName { get; }

    /// <summary>Whether the win flag has been raised at least once this sortie (the port's latch).</summary>
    bool HasWon { get; }

    /// <summary>How many per-frame hooks reached the module.</summary>
    int CheckWinCalls { get; }

    /// <summary>
    /// The text a <c>DX:AX</c> returned by <see cref="IMissionModule.CheckWinCondition"/> names, or
    /// null when the pointer is not one of this module's.
    /// </summary>
    /// <param name="farPointer">The module's returned far pointer.</param>
    string? ResolveText(uint farPointer);

    /// <summary><c>vtable[+0x08] get_debrief_text</c> — the post-mission verdict, evaluated now.</summary>
    WinRuleDebrief GetDebriefText();
}
