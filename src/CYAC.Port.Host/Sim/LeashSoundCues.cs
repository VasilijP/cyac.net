using CYAC.Port.Core.Data;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// The EVENT sounds of a leashed replay whose pool is pinned from a combat trace, derived from the pinned state.
/// </summary>
/// <remarks>
/// <para>
/// A live session's one-shot sounds are raised by the port's own step as it runs the original's code paths — the gun
/// burst by <c>weapon_fire_check_and_spawn</c> (<c>image@0x03506</c>), the impact by
/// <c>engagement_slot_impact_and_depart</c> (<c>image@0x08BE9</c>), the countermeasure by <c>chaff_fire</c>
/// (<c>image@0x0AFC5</c>).  A pinned session runs none of those, so without this the WAV would carry only the continuous
/// sounds (engines, wind), which the sound path reads straight off the pinned state every step.
/// </para>
/// <para>
/// So the cues are read from what the pinned pool shows APPEARING between two steps (an object that was not in the live
/// render list before): a <c>bullet</c> within <see cref="NearFeet"/> of the player while the FIRE control
/// <c>[0x32ED]</c> is held is the player's shot (tone of the selected weapon <c>[0xED1E]</c>, the same seam the live host
/// drains); an <c>explosio</c> object is an impact (<c>ObjectImpact</c>, loud, at its position); a <c>chaff</c> or
/// <c>flare</c> within <see cref="NearFeet"/> of the player is his countermeasure.  DERIVED, not replayed: the original's
/// per-shot tone and an enemy gunner's shots (placed-voice path) are not reproduced.
/// </para>
/// </remarks>
public sealed class LeashSoundCues
{
    /// <summary>How close to the player an appearing projectile counts as his own, in feet.</summary>
    public const double NearFeet = 256.0;

    /// <summary><c>g_weapon_fire_event_active [0x32ED]</c> — the FIRE control's held state.</summary>
    public const int FireHeld = 0x32ED;

    /// <summary><c>[0xED1E]</c> — the selected weapon's class record (<c>mov bx,[0xED1E]</c> @<c>image@0x03506</c>).</summary>
    public const int SelectedWeaponClass = 0xED1E;

    private readonly HashSet<ushort> _live = [];
    private readonly HashSet<ushort> _now = [];
    private readonly ushort _bullet;
    private readonly ushort _explosion;
    private readonly ushort _chaff;
    private readonly ushort _flare;
    private bool _primed;

    /// <summary>Resolves the classes from the mesh documents.</summary>
    /// <param name="tree">The data tree.</param>
    public LeashSoundCues(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        _bullet = Class(tree, "bullet");
        _explosion = Class(tree, "explosio");
        _chaff = Class(tree, "chaff");
        _flare = Class(tree, "flare");
    }

    /// <summary>Gun tones derived.</summary>
    public long Shots { get; private set; }

    /// <summary>Impacts derived.</summary>
    public long Impacts { get; private set; }

    /// <summary>Countermeasure tones derived.</summary>
    public long Countermeasures { get; private set; }

    /// <summary>Reads the pinned state after a step and raises the cues for what appeared.</summary>
    /// <param name="mission">The pinned mission.</param>
    public void Observe(MissionSession mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        CombatRegisters registers = mission.Combat.Registers;
        PoolArena arena = mission.Combat.Arena;
        _now.Clear();
        CombatSceneObject? player = null;
        List<CombatSceneObject> appeared = [];
        foreach (CombatSceneObject live in CombatSceneObjects.Live(registers, arena))
        {
            _now.Add(live.ObjectRef);
            if (live.IsPlayer)
            {
                player = live;
            }
            else if (_primed && !_live.Contains(live.ObjectRef))
            {
                appeared.Add(live);
            }
        }

        _live.Clear();
        _live.UnionWith(_now);
        if (!_primed)
        {
            _primed = true;
            return;
        }

        bool fire = registers.Word(FireHeld) != 0;
        foreach (CombatSceneObject o in appeared)
        {
            bool near = player is { } p && Distance(o, p) <= NearFeet;
            if (o.ClassRecordRef == _explosion && _explosion != 0)
            {
                Impacts++;
                mission.VmEffects.Audio?.ObjectImpact(
                    new CombatPosition((int)(o.X * 256), (int)(o.Y * 256), (int)(o.Z * 256)), loud: true);
            }
            else if (o.ClassRecordRef == _bullet && _bullet != 0 && fire && near)
            {
                Shots++;
                mission.PlayerEvents.PlayFireTone(registers.Word(SelectedWeaponClass));
            }
            else if ((o.ClassRecordRef == _chaff || o.ClassRecordRef == _flare) && o.ClassRecordRef != 0 && near)
            {
                Countermeasures++;
                mission.PlayerEvents.PlayCountermeasureSound();
            }
        }
    }

    private static double Distance(CombatSceneObject a, CombatSceneObject b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static ushort Class(DataTree tree, string name) =>
        tree.ExeMeshes.TryGetValue(name, out ExeMeshDocumentDto? document) && document.Slot?.Dgroup is { } dgroup
            ? (ushort)PortHex.Parse(dgroup)
            : (ushort)0;
}
