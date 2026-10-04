namespace CYAC.Port.Core.Model.Mission;

/// <summary>
/// The music/effects driver family — persisted at <c>yeager.cfg@0x0E</c>, live at
/// <c>[0xE482]</c>.
/// </summary>
/// <remarks>
/// <para>
/// The enum follows the <c>.DRV</c> near-pointer table @<c>image@0x3F1CE</c> (index 3 →
/// <c>tnddrive.drv</c>, index 4 → <c>cmsdrive.drv</c>).  It keys
/// <c>audio_sng_asset_load_if_needed</c>'s <c>.SNG</c> filename table.
/// </para>
/// <para>
/// <b>Dual-use slot</b>: the same DGROUP byte is <c>g_joystick_mid_axis_hi</c>.  The port keeps the
/// persisted byte here (it is what the file means) and treats the joystick mid-axis as a separate value.
/// </para>
/// </remarks>
public enum AudioDriverType
{
    /// <summary>0 — no driver.</summary>
    Silent = 0,

    /// <summary>1 — PC speaker.  The value the shipped <c>yeager.cfg</c> carries.</summary>
    PcSpeaker = 1,

    /// <summary>2 — AdLib / OPL2.</summary>
    AdLib = 2,

    /// <summary>3 — Tandy / PCjr (<c>tnddrive.drv</c>).</summary>
    Tandy = 3,

    /// <summary>4 — Creative Music System / Game Blaster (<c>cmsdrive.drv</c>).</summary>
    CreativeMusicSystem = 4,
}
