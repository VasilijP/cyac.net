namespace CYAC.Port.Core.Model.Mission;

/// <summary>
/// One byte of the 50-slot campaign progression, as a name a modder can edit.
/// </summary>
/// <remarks>
/// See <c>CYAC.Port.Core.Model.Mission.MissionProgression</c> — the array is
/// <c>g_mission_unlock_array [0xEF50]</c>, mirrored to <c>yeager.cfg@0x24..0x55</c>.  The writer
/// (<c>ui_post_death_message @image@0x25BAF</c>) increments a slot and clamps it at 2, and the picker gate
/// (<c>scenario_record_unlock_gate @image@0x246DE</c>) passes at &gt;= 2 — so the Ace's Challenge test
/// writes 3, <c>mov byte [si],3</c> @<c>image@0x25D0F</c>; see <see cref="Ace"/>.  Any other byte is still
/// carried, as <c>0xNN</c>.
/// </remarks>
public enum MissionSlotState : byte
{
    /// <summary>0 — never flown; the record is closed unless the previous one is <see cref="Completed"/>.</summary>
    Locked = 0,

    /// <summary>1 — flown but not yet at the gate's threshold.</summary>
    Attempted = 1,

    /// <summary>2 — the writer's clamp: this record and the next one are open.</summary>
    Completed = 2,

    /// <summary>
    /// 3 — the Ace's Challenge check mark (manual p.24): written by <c>ui_post_death_message</c> (<c>mov
    /// byte [si],3</c> @<c>image@0x25D0F</c>) and drawn by the picker (<c>cmp byte [bx+0xEF50],3</c>
    /// @<c>image@0x24CDE</c>).  It passes the gate like a 2.  The port awards it on Hard/Expert and keeps
    /// it permanently (<c>CYAC.Port.Host.Stats.AceChallenge</c>).
    /// </summary>
    Ace = 3,
}
