using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Who a round may hit — the admissibility the original's resolver demands, read once per frame.  Moved here from
/// <c>GunneryRounds.ReadCandidates</c>/<c>TryHit</c> so the classic trail and the precise module share it.
/// </summary>
/// <remarks>
/// A candidate is a live pool object (<c>+0x02</c> bit 0) on the render list (<c>g_render_object_list_head [0x0096]</c>
/// through each record's <c>+0x04</c>) that carries an engagement block (<c>test es:[bx+3],8</c>,
/// <c>image@0x0BDBA</c>).  A round never hits its own shooter, and an AI round never hits its own side — the team-tag
/// XOR of the two blocks' <c>+0x05</c> bit 6 (<c>image@0x0299B..0x029C0</c>); the player's rounds are not
/// team-tested, as the original path's <c>selfTeam</c> skips the XOR.
/// </remarks>
public static class GunneryCandidates
{
    /// <summary>One candidate as the frame found it.</summary>
    /// <param name="ObjectRef">The pool near offset.</param>
    /// <param name="ClassRef">Its class record (<c>+0x00</c>).</param>
    /// <param name="Position">Its position (<c>+0x06..+0x11</c>, world × 256).</param>
    /// <param name="Heading">The <c>+0x12</c> BAM word.</param>
    /// <param name="Pitch">The <c>+0x14</c> BAM word.</param>
    /// <param name="Roll">The <c>+0x16</c> BAM word.</param>
    /// <param name="Flags">The flag word <c>+0x02</c>.</param>
    /// <param name="EngagementBlockRef">Its engagement block.</param>
    /// <param name="TeamBit">The block's <c>+0x05</c> bit 6.</param>
    /// <param name="IsPlayer">Whether it is the player's own object.</param>
    public readonly record struct Candidate(
        ushort ObjectRef,
        ushort ClassRef,
        CombatPosition Position,
        ushort Heading,
        ushort Pitch,
        ushort Roll,
        ushort Flags,
        ushort EngagementBlockRef,
        bool TeamBit,
        bool IsPlayer);

    /// <summary>Reads every admissible object on the render list, in list order, into <paramref name="into"/>.</summary>
    /// <param name="registers">The register file.</param>
    /// <param name="arena">The pool.</param>
    /// <param name="into">The list to fill (cleared first).</param>
    public static void Read(CombatRegisters registers, PoolArena arena, List<Candidate> into)
    {
        ArgumentNullException.ThrowIfNull(registers);
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        ushort player = registers.PlayerObjectRef;
        ushort cursor = registers.Word(LifecycleOffsets.RenderListHead);
        for (int visited = 0; cursor != 0 && visited < 512; visited++)
        {
            if (!arena.Covers(cursor, 0x18))
            {
                break;
            }

            CombatObjectView view = new CombatObjectView(arena, cursor);
            ushort next = arena.Word((ushort)(cursor + 0x04));
            if ((view.Flags & CombatSceneObjects.ActiveFlag) != 0 && view.ClassRef != 0 && view.CarriesEngagement)
            {
                into.Add(new Candidate(
                    cursor,
                    view.ClassRef,
                    view.Position,
                    unchecked((ushort)view.Heading),
                    unchecked((ushort)view.Elevation),
                    arena.Word((ushort)(cursor + 0x16)),
                    view.Flags,
                    view.EngagementBlockRef,
                    (arena.Byte((ushort)(view.EngagementBlockRef + 0x05)) & 0x40) != 0,
                    cursor == player));
            }

            cursor = next;
        }
    }

    /// <summary>The shooter's side, when the shooter is itself a candidate (it carries an engagement block).</summary>
    /// <param name="candidates">This frame's candidates.</param>
    /// <param name="shooter">The shooter's pool object.</param>
    public static bool? ShooterTeam(IReadOnlyList<Candidate> candidates, ushort shooter)
    {
        foreach (Candidate candidate in candidates)
        {
            if (candidate.ObjectRef == shooter)
            {
                return candidate.TeamBit;
            }
        }

        return null;
    }

    /// <summary>Whether a round from <paramref name="shooter"/> may hit <paramref name="candidate"/>.</summary>
    /// <param name="candidate">The candidate.</param>
    /// <param name="shooter">The shooter's pool object.</param>
    /// <param name="playerShot">Whether the shooter is the player.</param>
    /// <param name="shooterTeam">The shooter's side, or null when it carries no block.</param>
    public static bool Admissible(in Candidate candidate, ushort shooter, bool playerShot, bool? shooterTeam) =>
        candidate.ObjectRef != shooter
        && (playerShot || shooterTeam is not { } team || team != candidate.TeamBit);
}
