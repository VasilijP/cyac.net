using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Lifecycle;
using CYAC.Port.Core.Sim.Combat.Player;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the kernel-side consequences of a bullet: the KILL block, the two reactions that are
/// mission logic rather than gunnery, and the player-side outcomes.  The module decides WHAT happened; the sink runs
/// the kernel's own routines that make it happen.
/// </summary>
public interface IGunneryKillSink
{
    /// <summary>
    /// VM mode 4 on the victim's engagement block — "an engagement starts when you are hit" — with
    /// <c>g_new_engagement_owner [0xEDE2]</c> = the attacker (<c>image@0x0BF04..0x0BF14</c>).  Every scoring hit.
    /// </summary>
    /// <param name="victimRef">The struck object.</param>
    /// <param name="attackerRef">The shooter.</param>
    void EngagementReaction(ushort victimRef, ushort attackerRef);

    /// <summary>
    /// The contact-reinforcement spawn (<c>engagement_player_contact_coalition_spawn @image@0x0BA20</c>) with its entry
    /// die spread over <paramref name="rollsPerBurst"/> rolls (<see cref="ReinforcementOdds"/>).
    /// </summary>
    /// <param name="victimRef">The struck object.</param>
    /// <param name="attackerRef">The shooter (the routine's own gate passes only the player).</param>
    /// <param name="rollsPerBurst">M.</param>
    void ContactReinforcement(ushort victimRef, ushort attackerRef, double rollsPerBurst);

    /// <summary>The "target damaged" advisory (<c>image@0x0BFAB</c>).</summary>
    /// <param name="attackerRef">The shooter.</param>
    /// <param name="victimRef">The struck object.</param>
    void Advisory(ushort attackerRef, ushort victimRef);

    /// <summary>
    /// Retires a gun-class burst TOKEN the module has read, through the kernel's own
    /// <c>combat_spawn_depart @image@0x0262D</c> (film departure record, 4x19 rows, the targeting counter, the slot, the
    /// pool object's ACTIVE bit, and the faction's live-shot count <c>[0xB494]</c>/<c>[0xB168]</c>).  In classic a
    /// tracer retires when it scores or expires; a precise token would otherwise live its whole lifetime and hold one of
    /// the faction's 15 live-shot places (<c>image@0x02465</c>), throttling the very trigger it signals.
    /// </summary>
    /// <param name="record">The token's spawn record.</param>
    void RetireToken(SpawnRecordRef record);

    /// <summary>The damage-smoke trail a hurt aircraft starts carrying (<c>image@0x0BF92</c>).</summary>
    /// <param name="ownerRef">The victim block's <c>+0x02</c> owner.</param>
    /// <param name="variant">1 or 2.</param>
    void DamageSmoke(ushort ownerRef, byte variant);

    /// <summary>The impact sound (<c>sfx_object_impact_dispatch @image@0x29BA3</c>).</summary>
    /// <param name="at">Where.</param>
    void ImpactSound(CombatPosition at);

    /// <summary>The player-hit feedback cluster (<c>image@0x0BEAA..0x0BEDB</c>).</summary>
    /// <param name="damage">The damage word it branches on.</param>
    void PlayerHitFeedback(short damage);

    /// <summary>
    /// The player's STRUCTURAL FAILURE: the roulette's fatal arm 23 (<c>image@0x0FB9E</c>), dispatched once,
    /// deterministically, when <c>[0xF1CC]</c> first passes the ceiling (5 — no 10/256 roll, no other arm).
    /// </summary>
    /// <param name="damage">The damage word the arm receives.</param>
    /// <param name="armRandom">
    /// The stream the arm's own internal draw (<c>rand(5) + 5</c>, <c>image@0x0FBB7..0x0FBBF</c>) comes from — the module's
    /// <c>Gunnery</c> stream, so a located hit never moves the kernel's shared LFSR.
    /// </param>
    void PlayerStructuralFailure(short damage, ICombatRandom armRandom);

    /// <summary>
    /// One ORIGINAL roulette arm, chosen by hit LOCATION instead of the weighted roll:
    /// <c>PlayerDamageRoulette.Dispatch</c> (the 24-arm table at <c>image@0x0FBD5</c> and the shared
    /// <c>[0xF1E0+n]</c> bump at <c>image@0x0F891</c>), so the cockpit text, the flags, the flight-damage channel and
    /// the sustain tick's deadlines are the original's.
    /// </summary>
    /// <param name="arm">The arm, 0..23.</param>
    /// <param name="damage">The damage word the arm receives (clamped to <c>0xFF</c> as <c>image@0x0F7FA</c> does).</param>
    /// <param name="armRandom">The stream the arm's own internal draws come from (the module's <c>Gunnery</c> stream).</param>
    void PlayerArm(int arm, short damage, ICombatRandom armRandom);

    /// <summary>
    /// The pilot is KILLED by a located hit (the cockpit ladder's last stage).  No arm of the original kills the
    /// pilot at once: the original's pilot death is the sustain tick's death deadline <c>[0xBD06]</c>, which arm 22
    /// (<c>image@0x0FB57..0x0FB9C</c>) sets 10–14 minutes ahead (light) or 90 s ahead (serious), and which
    /// <c>engagement_per_frame_tick</c> fires at <c>image@0x0FE3C..0x0FE57</c> (<c>[0xEE58]:= 1</c>,
    /// <c>scene_setup_or_camera_reset(2)</c>, <c>[0xC390]:= frame + 4</c>).  A lethal wound brings that same deadline
    /// forward to NOW — the original's own death path, on the next odd master frame.
    /// </summary>
    void PlayerPilotKilled();

    /// <summary>
    /// The KILL block of <c>engagement_slot_fire_handler</c> (<c>image@0x0BFB6..0x0C07A</c>) plus its write-back and
    /// epilogue effects, exactly once per victim, with the bullet's shooter and class as the attacker.
    /// </summary>
    /// <param name="victimRef">The destroyed object (its <c>HitPoints</c> byte already 0).</param>
    /// <param name="attackerRef">The shooter.</param>
    /// <param name="weaponClassRef">The bullet's weapon class.</param>
    /// <param name="impact">Where the killing bullet struck (sim units).</param>
    /// <param name="rollsPerBurst">M, for the kill's own contact-reinforcement call.</param>
    void Kill(ushort victimRef, ushort attackerRef, ushort weaponClassRef, CombatPosition impact, double rollsPerBurst);

    /// <summary>
    /// An AI aircraft died in a COLLISION (another aircraft, or the scenery when <paramref name="otherRef"/> is 0):
    /// the KILL block of <see cref="Kill"/> WITHOUT any credit — no advisor line, no kill tally, no contact
    /// reinforcement, no weapon die — then the kernel's own death (VM mode 5 while airborne, else kill finalisation),
    /// the radio kill call, the mission module's <c>on_slot_destroyed</c>, the explosion and the loud impact sound.
    /// </summary>
    /// <param name="victimRef">The destroyed object (its <c>HitPoints</c> byte already 0).</param>
    /// <param name="otherRef">The other party, or 0 for scenery.</param>
    /// <param name="impact">Where it struck (sim units).</param>
    void CollisionKill(ushort victimRef, ushort otherRef, CombatPosition impact);

    /// <summary>
    /// The PLAYER died in a collision: <c>destroyed_flag_set_and_frame_deadline_arm @image@0x1004A</c> (<c>[0xC32F]
    /// == 0 → [0xEE58]:= 1, [0xC390]:= frame + 4</c>), the flag <see cref="Session.PlayerFate"/> reads as the end;
    /// the module's <c>PlayerCollisionRef</c> names the cause (Rammed → COLLISION).
    /// </summary>
    /// <param name="otherRef">The other party, or 0 for scenery.</param>
    void PlayerCollision(ushort otherRef);
}

/// <summary>
/// The session's <see cref="IGunneryKillSink"/>: the kernel's own routines, called over its own seams
/// (<see cref="CombatKernelContext"/>), in the order <c>engagement_slot_fire_handler</c> calls them.
/// </summary>
/// <param name="context">The mission's kernel context.</param>
public sealed class KernelGunnerySink(CombatKernelContext context) : IGunneryKillSink
{
    private readonly CombatKernelContext _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <inheritdoc/>
    public void EngagementReaction(ushort victimRef, ushort attackerRef)
    {
        ProjectileKernelContext k = _context.Projectiles;
        CombatObjectView victim = new CombatObjectView(k.Arena, victimRef);
        k.Registers.SetWord(EngagementFireResolver.NewEngagementOwnerDgroupOffset, attackerRef);   // image@0x0BF04
        k.Vm.Advance(k.Registers, k.Arena, victim.EngagementBlockRef, 4);                       // image@0x0BF14
    }

    /// <inheritdoc/>
    public void ContactReinforcement(ushort victimRef, ushort attackerRef, double rollsPerBurst) =>
        EngagementCoalitionSpawn.Run(_context.Lifecycle, victimRef, attackerRef, rollsPerBurst);

    /// <inheritdoc/>
    public void Advisory(ushort attackerRef, ushort victimRef) =>
        _context.Projectiles.Events.AdvisoryText(attackerRef, victimRef);

    /// <inheritdoc/>
    public void RetireToken(SpawnRecordRef record) => CombatSpawnDepart.Depart(_context.Projectiles, record);

    /// <inheritdoc/>
    public void DamageSmoke(ushort ownerRef, byte variant) =>
        _context.Projectiles.Events.SpawnDamageSmoke(ownerRef, variant);

    /// <inheritdoc/>
    public void ImpactSound(CombatPosition at) => _context.Projectiles.Events.PlayImpactSound(at, 0);

    /// <inheritdoc/>
    public void PlayerHitFeedback(short damage) => _context.Projectiles.Events.PlayerHitFeedback(damage, 0);

    /// <inheritdoc/>
    public void PlayerStructuralFailure(short damage, ICombatRandom armRandom) => PlayerArm(23, damage, armRandom);

    /// <inheritdoc/>
    public void PlayerArm(int arm, short damage, ICombatRandom armRandom)
    {
        ArgumentNullException.ThrowIfNull(armRandom);
        PlayerDamageRoulette.Dispatch(ArmContext(armRandom), arm, (short)Math.Clamp((int)damage, 0, 0xFF));
    }

    /// <inheritdoc/>
    public void PlayerPilotKilled()
    {
        CombatRegisters registers = _context.Player.Registers;
        registers.SetWord(PlayerCombatOffsets.DeathDeadlineFrame, registers.Word(PlayerCombatOffsets.MasterFrameCounter));
    }

    /// <summary>The roulette arms' census when the module dispatches them (instrumentation only).</summary>
    public PlayerCombatCensus? ArmCensus => _armContext?.Census;

    private PlayerCombatContext? _armContext;
    private ICombatRandom? _armRandom;

    /// <summary>The player context with the arm's random replaced (built once per stream).</summary>
    private PlayerCombatContext ArmContext(ICombatRandom random)
    {
        if (_armContext is null || !ReferenceEquals(_armRandom, random))
        {
            PlayerCombatContext player = _context.Player;
            _armRandom = random;
            _armContext = new PlayerCombatContext
            {
                Registers = player.Registers,
                Arena = player.Arena,
                StaticData = player.StaticData,
                Random = random,
                Damage = player.Damage,
                Events = player.Events,
            };
        }

        return _armContext;
    }

    /// <inheritdoc/>
    public void PlayerCollision(ushort otherRef) => Session.PlayerEject.ArmDestroyedFlagDeadline(_context.Player.Registers);

    /// <inheritdoc/>
    public void CollisionKill(ushort victimRef, ushort otherRef, CombatPosition impact)
    {
        ProjectileKernelContext k = _context.Projectiles;
        CombatRegisters registers = k.Registers;
        PoolArena arena = k.Arena;
        CombatObjectView victim = new CombatObjectView(arena, victimRef);
        EngagementBlockView block = new EngagementBlockView(arena, victim.EngagementBlockRef);
        ushort prototypeRef = block.PrototypeRef;
        k.Events.RadioKillCall(victimRef);                                      // as image@0x0BFD5
        k.Lifecycle.OnSlotDestroyed(registers, arena, victimRef);               // as image@0x0C00B

        // As image@0x0C011..0x0C039: an aircraft still above its own ground clearance falls (VM mode 5), else it is
        // finalised where it is.  No weapon die (image@0x0C040 is a guided-weapon roll): the close-range flag stays 0.
        byte prototypeFlags = k.StaticData.Byte(prototypeRef + 0x0C);
        int clearance = k.StaticData.Word(victim.ClassRef + 0x2C);
        bool killFinalized;
        if ((prototypeFlags & 0x08) != 0 && (prototypeFlags & 0x03) == 0 && clearance < victim.Position.Y)
        {
            k.Vm.Advance(registers, arena, block.Offset, 5);                    // as image@0x0C05C
            killFinalized = false;
        }
        else
        {
            CombatSpawnDepart.KillFinalize(k, victimRef);                       // as image@0x0C071
            killFinalized = true;
        }

        block.HitPoints = 0;
        k.Events.ScheduleDeferredEffect(impact, victimRef, 1, killFinalized ? (byte)1 : (byte)0);
        k.Events.PlayImpactSound(impact, 1);
        _ = otherRef;
    }

    /// <inheritdoc/>
    public void Kill(ushort victimRef, ushort attackerRef, ushort weaponClassRef, CombatPosition impact, double rollsPerBurst)
    {
        ProjectileKernelContext k = _context.Projectiles;
        CombatRegisters registers = k.Registers;
        PoolArena arena = k.Arena;
        CombatObjectView victim = new CombatObjectView(arena, victimRef);
        EngagementBlockView block = new EngagementBlockView(arena, victim.EngagementBlockRef);
        ushort prototypeRef = block.PrototypeRef;
        bool attackerIsPlayer = attackerRef == registers.PlayerObjectRef;
        WeaponClassView weapon = new WeaponClassView(k.StaticData, weaponClassRef);
        bool killFinalized;

        if (attackerIsPlayer)                                                   // image@0x0BFB6
        {
            k.Events.AdvisorMessage((block.Flags & 0x40) != 0 ? (byte)0 : (byte)1);
        }

        k.Events.RadioKillCall(victimRef);                                      // image@0x0BFD5

        // image@0x0BFE5..0x0C006 — only the player's kills tally, and only for prototypes with neither +0x0C bit 0/1.
        if (attackerIsPlayer && (k.StaticData.Byte(prototypeRef + 0x0C) & 0x03) == 0)
        {
            int tally = (block.Flags & 0x40) != 0
                ? EngagementFireResolver.KillTallyBDgroupOffset
                : EngagementFireResolver.KillTallyADgroupOffset;
            registers.SetWord(tally, unchecked((ushort)(registers.Word(tally) + 1)));
        }

        k.Lifecycle.OnSlotDestroyed(registers, arena, victimRef);               // image@0x0C00B

        // image@0x0C011..0x0C039 — the CLOSE-RANGE arm (an aircraft still above its own ground clearance): VM mode 5.
        byte prototypeFlags = k.StaticData.Byte(prototypeRef + 0x0C);
        int clearance = k.StaticData.Word(victim.ClassRef + 0x2C);
        if ((prototypeFlags & 0x08) != 0 && (prototypeFlags & 0x03) == 0 && clearance < victim.Position.Y)
        {
            if ((weapon.ClassFlags & 0x01) != 0 && k.Random.Rand8() < 0x50)   // image@0x0C040..0x0C04E (never a gun)
            {
                registers.SetByte(EngagementFireResolver.CloseRangeFlagDgroupOffset, 1);
            }

            k.Vm.Advance(registers, arena, block.Offset, 5);                    // image@0x0C05C
            registers.SetByte(EngagementFireResolver.CloseRangeFlagDgroupOffset, 0);
            killFinalized = false;
        }
        else
        {
            CombatSpawnDepart.KillFinalize(k, victimRef);                       // image@0x0C071
            killFinalized = true;
        }

        // image@0x0C07C..0x0C095 — the write-back (already 0) and the contact reaction.
        block.HitPoints = 0;
        ContactReinforcement(victimRef, attackerRef, rollsPerBurst);

        // image@0x0C097.. — the epilogue: the kill's deferred effect (lethal forced to 1 at image@0x0BFDC) and the
        // loud impact sound.  The shot itself is not departed: the kernel's token is not the bullet.
        k.Events.ScheduleDeferredEffect(impact, victimRef, 1, killFinalized ? (byte)1 : (byte)0);
        k.Events.PlayImpactSound(impact, 1);
    }
}
