namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — FIRE CONTROL for one aircraft's one weapon slot: every real gun of the battery fires at its own
/// realistic cadence (a P-51D's six guns, each at its own rate).
/// </summary>
/// <remarks>
/// <para>
/// <b>Trigger.</b>  The kernel's burst TOKEN (a new shot in a spawn slot, <see cref="BurstTokenDetector"/>) is the
/// trigger signal: a token opens the battery or keeps it open until <see cref="TriggerUntilTick"/> = token tick + one
/// 64-tick window (<c>weapon_fire_event_scheduler @image@0x03514</c> fires once per window while the trigger is held)
/// + <see cref="GraceTicks"/>; no token by then = released.  <see cref="Release"/> closes it early (the player's
/// trigger word reading 0).
/// </para>
/// <para>
/// <b>Cadence.</b>  Each gun has its own clock at <c>60 / rpm</c> seconds; when the trigger OPENS the guns are
/// phase-staggered evenly — gun <c>i</c> fires first at <c>i / count</c> of the period after the token — and while it
/// stays open the clocks run on uninterrupted, so the aircraft's stream is continuous (6 × 800 rpm → one round every
/// 12.5 ms).  Rounds are born at their own fractional tick between frames.
/// </para>
/// <para>
/// <b>Magazines.</b>  Per gun, real; an empty gun stops.  <see cref="TracerEvery"/> marks every N-th round of a gun's
/// belt (the first included) as a tracer.
/// </para>
/// </remarks>
public sealed class Battery
{
    /// <summary>The grace after a window during which a late token still counts as "held" (two 5-tick steps).</summary>
    public const double GraceTicks = 10.0;

    /// <summary>The burst window, ticks (<c>GunneryRounds.BurstWindowTicks</c>).</summary>
    public const double WindowTicks = Session.GunneryRounds.BurstWindowTicks;

    private readonly GunState[] _guns;

    /// <summary>Builds a battery with full magazines.</summary>
    /// <param name="spec">The table's battery.</param>
    /// <param name="tracerEvery">The belt's tracer interval (the game's <c>ammoPerShot</c> unless the table overrides).</param>
    /// <param name="ticksPerSecond">The clock (<see cref="TickClock.TicksPerSecond"/>).</param>
    public Battery(BatterySpec spec, int tracerEvery, double ticksPerSecond)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Spec = spec;
        TracerEvery = Math.Max(1, spec.TracerEveryOverride ?? tracerEvery);
        PeriodTicks = spec.Gun.PeriodSeconds * ticksPerSecond;
        _guns = new GunState[spec.Count];
        for (int i = 0; i < _guns.Length; i++)
        {
            _guns[i].Rounds = spec.RoundsPerGun[i];
        }
    }

    /// <summary>The table row.</summary>
    public BatterySpec Spec { get; }

    /// <summary>One tracer every this many rounds of a gun's belt.</summary>
    public int TracerEvery { get; private set; }

    /// <summary>
    /// The token's class names the game's <c>N = ammoPerShot</c>: the belt's tracer interval follows it (the table's
    /// <c>conventions.tracerEvery</c>), unless the table states a real belt.
    /// </summary>
    /// <param name="ammoPerShot">The class's <c>+0x2C</c>.</param>
    public void UseGameRoundsPerBurst(int ammoPerShot) =>
        TracerEvery = Math.Max(1, Spec.TracerEveryOverride ?? ammoPerShot);

    /// <summary>One gun's period, ticks.</summary>
    public double PeriodTicks { get; }

    /// <summary>Whether the trigger is held.</summary>
    public bool Firing { get; private set; }

    /// <summary>The tick the trigger counts as released at, unless another token comes.</summary>
    public double TriggerUntilTick { get; private set; } = double.NegativeInfinity;

    /// <summary>Rounds left over every gun.</summary>
    public int TotalRounds
    {
        get
        {
            int total = 0;
            foreach (GunState gun in _guns)
            {
                total += gun.Rounds;
            }

            return total;
        }
    }

    /// <summary>Rounds left in one gun.</summary>
    /// <param name="gun">The gun index.</param>
    public int RoundsIn(int gun) => _guns[gun].Rounds;

    /// <summary>The next tick one gun fires at (while firing).</summary>
    /// <param name="gun">The gun index.</param>
    public double NextTick(int gun) => _guns[gun].NextTick;

    /// <summary>The body-frame muzzle offset of the last token (feet).</summary>
    public Vec3D MuzzleBody { get; set; }

    /// <summary>
    /// Whether the battery's guns alternate sides: the game toggles the muzzle on EVERY shot — the body offset's lateral
    /// component is negated on alternate shots unless the class has <c>+0x24</c> bit <c>0x20</c>
    /// (<c>image@0x03965..0x03986</c>, <c>image@0x0348E</c>) — so at the real cadence the odd guns fire from the mirrored
    /// muzzle and the battery fires from both wings at once.
    /// </summary>
    public bool MirrorsMuzzle { get; set; } = true;

    /// <summary>The body-frame muzzle a given gun fires from.</summary>
    /// <param name="gun">The gun index.</param>
    public Vec3D MuzzleFor(int gun) =>
        MirrorsMuzzle && (gun & 1) == 1 ? MuzzleBody with { X = -MuzzleBody.X } : MuzzleBody;

    /// <summary>The body-frame aim of the last token (unit).</summary>
    public Vec3D AimBody { get; set; } = new(0, 0, 1);

    /// <summary>
    /// The kernel weapon class the last token named — the damage scale, multiplier, N and lifetime of this battery's
    /// rounds are that class's.
    /// </summary>
    public ushort WeaponClassRef { get; set; }

    /// <summary>A token arrived at <paramref name="tick"/>: open the trigger, or keep it open.</summary>
    /// <param name="tick">The token's tick.</param>
    public void Pull(double tick)
    {
        if (!Firing || tick > TriggerUntilTick)
        {
            Firing = true;
            for (int i = 0; i < _guns.Length; i++)
            {
                _guns[i].NextTick = tick + (PeriodTicks * i / _guns.Length);
            }
        }

        TriggerUntilTick = tick + WindowTicks + GraceTicks;
    }

    /// <summary>The trigger was released at <paramref name="tick"/> (no round is born after it).</summary>
    /// <param name="tick">The release tick.</param>
    public void Release(double tick)
    {
        if (Firing && tick < TriggerUntilTick)
        {
            TriggerUntilTick = tick;
        }
    }

    /// <summary>
    /// Every round the battery fires in <c>(fromTick, toTick]</c>, in birth order (ties by gun index), appended to
    /// <paramref name="births"/>.  A gun with an empty magazine is silent; with <paramref name="unlimited"/> (the
    /// unlimited-ammunition cheat <c>[0xE46C]</c>) no magazine is decremented.
    /// </summary>
    /// <param name="fromTick">The interval's open start.</param>
    /// <param name="toTick">Its closed end.</param>
    /// <param name="unlimited">Whether rounds are free.</param>
    /// <param name="births">The list to append to.</param>
    public void Fire(double fromTick, double toTick, bool unlimited, List<Birth> births)
    {
        ArgumentNullException.ThrowIfNull(births);
        if (!Firing)
        {
            return;
        }

        double end = Math.Min(toTick, TriggerUntilTick);
        int first = births.Count;
        for (int i = 0; i < _guns.Length; i++)
        {
            ref GunState gun = ref _guns[i];
            while (gun.NextTick <= end && gun.Rounds > 0)
            {
                births.Add(new Birth(i, gun.NextTick, gun.Belt % TracerEvery == 0));

                if (!unlimited)
                {
                    gun.Rounds--;
                }

                gun.Belt++;
                gun.NextTick += PeriodTicks;
            }
        }

        if (births.Count - first > 1)
        {
            births.Sort(first, births.Count - first, BirthOrder.Instance);
        }

        if (toTick >= TriggerUntilTick)
        {
            Firing = false;
        }
    }

    /// <summary>Scales every magazine by a fraction (a mid-sortie switch inherits the game's remaining share).</summary>
    /// <param name="fraction">The share left, 0..1.</param>
    public void ScaleMagazines(double fraction)
    {
        double f = Math.Clamp(fraction, 0.0, 1.0);
        for (int i = 0; i < _guns.Length; i++)
        {
            _guns[i].Rounds = (int)Math.Round(Spec.RoundsPerGun[i] * f);
        }
    }

    /// <summary>
    /// Sets every magazine to its REAL belt × a factor (the AI ammunition factor): no cap, a factor above 1 is the
    /// point.
    /// </summary>
    /// <param name="factor">The factor, ≥ 0.</param>
    public void SetMagazineFactor(double factor)
    {
        double f = Math.Max(0.0, factor);
        for (int i = 0; i < _guns.Length; i++)
        {
            _guns[i].Rounds = (int)Math.Min(int.MaxValue / 4, Math.Round(Spec.RoundsPerGun[i] * f));
        }
    }

    /// <summary>Scales every gun's REMAINING rounds by a ratio (a live change of the AI ammunition factor).</summary>
    /// <param name="ratio">new / old, ≥ 0.</param>
    public void RescaleRemaining(double ratio)
    {
        double r = Math.Max(0.0, ratio);
        for (int i = 0; i < _guns.Length; i++)
        {
            _guns[i].Rounds = (int)Math.Min(int.MaxValue / 4, Math.Round(_guns[i].Rounds * r));
        }
    }

    /// <summary>Folds the battery's state into a checkpoint hash.</summary>
    /// <param name="sink">The writer.</param>
    internal void AppendTo(Action<double> sink)
    {
        sink(Firing ? 1 : 0);
        sink(TriggerUntilTick);
        foreach (GunState gun in _guns)
        {
            sink(gun.Rounds);
            sink(gun.NextTick);
            sink(gun.Belt);
        }
    }

    private struct GunState
    {
        public int Rounds;
        public double NextTick;
        public long Belt;
    }

    private sealed class BirthOrder : IComparer<Birth>
    {
        public static BirthOrder Instance { get; } = new();

        public int Compare(Birth x, Birth y)
        {
            int byTick = x.Tick.CompareTo(y.Tick);
            return byTick != 0 ? byTick : x.Gun.CompareTo(y.Gun);
        }
    }
}

/// <summary>One round leaving a gun.</summary>
/// <param name="Gun">The gun's index in its battery.</param>
/// <param name="Tick">The fractional frame-time tick it leaves at.</param>
/// <param name="IsTracer">Whether it is a tracer round of the belt.</param>
public readonly record struct Birth(int Gun, double Tick, bool IsTracer);
