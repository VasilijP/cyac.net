using CYAC.Port.Core.Sim.Combat;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>
/// What a <see cref="Session.MissionSession"/> tells the session flight recorder: the inputs the
/// simulation actually applied, at the point it applied them.
/// </summary>
/// <remarks>
/// OBSERVATION ONLY: an implementation reads what it is handed and never writes back —
/// a recorded sortie and an unrecorded one run the same steps, byte for byte.
/// </remarks>
public interface IMissionInputTap
{
    /// <summary>
    /// The top of a gameplay frame (<c>MissionSession.Step</c>, before the scene clock): the stick words,
    /// the trigger and the queued cooked keys this frame applies.
    /// </summary>
    /// <param name="stickX">The X word (<c>g_joystick_axis_x_clamped [0xE478]</c>).</param>
    /// <param name="stickY">The Y word (<c>[0xE47A]</c>).</param>
    /// <param name="trigger">The FIRE control (<c>[0x32ED]</c>).</param>
    /// <param name="keys">The key ladder's queue, in order.</param>
    void OnStepTop(short stickX, short stickY, bool trigger, IReadOnlyList<CombatLadderKey> keys);

    /// <summary>A control applied to the simulation between steps (weapon selector, NAV, …).</summary>
    /// <param name="kind">Which control.</param>
    /// <param name="value">Its value.</param>
    void OnControl(ControlKind kind, int value);
}
