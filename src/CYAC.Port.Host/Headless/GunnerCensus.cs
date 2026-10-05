using System.Globalization;
using System.Text.Json;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Sim;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Combat.Player;
using CYAC.Port.Core.Sim.Gunnery;
using CYAC.Port.Core.Sim.Session;
using CYAC.Port.Host.Configuration;
using CYAC.Port.Host.Sim;

namespace CYAC.Port.Host.Headless;

/// <summary>
/// PRECISE GUNNERY — the CALIBRATION GUNNER (<c>--gunner</c>): a headless instrument that measures what precise
/// gunnery costs in ROUNDS PER KILL, never rendered, never recorded, never part of a live sortie.
/// </summary>
/// <remarks>
/// <para>
/// <b>Modes.</b>
/// <c>fly</c> — the <see cref="PursuitAutopilot"/> steering at a ballistic LEAD point (<see cref="LeadSolver"/>, the
/// module's own ballistics, two corrections) instead of the target, firing the player's own guns through the kernel's own
/// trigger only when the predicted miss of the nose line at the target's range is inside the target's silhouette radius
/// and the range is under <c>--gunner-limit</c>.
/// <c>astern</c> / <c>quarter</c> / <c>beam</c> / <c>abeam</c> / <c>high</c> — a GUN MOUNT (<see cref="GunnerMount"/>,
/// an <see cref="IGunneryInstrument"/> inside the module) re-placed every <c>--gunner-period</c> seconds at 0 / 30 / 60 /
/// 90° off the target's tail in the horizontal plane (high = 60° above the tail in the vertical plane) at
/// <c>--gunner-range</c>, flying straight at the target's velocity of that moment in between (a matched pursuer whose
/// geometry drifts as the target manoeuvres), firing a real battery's cadence along the lead solution with the gun's own
/// dispersion — "perfect aim" — as the PLAYER (so the player's damage law applies; the player's own aircraft flies the
/// pursuit pilot with the trigger held off and is made invincible, a labelled instrument cheat, so the census does not
/// end with the player).
/// <c>observe</c> — the plain <c>--pursue</c> pilot; measures the AI's rounds at the player (closest approach within
/// <c>--gunner-reach</c>), the hits and the points taken per minute of engagement.
/// </para>
/// <para>
/// <b>Why a mount and not a teleported aeroplane.</b>  The flight kernel keeps its own attitude (a heading write is
/// ignored), so a re-placed player could not POINT its guns at a lead solution; the mount is the nearest
/// faithful thing — the player's battery and damage law, fired from a known geometry.
/// </para>
/// </remarks>
public static class GunnerCensus
{
    /// <summary>The mount modes, in table order.</summary>
    public static readonly IReadOnlyList<string> MountModes = ["astern", "quarter", "beam", "abeam", "high"];

    /// <summary>The angle off the target's tail of a mount mode, degrees.</summary>
    /// <param name="mode">The mode.</param>
    public static double AngleOffTail(string mode) => mode switch
    {
        "astern" => 0.0,
        "quarter" => 30.0,
        "beam" => 60.0,
        "abeam" => 90.0,
        "high" => 60.0,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "not a mount mode"),
    };

    /// <summary>Runs the census the options name and prints (and optionally writes) its JSON.</summary>
    /// <param name="options">The command line.</param>
    /// <param name="tree">The data tree.</param>
    /// <param name="output">Where to print.</param>
    /// <returns>The exit code.</returns>
    public static int Run(FlyOptions options, DataTree tree, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(output);
        string mode = (options.Gunner ?? string.Empty).Trim().ToLowerInvariant();
        if (mode != "fly" && mode != "observe" && !MountModes.Contains(mode))
        {
            output.WriteLine($"--gunner: unknown mode '{options.Gunner}' (fly|astern|quarter|beam|abeam|high|observe)");
            return 2;
        }

        if (options.RecordNamedOnCommandLine && !string.Equals(options.Record?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            output.WriteLine("--gunner never records: its rounds are not inputs, so a log could not replay them.");
            return 2;
        }

        if (options.Mission is null)
        {
            output.WriteLine("--gunner needs --mission <slot>.");
            return 2;
        }

        options.Headless = true;
        options.Record = "off";
        options.RecorderArmed = false;
        options.Pursue = false;
        FlightSession session = Program.OpenSession(options, tree);
        if (session.Mission is not { PreciseGunnery: { } module } mission)
        {
            output.WriteLine("--gunner needs a mission in precise gunnery.");
            return 2;
        }

        // The census may fly an older hit-model law (for a depth comparison): set on the module at step 0,
        // instrument only.
        if (options.GunnerHitModel is { } lawWord)
        {
            HitModelLaw? law = Enum.GetValues<HitModelLaw>().Cast<HitModelLaw?>()
                .FirstOrDefault(l => string.Equals(SessionLogs.HitModelWord(l!.Value), lawWord.Trim(), StringComparison.Ordinal));
            if (law is null)
            {
                output.WriteLine($"--gunner-hit-model: unknown law '{lawWord}'");
                return 2;
            }

            module.HitModel = law.Value;
        }

        if (string.Equals(options.GunnerTarget, "list", StringComparison.OrdinalIgnoreCase))
        {
            return ListPrototypes(session, mission, module, output);
        }

        GunnerContext context = new GunnerContext(mission, module, options);
        GunnerTracker tracker = new GunnerTracker(context);
        AiFireObserver? observer = null;
        GunnerMount? mount = null;
        GunnerAim? aim = null;
        switch (mode)
        {
            case "fly":
                aim = new GunnerAim(context);
                session.Pursuit = new PursuitAutopilot { Aim = aim.Command, GunnerPitchGain = options.GunnerPitchGain, GunnerRollGain = options.GunnerRollGain };
                break;
            case "observe":
                session.Pursuit = new PursuitAutopilot();
                observer = new AiFireObserver(context, options.GunnerReach);
                module.BulletObserver = observer;
                break;
            default:
                session.Pursuit = new PursuitAutopilot { HoldFire = true };
                mount = new GunnerMount(context, mode, options.GunnerRange, options.GunnerPeriod, options.GunnerGun, options.GunnerAimError);
                if (mount.Error is { } error)
                {
                    output.WriteLine(error);
                    return 2;
                }

                module.Instrument = mount;
                break;
        }

        double limitSeconds = Math.Max(1.0, options.GunnerSeconds);
        long startTick = GunneryRounds.FrameTime(mission.Combat.Registers);
        string ended = "time";
        long lastTick = startTick;
        int stalled = 0;
        double lastTargetSeconds = 0.0;
        while (true)
        {
            if (mount is not null || (observer is not null && options.GunnerInvincible))   // observe's long-sample variant
            {
                // Labelled instrument cheat: the player's aircraft is invincible while the mount shoots (it would
                // otherwise end the census when a bandit or the ground got it; it never fires).
                mission.Combat.Registers.SetByte(PlayerCombatOffsets.CheatInvincible, 1);
            }

            session.Step();
            context.Observe();
            tracker.AfterStep();
            observer?.AfterStep();
            double seconds = (GunneryRounds.FrameTime(mission.Combat.Registers) - startTick) / TickClock.TicksPerSecond;
            if (seconds >= limitSeconds)
            {
                break;
            }

            // The mount does not need the player's aircraft (it may crash; the census goes on); fly and observe do.
            if (mount is null && session.Fate is { } fate && fate.Phase != PlayerFatePhase.Flying)
            {
                ended = $"player {fate.Phase} {fate.Cause} at {seconds:F1} s";
                break;
            }

            long tick = GunneryRounds.FrameTime(mission.Combat.Registers);
            stalled = tick == lastTick ? stalled + 1 : 0;
            lastTick = tick;
            if (stalled > 200)
            {
                ended = $"the mission stopped advancing at {seconds:F1} s (fate {session.Fate?.Phase})";
                break;
            }

            if (context.Target != 0)
            {
                lastTargetSeconds = seconds;
            }
            else if (mode != "observe" && seconds - lastTargetSeconds > (lastTargetSeconds > 0.0 ? 120.0 : 240.0))
            {
                ended = $"no {context.TargetName ?? "target"} for {seconds - lastTargetSeconds:F0} s at {seconds:F1} s";
                break;
            }
        }

        double elapsed = (GunneryRounds.FrameTime(mission.Combat.Registers) - startTick) / TickClock.TicksPerSecond;
        Dictionary<string, object?> result = new Dictionary<string, object?>
        {
            ["mission"] = options.Mission,
            ["mode"] = mode,
            ["target"] = options.GunnerTarget,
            ["modelSizeTimesReal"] = Core.Model.World.ModelScale.TimesReal(mission.ModelScalePermille),
            ["propToughness"] = module.PropToughnessPermille / 1000.0,
            ["armourKappa"] = module.Knobs.ArmourKappa,
            ["bulletRadius"] = module.Knobs.BulletRadiusFeet,
            ["bulletPower"] = module.Knobs.BulletPower,
            ["hitModel"] = SessionLogs.HitModelWord(module.HitModel),
            ["aiAim"] = AiAimLaws.Word(module.AiAim),
            ["aiAimExponent"] = module.AiAimScaleExponentPermille / 1000.0,
            ["aiAimSigmaMrad"] = module.Knobs.AiAimSigmaMilliMrad.ToArray().Select(v => v / 1000.0).ToArray(),
            ["aiLeadFraction"] = module.Knobs.AiLeadFractionMilli.ToArray().Select(v => v / 1000.0).ToArray(),
            ["aiAimFactor"] = module.AiAimFactor,
            ["difficulty"] = mission.Combat.Registers.Byte(Core.Sim.Combat.Lifecycle.LifecycleOffsets.DifficultyLevel),
            ["seconds"] = Math.Round(elapsed, 2),
            ["ended"] = ended,
            ["shooter"] = mount?.ShooterName ?? (mode == "fly" ? context.PlayerBatteryName() : null),
            ["range"] = mount is null ? null : options.GunnerRange,
            ["period"] = mount is null ? null : options.GunnerPeriod,
            ["aimErrorMrad"] = mount is null ? null : options.GunnerAimError,
            ["invincible"] = mount is not null || (observer is not null && options.GunnerInvincible),
            ["census"] = mode == "observe" ? null : tracker.Summary(mount, elapsed),
            ["aiOnPlayer"] = observer?.Summary(elapsed),
            ["flyingAim"] = aim?.Summary(),
            ["moduleCensus"] = new Dictionary<string, object?>
            {
                ["roundsBorn"] = module.Census.RoundsBorn,
                ["aiRoundsFired"] = module.Census.AiRoundsFired,          // The AI's rounds by target, and the lead law's census
                ["aiRoundsAtPlayer"] = module.Census.AiRoundsAtPlayer,
                ["aiRoundsAtAi"] = module.Census.AiRoundsAtAi,
                ["aiRoundsNoTarget"] = module.Census.AiRoundsNoTarget,
                ["aiSprayTokens"] = module.Census.AiSprayTokens,
                ["aiLeadRounds"] = module.Census.AiLeadRounds,
                ["aiLeadNoTarget"] = module.Census.AiLeadNoTarget,
                ["aiLeadNoSolution"] = module.Census.AiLeadNoSolution,
                ["aiLeadDeviated"] = module.Census.AiLeadDeviated,
                ["aiLeadPartial"] = module.Census.AiLeadPartial,
                ["instrumentRounds"] = module.Census.InstrumentRoundsBorn,
                ["hits"] = module.Census.Hits,
                ["hitsByPlayer"] = module.Census.HitsByPlayer,
                ["hitsOnPlayer"] = module.Census.HitsOnPlayer,
                ["kills"] = module.Census.Kills,
                ["killsByPlayer"] = module.Census.KillsByPlayer,
                ["pathHits"] = module.Census.PathHits,
                ["pathGrazes"] = module.Census.PathGrazes,
                ["pathExits"] = module.Census.PathExits,
                ["pathFeetMean"] = Math.Round(module.Census.PathFeetMean, 2),
                ["pathFeetMax"] = Math.Round(module.Census.PathFeetMax, 2),
                ["pathDeeper"] = module.Census.PathDeeper,
                ["pathDeeperShare"] = Math.Round(module.Census.PathDeeperShare, 4),
            },
        };

        string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        output.WriteLine(json);
        if (options.GunnerOut is { } path)
        {
            string full = Path.GetFullPath(path, Program.LaunchDirectory ?? Directory.GetCurrentDirectory());
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json);
        }

        return 0;
    }

    private static int ListPrototypes(FlightSession session, MissionSession mission, GunneryModule module, TextWriter output)
    {
        SortedDictionary<string, HashSet<ushort>> seen = new SortedDictionary<string, HashSet<ushort>>(StringComparer.Ordinal);
        List<GunneryCandidates.Candidate> candidates = [];
        for (int i = 0; i < 3_600; i++)
        {
            session.Step();
            GunneryCandidates.Read(mission.Combat.Registers, mission.Combat.Arena, candidates);
            foreach (GunneryCandidates.Candidate c in candidates)
            {
                string name = c.IsPlayer
                    ? "(player)"
                    : module.World.PrototypeNames.GetValueOrDefault(mission.Combat.Arena.Word(c.EngagementBlockRef)) ?? $"proto{mission.Combat.Arena.Word(c.EngagementBlockRef):X4}";
                string key = $"{name} team{(c.TeamBit ? 1 : 0)}";
                if (!seen.TryGetValue(key, out HashSet<ushort>? set))
                {
                    seen[key] = set = [];
                }

                set.Add(c.ObjectRef);
            }

            if (session.Fate is { } fate && fate.Phase != PlayerFatePhase.Flying)
            {
                break;
            }
        }

        output.WriteLine($"PLAYER {session.AircraftBasename} {mission.Combat.Mission.AssetName}");
        foreach ((string key, HashSet<ushort> objects) in seen)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"PROTO {key} objects {objects.Count}"));
        }

        return 0;
    }
}

/// <summary>What the gunner's parts share: the session, the step's candidates and their motion.</summary>
internal sealed class GunnerContext
{
    private readonly Dictionary<ushort, (Vec3D Position, Vec3D Velocity, long Tick)> _motion = [];
    private readonly Dictionary<ushort, Vec3D> _acceleration = [];
    private readonly List<GunneryCandidates.Candidate> _candidates = [];

    public GunnerContext(MissionSession mission, GunneryModule module, FlyOptions options)
    {
        Mission = mission;
        Module = module;
        TargetName = string.IsNullOrWhiteSpace(options.GunnerTarget) ? null : options.GunnerTarget.Trim();
        LimitFeet = Math.Max(1.0, options.GunnerLimit);
    }

    public MissionSession Mission { get; }

    public GunneryModule Module { get; }

    public string? TargetName { get; }

    public double LimitFeet { get; }

    /// <summary>The current target (pool object), or 0.</summary>
    public ushort Target { get; set; }

    /// <summary>When the current target was acquired, ticks.</summary>
    public long TargetSince { get; set; }

    public PoolArena Arena => Mission.Combat.Arena;

    public CombatRegisters Registers => Mission.Combat.Registers;

    public ushort Player => Registers.PlayerObjectRef;

    public long Now => GunneryRounds.FrameTime(Registers);

    public IReadOnlyList<GunneryCandidates.Candidate> Candidates => _candidates;

    /// <summary>The last step's length, seconds.</summary>
    public double LastStepSeconds { get; private set; }

    private long _lastObserved = -1;

    /// <summary>Called once per step, after it: the candidates, their velocity and acceleration (finite differences).</summary>
    public void Observe()
    {
        GunneryCandidates.Read(Registers, Arena, _candidates);
        long now = Now;
        if (_lastObserved >= 0 && now > _lastObserved)
        {
            LastStepSeconds = (now - _lastObserved) / TickClock.TicksPerSecond;
        }

        _lastObserved = now;
        HashSet<ushort> live = [];
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            live.Add(c.ObjectRef);
            Vec3D at = Feet(c.Position);
            if (_motion.TryGetValue(c.ObjectRef, out (Vec3D Position, Vec3D Velocity, long Tick) last) && now > last.Tick)
            {
                double dt = (now - last.Tick) / TickClock.TicksPerSecond;
                Vec3D velocity = (at - last.Position) / dt;
                if ((at - last.Position).Length > GunneryModule.MaxSweepFeet)
                {
                    velocity = Vec3D.Zero;   // a teleport (a recycled slot): no motion to learn from
                }

                _acceleration[c.ObjectRef] = last.Tick > 0 && last.Velocity != Vec3D.Zero ? (velocity - last.Velocity) / dt : Vec3D.Zero;
                _motion[c.ObjectRef] = (at, velocity, now);
            }
            else
            {
                _motion[c.ObjectRef] = (at, Vec3D.Zero, now);
                _acceleration[c.ObjectRef] = Vec3D.Zero;
            }
        }

        foreach (ushort gone in _motion.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _motion.Remove(gone);
            _acceleration.Remove(gone);
        }
    }

    public bool TryMotion(ushort obj, out Vec3D position, out Vec3D velocity, out Vec3D acceleration)
    {
        acceleration = _acceleration.GetValueOrDefault(obj);
        if (_motion.TryGetValue(obj, out (Vec3D Position, Vec3D Velocity, long Tick) m))
        {
            position = m.Position;
            velocity = m.Velocity;
            return true;
        }

        position = velocity = Vec3D.Zero;
        return false;
    }

    public bool TryCandidate(ushort obj, out GunneryCandidates.Candidate candidate)
    {
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (c.ObjectRef == obj)
            {
                candidate = c;
                return true;
            }
        }

        candidate = default;
        return false;
    }

    public string? PrototypeName(in GunneryCandidates.Candidate c) =>
        Module.World.PrototypeNames.GetValueOrDefault(Arena.Word(c.EngagementBlockRef));

    public int HitPoints(in GunneryCandidates.Candidate c) => new EngagementBlockView(Arena, c.EngagementBlockRef).HitPoints;

    /// <summary>
    /// The target's silhouette radius, feet: a quarter of the mean of its hit model's span and length, at the posed size.
    /// </summary>
    public double SilhouetteRadius(ushort classRef)
    {
        if (Module.World.HitMesh(classRef, Module.HitModel) is not { } mesh)
        {
            return 10.0;
        }

        MeshHitModel model = MeshHitTester.ModelFor(mesh, Module.HitModel);
        double scale = MeshHitTester.PosedScale(model, Module.ModelScaleOf(classRef));
        double span = model.Max.X - model.Min.X;
        double length = model.Max.Z - model.Min.Z;
        return 0.25 * ((span + length) / 2.0) * scale;
    }

    /// <summary>A live victim of the requested class (HP &gt; 0, airborne), nearest to the player; 0 = none.</summary>
    public ushort PickTarget()
    {
        Vec3D player = TryMotion(Player, out Vec3D p, out _, out _) ? p : Vec3D.Zero;
        ushort best = 0;
        double bestDistance = double.MaxValue;
        foreach (GunneryCandidates.Candidate c in _candidates)
        {
            if (c.IsPlayer || HitPoints(c) == 0 || c.Position.Y < 300 * 256
                || (TargetName is { } name && !string.Equals(PrototypeName(c), name, StringComparison.OrdinalIgnoreCase))
                || Module.World.HitMesh(c.ClassRef, Module.HitModel) is null)
            {
                continue;
            }

            double distance = (Feet(c.Position) - player).Length;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = c.ObjectRef;
            }
        }

        return best;
    }

    /// <summary>Keeps <see cref="Target"/> valid: re-picks when it is dead, gone or out of the class.</summary>
    public bool EnsureTarget()
    {
        if (Target != 0 && TryCandidate(Target, out GunneryCandidates.Candidate c) && HitPoints(c) > 0)
        {
            return true;
        }

        Target = PickTarget();
        TargetSince = Now;
        return Target != 0;
    }

    public string? PlayerBatteryName()
    {
        foreach (BatteryEntry entry in Module.Batteries)
        {
            if (entry.IsPlayer && !entry.Synthetic)
            {
                return $"{entry.Battery.Spec.Aircraft} slot {entry.Slot}: {entry.Battery.Spec.Count} x {entry.Battery.Spec.Gun.Name}";
            }
        }

        return null;
    }

    public static Vec3D Feet(CombatPosition p) => new(p.X / 256.0, p.Y / 256.0, p.Z / 256.0);
}

/// <summary>The <c>fly</c> mode's fire control for the pursuit pilot.</summary>
internal sealed class GunnerAim(GunnerContext context)
{
    private readonly GunnerContext _context = context;

    public GunnerAimCommand? Command(MissionSession mission)
    {
        if (!_context.EnsureTarget()
            || !_context.TryMotion(_context.Target, out Vec3D target, out Vec3D targetVelocity, out Vec3D targetAcceleration)
            || !_context.TryMotion(_context.Player, out Vec3D me, out Vec3D myVelocity, out _)
            || !_context.TryCandidate(_context.Target, out GunneryCandidates.Candidate victim)
            || PlayerGun() is not { } gun)
        {
            return null;
        }

        double life = gun.Life;
        LeadSolution solution = LeadSolver.Solve(me, myVelocity, target, targetVelocity, targetAcceleration, gun.Spec, life);
        double range = (target - me).Length;
        Vec3D aimAt = me + (solution.Direction * Math.Max(range, 1.0));
        CombatObjectView self = new CombatObjectView(_context.Arena, _context.Player);
        Vec3D nose = GunneryModule.DirectionOf(self.Heading, self.Elevation);
        (double miss, _, bool reaches) = LeadSolver.Miss(me, myVelocity, nose, target, targetVelocity, targetAcceleration, gun.Spec, life);
        bool fire = reaches && range <= _context.LimitFeet && miss <= _context.SilhouetteRadius(victim.ClassRef);
        _ = mission;
        double offNose = Math.Acos(Math.Clamp(nose.Dot(solution.Direction), -1.0, 1.0)) * 180.0 / Math.PI;
        Frames++;
        Ranges.Add(range);
        ElevationErrors.Add(Math.Abs((Math.Asin(Math.Clamp(solution.Direction.Y, -1.0, 1.0)) - Math.Asin(Math.Clamp(nose.Y, -1.0, 1.0))) * 180.0 / Math.PI));
        if (range <= _context.LimitFeet)
        {
            InRangeFrames++;
            OffNoseInRange.Add(offNose);
            MissInRange.Add(miss);
        }

        if (fire)
        {
            FireFrames++;
        }

        double elevationError = (Math.Asin(Math.Clamp(solution.Direction.Y, -1.0, 1.0)) - Math.Asin(Math.Clamp(nose.Y, -1.0, 1.0))) * 180.0 / Math.PI;
        BodyFrame frame = BodyPose.FromBam(
            Vec3D.Zero, unchecked((ushort)self.Heading), unchecked((ushort)self.Elevation), _context.Arena.Word((ushort)(_context.Player + 0x16))).Frame;
        return new GunnerAimCommand(
            new CombatPosition((int)Math.Round(aimAt.X * 256.0), (int)Math.Round(aimAt.Y * 256.0), (int)Math.Round(aimAt.Z * 256.0)),
            range,
            fire,
            elevationError,
            frame.ToLocal(solution.Direction));
    }

    public long Frames { get; private set; }

    public long InRangeFrames { get; private set; }

    public long FireFrames { get; private set; }

    public List<double> OffNoseInRange { get; } = [];

    public List<double> MissInRange { get; } = [];

    public List<double> Ranges { get; } = [];

    public List<double> ElevationErrors { get; } = [];

    public Dictionary<string, object?> Summary()
    {
        static double? Median(List<double> values) =>
            values.Count == 0 ? null : Math.Round(values.OrderBy(x => x).ElementAt(values.Count / 2), 2);
        return new Dictionary<string, object?>
        {
            ["commandFrames"] = Frames,
            ["inRangeFrames"] = InRangeFrames,
            ["fireFrames"] = FireFrames,
            ["medianOffNoseDegreesInRange"] = Median(OffNoseInRange),
            ["medianNoseMissFeetInRange"] = Median(MissInRange),
            ["minRangeFeet"] = Ranges.Count == 0 ? null : Math.Round(Ranges.Min(), 0),
            ["medianRangeFeet"] = Median(Ranges),
            ["medianElevationErrorDegrees"] = Median(ElevationErrors),
        };
    }

    private (GunSpec Spec, double Life)? PlayerGun()
    {
        foreach (BatteryEntry entry in _context.Module.Batteries)
        {
            if (entry.IsPlayer && !entry.Synthetic && entry.Battery.TotalRounds > 0)
            {
                // The weapon class is learned from the first trigger token; before it, a 2-s life (longer than any shot).
                ushort weaponClass = entry.Battery.WeaponClassRef;
                double life = weaponClass == 0
                    ? 2.0
                    : Math.Max(1, (int)_context.Mission.Combat.StaticData.Byte(weaponClass + 0x1F)) * GunneryRounds.TicksPerMasterFrame / TickClock.TicksPerSecond;
                return (entry.Battery.Spec.Gun, life);
            }
        }

        return null;
    }
}

/// <summary>
/// The fixed-geometry GUN MOUNT: an <see cref="IGunneryInstrument"/> that fires a real battery's cadence along the
/// lead solution from a point at a known angle off the target's tail, as the player.
/// </summary>
internal sealed class GunnerMount : IGunneryInstrument
{
    private readonly GunnerContext _context;
    private readonly string _mode;
    private readonly double _range;
    private readonly double _periodTicks;
    private readonly GunneryRandom _random = new GunneryRandom(0x0063_3C00_0000_0001UL);
    private Vec3D _mountAt;
    private Vec3D _mountVelocity;
    private double _placedTick = double.NegativeInfinity;
    private ushort _placedOn;
    private double _nextBirth = double.NegativeInfinity;
    private long _roundSerial;

    private readonly double _aimErrorRad;

    public GunnerMount(GunnerContext context, string mode, double range, double period, string? gunAircraft, double aimErrorMrad = 0.0)
    {
        _aimErrorRad = Math.Max(0.0, aimErrorMrad) / 1000.0;
        _context = context;
        _mode = mode;
        _range = Math.Max(50.0, range);
        _periodTicks = Math.Max(0.1, period) * TickClock.TicksPerSecond;
        (Spec, WeaponClassRef, Error) = Resolve(context, gunAircraft);
        if (Spec is { } spec)
        {
            ShooterName = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.Aircraft} slot {spec.Slot}: {spec.Count} x {spec.Gun.Name} ({spec.RoundsPerSecond:F1} rds/s, magazine {spec.TotalRounds})");
            RoundsPerSecond = spec.RoundsPerSecond;
            RollsPerBurst = ReinforcementOdds.RollsPerOriginalBurst(spec.RoundsPerSecond, TickClock.TicksPerSecond);
        }
    }

    public BatterySpec? Spec { get; }

    public ushort WeaponClassRef { get; }

    public string? Error { get; }

    public string? ShooterName { get; }

    public double RoundsPerSecond { get; }

    public double RollsPerBurst { get; }

    /// <summary>Rounds fired, and how many re-placements.</summary>
    public long RoundsFired { get; private set; }

    public long Placements { get; private set; }

    /// <summary>Steps on which a solution was computed, and on which it was fired (miss inside the silhouette, in range).</summary>
    public long Solutions { get; private set; }

    public long FiringSolutions { get; private set; }

    /// <summary>The mean residual miss of the fired solutions, feet, and the mean time of flight, seconds.</summary>
    public double ResidualMissSum { get; private set; }

    public double TimeOfFlightSum { get; private set; }

    private static (BatterySpec? Spec, ushort WeaponClass, string? Error) Resolve(GunnerContext context, string? gunAircraft)
    {
        if (gunAircraft is null)
        {
            foreach (BatteryEntry entry in context.Module.Batteries)
            {
                if (entry.IsPlayer && !entry.Synthetic)
                {
                    return (entry.Battery.Spec, entry.Battery.WeaponClassRef, null);
                }
            }

            return (null, 0, "--gunner: the player has no gun battery in the table; name one with --gunner-gun.");
        }

        // A named aircraft ("FW-190A", or "FW-190A:1" for slot 1): its prototype (for the weapon class: damage, rounds per
        // burst, lifetime) and that slot's battery (default the first gun slot the table knows).
        ICombatStaticData statics = context.Mission.Combat.StaticData;
        string wanted = gunAircraft;
        int? onlySlot = null;
        if (gunAircraft.LastIndexOf(':') is int colon and > 0
            && int.TryParse(gunAircraft.AsSpan(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int named))
        {
            wanted = gunAircraft[..colon];
            onlySlot = named;
        }

        foreach ((ushort prototype, string name) in context.Module.World.PrototypeNames)
        {
            if (!string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            for (int slot = 0; slot < 4; slot++)
            {
                if (onlySlot is int only && slot != only)
                {
                    continue;
                }

                ushort weaponClass = statics.Word(prototype + 0x0E + (2 * slot));
                if (weaponClass != 0 && GunneryAcquisitionGate.IsGunClass(statics, weaponClass)
                    && context.Module.World.Table.Battery(name, slot) is { } spec)
                {
                    return (spec, weaponClass, null);
                }
            }
        }

        return (null, 0, $"--gunner-gun: no gun battery for '{gunAircraft}' in this mission's prototypes.");
    }

    public void Bear(MissionSession mission, GunneryModule module, double prevTick, long nowTick, List<InstrumentRound> rounds)
    {
        if (Spec is not { } spec)
        {
            return;
        }

        // The context observed the candidates at the END of the previous step = this step's start; this step's own
        // positions are the module's (read again here, so the solution uses where the target is now).
        GunnerContext c = _context;
        if (!c.EnsureTarget()
            || !c.TryMotion(c.Target, out Vec3D startAt, out Vec3D velocity, out Vec3D acceleration)
            || velocity == Vec3D.Zero
            || !c.TryCandidate(c.Target, out GunneryCandidates.Candidate victim))
        {
            _nextBirth = nowTick;
            return;
        }

        double dtTicks = nowTick - prevTick;
        if (_placedOn != c.Target || nowTick - _placedTick >= _periodTicks)
        {
            Place(startAt, velocity, prevTick);
            _placedOn = c.Target;
        }

        // The middle of the step: where the mount and the target are, and the solution for a round born then.
        double midTick = prevTick + (dtTicks / 2.0);
        double midSeconds = (midTick - prevTick) / TickClock.TicksPerSecond;
        Vec3D targetMid = startAt + (velocity * midSeconds) + (acceleration * (0.5 * midSeconds * midSeconds));
        Vec3D mountMid = MountAt(midTick);
        double life = Math.Max(1, (int)mission.Combat.StaticData.Byte(WeaponClassRef + 0x1F)) * GunneryRounds.TicksPerMasterFrame / TickClock.TicksPerSecond;
        LeadSolution solution = LeadSolver.Solve(mountMid, _mountVelocity, targetMid, velocity, acceleration, spec.Gun, life);
        Solutions++;
        double range = (targetMid - mountMid).Length;
        bool fire = solution.Reaches && range <= c.LimitFeet && solution.MissFeet <= c.SilhouetteRadius(victim.ClassRef);
        if (!fire)
        {
            _nextBirth = nowTick;
            return;
        }

        FiringSolutions++;
        ResidualMissSum += solution.MissFeet;
        TimeOfFlightSum += solution.TimeOfFlight;
        double period = TickClock.TicksPerSecond / spec.RoundsPerSecond;
        if (_nextBirth < prevTick)
        {
            _nextBirth = prevTick + (period / 2.0);
        }

        double sigma = spec.Gun.DispersionSigmaRad;   // the gun's own dispersion; the aim error (default 0) in quadrature
        if (_aimErrorRad > 0.0)
        {
            sigma = Math.Sqrt((sigma * sigma) + (_aimErrorRad * _aimErrorRad));
        }

        Vec3D aim = solution.Direction;
        Vec3D side = aim.Cross(new Vec3D(0, 1, 0));
        side = side.LengthSquared < 1e-12 ? new Vec3D(1, 0, 0) : side / side.Length;
        Vec3D up = side.Cross(aim);
        while (_nextBirth <= nowTick)
        {
            double ea = _random.NextGaussian() * sigma;
            double eb = _random.NextGaussian() * sigma;
            Vec3D direction = aim + (side * ea) + (up * eb);
            direction /= direction.Length;
            rounds.Add(new InstrumentRound(
                c.Player, WeaponClassRef, MountAt(_nextBirth), (direction * spec.Gun.MuzzleVelocityFps) + _mountVelocity,
                _nextBirth, spec.Gun.SeaLevelDragPerFoot, _roundSerial++ % 5 == 0, RollsPerBurst));
            RoundsFired++;
            _nextBirth += period;
        }
    }

    private void Place(Vec3D target, Vec3D velocity, double tick)
    {
        Vec3D forward = velocity / velocity.Length;
        Vec3D worldUp = new Vec3D(0, 1, 0);
        Vec3D up = worldUp - (forward * worldUp.Dot(forward));
        up = up.LengthSquared < 1e-9 ? new Vec3D(1, 0, 0) : up / up.Length;
        Vec3D side = up.Cross(forward);
        double angle = GunnerCensus.AngleOffTail(_mode) * Math.PI / 180.0;
        Vec3D across = _mode == "high" ? up : side;
        Vec3D offset = (forward * -Math.Cos(angle)) + (across * Math.Sin(angle));
        _mountAt = target + (offset * _range);
        _mountVelocity = velocity;
        _placedTick = tick;
        Placements++;
    }

    private Vec3D MountAt(double tick) => _mountAt + (_mountVelocity * ((tick - _placedTick) / TickClock.TicksPerSecond));
}

/// <summary>The gunner's own hits, kills and rounds, per victim and in total (fly and mount modes).</summary>
internal sealed class GunnerTracker(GunnerContext context)
{
    private readonly GunnerContext _context = context;
    private long _hitsSeen;
    private long _playerRoundsBefore = -1;
    private readonly Dictionary<ushort, VictimTally> _victims = [];
    private readonly long[] _bySubsystem = new long[HitRegionTable.SubsystemCount];
    private readonly long[] _entryBySubsystem = new long[HitRegionTable.SubsystemCount];

    public long Rounds { get; private set; }

    public long Hits { get; private set; }

    public long HitsOnTarget { get; private set; }

    public long Grazes { get; private set; }

    public long Deeper { get; private set; }

    public long PointsPaid { get; private set; }

    public long Kills { get; private set; }

    public long KillsByBullet { get; private set; }

    public long KillsOther { get; private set; }

    public double PathFeet { get; private set; }

    public long PathCrossings { get; private set; }

    private sealed class VictimTally
    {
        public string Name = string.Empty;
        public int StartHp;
        public int LastHp;
        public long Hits;
        public long Paid;
        public bool Killed;
        public string KilledBy = string.Empty;
    }

    public void AfterStep()
    {
        GunneryModule module = _context.Module;
        ushort player = _context.Player;

        // Rounds: the mount's own count, else the player's real magazines.
        long playerRounds = 0;
        foreach (BatteryEntry entry in module.Batteries)
        {
            if (entry.IsPlayer && !entry.Synthetic)
            {
                playerRounds += entry.Battery.TotalRounds;
            }
        }

        if (module.Instrument is GunnerMount mount)
        {
            Rounds = mount.RoundsFired;
        }
        else
        {
            if (_playerRoundsBefore >= 0 && playerRounds < _playerRoundsBefore)
            {
                Rounds += _playerRoundsBefore - playerRounds;
            }

            _playerRoundsBefore = playerRounds;
        }

        // The hit records appended this step: the module's hit count grew by exactly that many.
        long newHits = module.Census.Hits - _hitsSeen;
        _hitsSeen = module.Census.Hits;
        IReadOnlyList<GunneryHitRecord> records = module.HitRecords;
        for (long i = Math.Max(0, records.Count - newHits); i < records.Count; i++)
        {
            GunneryHitRecord r = records[(int)i];
            if (r.Owner != player || r.Victim == player)
            {
                continue;
            }

            Hits++;
            PointsPaid += r.Paid;
            if (_context.TargetName is null
                || (_context.TryCandidate(r.Victim, out GunneryCandidates.Candidate struck)
                    && string.Equals(_context.PrototypeName(struck), _context.TargetName, StringComparison.OrdinalIgnoreCase)))
            {
                HitsOnTarget++;
            }

            if (r.Grazed)
            {
                Grazes++;
            }
            else
            {
                PathCrossings++;
                PathFeet += r.PathLengthFeet;
            }

            _bySubsystem[(int)r.Subsystem]++;
            _entryBySubsystem[(int)r.EntrySubsystem]++;
            if (r.Subsystem != r.EntrySubsystem)
            {
                Deeper++;
            }

            VictimTally tally = Tally(r.Victim);
            tally.Hits++;
            tally.Paid += r.Paid;
            if (r.Kill && !tally.Killed)
            {
                tally.Killed = true;
                tally.KilledBy = "bullet";
                Kills++;
                KillsByBullet++;
            }
        }

        // A victim we hit whose hit points reached 0 without a killing bullet (a burn, another shooter): a kill too.
        foreach ((ushort obj, VictimTally tally) in _victims)
        {
            if (tally.Killed)
            {
                continue;
            }

            int hp = _context.TryCandidate(obj, out GunneryCandidates.Candidate c) ? _context.HitPoints(c) : 0;
            tally.LastHp = hp;
            if (hp == 0)
            {
                tally.Killed = true;
                tally.KilledBy = "other";
                Kills++;
                KillsOther++;
            }
        }
    }

    private VictimTally Tally(ushort victim)
    {
        if (!_victims.TryGetValue(victim, out VictimTally? tally))
        {
            bool known = _context.TryCandidate(victim, out GunneryCandidates.Candidate c);
            int hp = known ? _context.HitPoints(c) : 0;
            tally = new VictimTally
            {
                Name = known ? _context.PrototypeName(c) ?? "?" : "?",
                StartHp = known ? _context.Mission.Combat.StaticData.Byte(_context.Arena.Word(c.EngagementBlockRef) + 0x09) : 0,   // the prototype's initial HP
                LastHp = hp,
            };
            _victims[victim] = tally;
        }

        return tally;
    }

    public Dictionary<string, object?> Summary(GunnerMount? mount, double seconds)
    {
        double rate = mount?.RoundsPerSecond ?? 0.0;
        string[] names = Enum.GetNames<HitSubsystem>();
        Dictionary<string, long> by = [];
        Dictionary<string, long> entry = [];
        for (int i = 0; i < HitRegionTable.SubsystemCount; i++)
        {
            by[names[i]] = _bySubsystem[i];
            entry[names[i]] = _entryBySubsystem[i];
        }

        string? target = _context.TargetName;
        long killsOfClass = _victims.Values.Count(v => v.Killed && (target is null || string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase)));
        long paidOnClass = _victims.Values.Where(v => target is null || string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase)).Sum(v => v.Paid);
        return new Dictionary<string, object?>
        {
            ["rounds"] = Rounds,
            ["hits"] = Hits,
            ["hitsOnTargetClass"] = HitsOnTarget,
            ["hitFraction"] = Rounds > 0 ? Math.Round(Hits / (double)Rounds, 5) : null,
            ["pointsPaid"] = PointsPaid,
            ["pointsPerScoringRound"] = Hits > 0 ? Math.Round(PointsPaid / (double)Hits, 4) : null,
            ["kills"] = Kills,
            ["killsOfTargetClass"] = killsOfClass,
            ["killsByBullet"] = KillsByBullet,
            ["killsOther"] = KillsOther,
            ["roundsPerKill"] = Kills > 0 ? Math.Round(Rounds / (double)Kills, 1) : null,
            ["triggerSecondsPerKill"] = Kills > 0 && rate > 0 ? Math.Round(Rounds / rate / Kills, 2) : null,
            ["pointsOnTargetClass"] = paidOnClass,
            ["grazes"] = Grazes,
            ["deeper"] = Deeper,
            ["deeperShareOfCrossings"] = Hits - Grazes > 0 ? Math.Round(Deeper / (double)(Hits - Grazes), 4) : null,
            ["meanPathFeet"] = PathCrossings > 0 ? Math.Round(PathFeet / PathCrossings, 2) : null,
            ["bySubsystem"] = by,
            ["entryBySubsystem"] = entry,
            ["roundsPerSecond"] = rate,
            ["magazine"] = mount?.Spec?.TotalRounds,
            ["placements"] = mount?.Placements,
            ["solutions"] = mount?.Solutions,
            ["firingSolutions"] = mount?.FiringSolutions,
            ["meanResidualMissFeet"] = mount is { FiringSolutions: > 0 } m ? Math.Round(m.ResidualMissSum / m.FiringSolutions, 3) : null,
            ["meanTimeOfFlight"] = mount is { FiringSolutions: > 0 } n ? Math.Round(n.TimeOfFlightSum / n.FiringSolutions, 4) : null,
            ["victims"] = _victims.Select(v => new Dictionary<string, object?>
            {
                ["object"] = v.Key.ToString("X4", CultureInfo.InvariantCulture),
                ["name"] = v.Value.Name,
                ["startHp"] = v.Value.StartHp,
                ["hp"] = v.Value.LastHp,
                ["hits"] = v.Value.Hits,
                ["paid"] = v.Value.Paid,
                ["killed"] = v.Value.Killed,
                ["killedBy"] = v.Value.KilledBy,
            }).ToList(),
            ["seconds"] = Math.Round(seconds, 2),
        };
    }
}

/// <summary>
/// The AI-on-player census (<c>observe</c>): every AI round's closest approach to the player over its whole flight
/// (<see cref="IGunneryBulletObserver"/>), the hits on the player and the points they paid.
/// </summary>
internal sealed class AiFireObserver(GunnerContext context, double reachFeet) : IGunneryBulletObserver
{
    private readonly GunnerContext _context = context;
    private readonly double _reach = Math.Max(1.0, reachFeet);
    private readonly Dictionary<int, (double Min, long FirstTick, double Along, double Across)> _live = [];
    private readonly List<double> _along = [];
    private readonly List<double> _across = [];
    private Vec3D _playerHeading = new Vec3D(0, 0, 1);
    private readonly HashSet<long> _engagedSeconds = [];
    private readonly List<double> _atPlayerMisses = [];
    private Vec3D _playerStart;
    private Vec3D _playerEnd;
    private bool _havePlayer;
    private long _hitsSeen;

    public long AiRoundsEnded { get; private set; }

    public long RoundsAtPlayer { get; private set; }

    public long HitsOnPlayer { get; private set; }

    public long PointsTaken { get; private set; }

    /// <summary>Hits by an AI round on a non-player object (the AI-vs-AI census).</summary>
    public long AiOnAiHits { get; private set; }

    /// <summary>Points those hits paid.</summary>
    public long AiOnAiPoints { get; private set; }

    /// <summary>Killing bullets among them.</summary>
    public long AiOnAiKills { get; private set; }

    public void Flew(Bullet bullet, Vec3D from, Vec3D to, ushort victim, bool ended)
    {
        ushort player = _context.Player;
        if (bullet.Owner == player || !_havePlayer)
        {
            return;
        }

        // The relative path over the step (the player moves too): its closest point to the player.
        Vec3D r0 = from - _playerStart;
        Vec3D r1 = to - _playerEnd;
        Vec3D d = r1 - r0;
        double len2 = d.LengthSquared;
        double u = len2 > 0.0 ? Math.Clamp(-r0.Dot(d) / len2, 0.0, 1.0) : 0.0;
        Vec3D closest = r0 + (d * u);
        double distance = victim == player ? 0.0 : closest.Length;
        (double Min, long FirstTick, double Along, double Across) state = _live.TryGetValue(bullet.Id, out (double Min, long FirstTick, double Along, double Across) s)
            ? s
            : (double.MaxValue, _context.Now, 0.0, 0.0);
        if (distance < state.Min)
        {
            // The miss at closest approach split along the player's flight path (+ = ahead of the player, − = behind:
            // too little lead) and across it.
            state.Min = distance;
            state.Along = closest.Dot(_playerHeading);
            state.Across = (closest - (_playerHeading * state.Along)).Length;
        }

        if (!ended)
        {
            _live[bullet.Id] = state;
            return;
        }

        _live.Remove(bullet.Id);
        AiRoundsEnded++;
        if (state.Min <= _reach)
        {
            RoundsAtPlayer++;
            _atPlayerMisses.Add(state.Min);
            _along.Add(state.Along);
            _across.Add(state.Across);
            _engagedSeconds.Add((long)Math.Floor(state.FirstTick / TickClock.TicksPerSecond));
        }
    }

    /// <summary>After each step: the player's segment for the next step's bullets, and this step's hits on the player.</summary>
    public void AfterStep()
    {
        // The NEXT step's bullets fly from this step's end; the player's own motion over it is extrapolated from its
        // velocity (the step's real end is not known until the step has run).
        if (_context.TryMotion(_context.Player, out Vec3D at, out Vec3D velocity, out _))
        {
            _playerStart = at;
            _playerEnd = at + (velocity * _context.LastStepSeconds);
            _havePlayer = true;
            if (velocity.Length > 1.0)
            {
                _playerHeading = velocity / velocity.Length;
            }
        }

        GunneryModule module = _context.Module;
        long newHits = module.Census.Hits - _hitsSeen;
        _hitsSeen = module.Census.Hits;
        IReadOnlyList<GunneryHitRecord> records = module.HitRecords;
        for (long i = Math.Max(0, records.Count - newHits); i < records.Count; i++)
        {
            GunneryHitRecord r = records[(int)i];
            if (r.Victim == _context.Player && r.Owner != _context.Player)
            {
                HitsOnPlayer++;
                PointsTaken += r.Paid;
            }
            else if (r.Victim != _context.Player && r.Owner != _context.Player)
            {
                AiOnAiHits++;
                AiOnAiPoints += r.Paid;
                AiOnAiKills += r.Kill ? 1 : 0;
            }
        }
    }

    public Dictionary<string, object?> Summary(double seconds)
    {
        double engagedMinutes = _engagedSeconds.Count / 60.0;
        List<double> sorted = [.. _atPlayerMisses.OrderBy(x => x)];
        double radius = _context.TryCandidate(_context.Player, out GunneryCandidates.Candidate me) ? _context.SilhouetteRadius(me.ClassRef) : 0.0;
        double Quantile(double q) => sorted.Count == 0 ? double.NaN : sorted[(int)Math.Min(sorted.Count - 1, Math.Floor(q * sorted.Count))];
        return new Dictionary<string, object?>
        {
            ["aiRoundsEnded"] = AiRoundsEnded,
            ["roundsAtPlayer"] = RoundsAtPlayer,
            ["reachFeet"] = _reach,
            ["hitsOnPlayer"] = HitsOnPlayer,
            ["hitFraction"] = RoundsAtPlayer > 0 ? Math.Round(HitsOnPlayer / (double)RoundsAtPlayer, 5) : null,
            ["pointsTaken"] = PointsTaken,
            ["engagementMinutes"] = Math.Round(engagedMinutes, 3),
            ["pointsPerEngagementMinute"] = engagedMinutes > 0 ? Math.Round(PointsTaken / engagedMinutes, 2) : null,
            ["hitsPerEngagementMinute"] = engagedMinutes > 0 ? Math.Round(HitsOnPlayer / engagedMinutes, 2) : null,
            ["missMedianFeet"] = sorted.Count == 0 ? null : Math.Round(Quantile(0.5), 1),
            ["missP10Feet"] = sorted.Count == 0 ? null : Math.Round(Quantile(0.1), 1),
            ["missP90Feet"] = sorted.Count == 0 ? null : Math.Round(Quantile(0.9), 1),
            ["missAlongMedianFeet"] = _along.Count == 0 ? null : Math.Round(_along.OrderBy(x => x).ElementAt(_along.Count / 2), 1),
            ["missAlongMeanFeet"] = _along.Count == 0 ? null : Math.Round(_along.Average(), 1),
            ["missAcrossMedianFeet"] = _across.Count == 0 ? null : Math.Round(_across.OrderBy(x => x).ElementAt(_across.Count / 2), 1),
            ["shareBehind"] = _along.Count == 0 ? null : Math.Round(_along.Count(x => x < 0) / (double)_along.Count, 4),
            ["playerSilhouetteRadiusFeet"] = Math.Round(radius, 2),
            ["shareWithinSilhouette"] = sorted.Count == 0 ? null : Math.Round(sorted.Count(x => x <= radius) / (double)sorted.Count, 4),
            ["aiOnAiHits"] = AiOnAiHits,
            ["aiOnAiPoints"] = AiOnAiPoints,
            ["aiOnAiKills"] = AiOnAiKills,
            ["seconds"] = Math.Round(seconds, 2),
        };
    }
}
