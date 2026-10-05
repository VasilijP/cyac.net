using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Sim;
using CYAC.Port.Core.Sim.Flight.Float;
using CYAC.Port.Core.Sim.Gunnery;
using CYAC.Port.Host.Configuration;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// The host's glue between a run's options and the session flight recorder / replay: where
/// recordings go, what a recording's session block says, and how a replay rebuilds the options its
/// sortie is reopened from.
/// </summary>
public static class SessionLogs
{
    /// <summary>
    /// The command-line options that change the SIMULATION; a <c>--replay-log</c> run ignores every one of
    /// them (the log's header wins) and lists the ones it was given.
    /// </summary>
    public static readonly IReadOnlyList<string> SimulationOptions =
    [
        "mission", "custom", "test-flight", "site", "difficulty", "physics", "gunnery", "bullet-radius",
        "bullet-power", "armour-kappa", "gunnery-regions", "ai-ammo-factor", "model-scale", "prop-toughness", "collision", "collision-scenery", "collision-ai-ai", "ai-aim", "ai-aim-scale-exponent", "ai-aim-sigma", "ai-aim-sigma-easy", "ai-aim-sigma-normal", "ai-aim-sigma-hard", "ai-aim-sigma-expert",
        "ai-lead-fraction", "ai-lead-fraction-easy", "ai-lead-fraction-normal", "ai-lead-fraction-hard", "ai-lead-fraction-expert", "pursue", "script",
        "fate", "fate-hold", "ai-sleep-cap", "ai-admitter-cold-start", "ai-dt-carry", "foe-hp", "player-death-at",
        "debrief-at", "mission-kills", "eject-at", "target-cycle", "respawn", "stick-latch",
        "seed-trace", "seed-step", "replay", "cold-start",
    ];

    /// <summary>The recordings folder: <c>--record-dir</c>, else <c>&lt;home&gt;/recordings</c> (home = the data tree's parent when no home was resolved).</summary>
    /// <param name="options">The run's options.</param>
    /// <param name="tree">The data tree.</param>
    public static string RecordingDirectory(FlyOptions options, DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        if (!string.IsNullOrWhiteSpace(options.RecordDirectory))
        {
            return Path.GetFullPath(options.RecordDirectory);
        }

        return Path.Combine(HomeDirectory(tree), "recordings");
    }

    /// <summary>The home folder: the resolved one, else the data tree's parent (what <see cref="RecordingDirectory"/>
    /// uses).</summary>
    /// <param name="tree">The data tree.</param>
    public static string HomeDirectory(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return Settings.AtomicJson.HomeDirectory is { Length: > 0 } resolved
            ? resolved
            : Directory.GetParent(Path.GetFullPath(tree.Root))?.FullName ?? Path.GetFullPath(tree.Root);
    }

    /// <summary>
    /// The data tree's identity: SHA-256 over the transform tool's version, the distribution id and every
    /// INPUT file's name and SHA-256, sorted — the tree is a pure function of those, and unlike the
    /// manifest's bytes it does not change when the same tree is rebuilt (<c>generated_utc</c>).
    /// </summary>
    /// <param name="tree">The data tree.</param>
    public static string DataIdentity(DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        StringBuilder text = new StringBuilder();
        text.Append("tool ").Append(tree.Info.ToolVersion).Append('\n');
        text.Append("distribution ").Append(tree.Info.DistributionId ?? "(none)").Append('\n');
        foreach (string line in (tree.Info.Manifest.Inputs ?? [])
                     .Select(i => $"{i.Name} {i.Sha256}")
                     .Order(StringComparer.Ordinal))
        {
            text.Append(line).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }

    /// <summary>The port build's version string.</summary>
    public static string PortVersion() =>
        typeof(SessionLogs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SessionLogs).Assembly.GetName().Version?.ToString()
        ?? "(unknown)";

    /// <summary>The session block of a new recording: which sortie, and the provenance.</summary>
    /// <param name="session">The sortie, as <c>Program.OpenSession</c> built it.</param>
    /// <param name="options">The options it was built from.</param>
    /// <param name="tree">The data tree.</param>
    public static InputLogSession Identity(FlightSession session, FlyOptions options, DataTree tree)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        string kind = options.Custom is not null ? "custom" : options.Mission is not null ? "mission" : "test-flight";
        return new InputLogSession
        {
            Kind = kind,
            MissionSlot = kind == "mission" ? Program.ResolveMission(tree, options.Mission!) : null,
            MissionAsset = session.Mission?.Combat.Mission.AssetName,
            Site = options.Site,
            Difficulty = Math.Clamp(options.Difficulty, 0, 3),
            Aircraft = session.AircraftBasename,
            CustomSpec = options.Custom,
            PortVersion = PortVersion(),
            DataIdentity = DataIdentity(tree),
            DataDistribution = tree.Info.DistributionId,
            HostPlatform = SessionReplayer.CurrentPlatform,
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,

            // PRECISE GUNNERY — the law (and knobs) the sortie opens in; null for classic, so a classic log's header
            // is what it always was.
            Gunnery = session.Mission?.GunneryMode == GunneryMode.Precise ? "precise" : null,
            // The knobs are written on EVERY new mission log: a classic opening that switches to precise live flies
            // the session's knobs, which were never recorded unless changed — a replay then read
            // GunneryKnobs.Default, i.e. whatever the current default is.  A log without them reads
            // GunneryKnobs.Unrecorded, the frozen values every such log flew.
            BulletRadiusMilliFeet = session.Mission?.GunneryKnobs.BulletRadiusMilliFeet,
            BulletPowerPermille = session.Mission?.GunneryKnobs.BulletPowerPermille,
            ArmourKappaMilli = session.Mission?.GunneryKnobs.ArmourKappaMilli,
            GunneryRegions = session.Mission?.GunneryMode == GunneryMode.Precise ? [.. session.Mission.GunneryRegionKnobs.Values] : null,

            // The hit-model law and the AI ammunition factor, on EVERY new log (a classic opening can switch to
            // precise live, and then flies these); absent = an older log, replayed under its own law.
            HitModel = session.Mission is { } m ? HitModelWord(m.GunneryHitModel) : null,
            AiAmmoFactorPermille = session.Mission?.AiAmmoFactorPermille,

            // The model scale the sortie opens at, on EVERY new mission log — the opening default moved from 4.0 to
            // 2.5 × real, so "absent" must never again stand for "the default"; absent = 1000 ‰, the shipped size
            // every such log flew.
            ModelScalePermille = session.Mission?.ModelScalePermille,

            // The prop-era toughness, on EVERY new mission log; absent = 1000 ‰ (no toughness: every older log).
            PropToughnessPermille = session.Mission?.PropToughnessPermille,

            // The collision law and the scenery knob, on EVERY new mission log (a classic opening can switch to
            // precise live, and then flies them); absent = an older log, replayed under the original's law.
            Collision = session.Mission is { } collided ? Core.Sim.Gunnery.CollisionLaws.Word(collided.CollisionLaw) : null,
            CollisionScenery = session.Mission?.SceneryCollisions,

            // The AI ↔ AI knob, on EVERY new mission log; absent = on (the law of every older log).
            CollisionAiAi = session.Mission?.AiAiCollisions,

            // The AI-aim law and its exponent, on EVERY new mission log; absent = an older log (unscaled).
            AiAim = session.Mission is { } aimed ? Core.Sim.Gunnery.AiAimLaws.Word(aimed.AiAimLaw) : null,
            AiAimScaleExponentPermille = session.Mission?.AiAimScaleExponentPermille,

            // The AI difficulty tables (σ_AI, λ), on EVERY new mission log; absent = the older law (4/3/2/1 mrad, λ 1).
            AiAimSigmaMilliMrad = session.Mission?.GunneryKnobs.AiAimSigmaMilliMrad.ToArray(),
            AiLeadFractionMilli = session.Mission?.GunneryKnobs.AiLeadFractionMilli.ToArray(),

            // The model-scale pivot law, on EVERY new mission log (the scale can change live); absent = an older
            // log, replayed under the body pivot.
            ModelScaleLaw = session.Mission is { } scaled ? Core.Model.World.ModelScale.LawWord(scaled.ModelScaleLaw) : null,
        };
    }

    /// <summary>
    /// Rebuilds <paramref name="options"/> from a session log's header, so <c>Program.OpenSession</c>
    /// reopens exactly the recorded sortie.  Every simulation option the command line named is
    /// overridden — the header wins.
    /// </summary>
    /// <param name="options">The run's options (mutated).</param>
    /// <param name="log">The log.</param>
    /// <param name="named">The long option names on the command line.</param>
    /// <returns>The simulation options the command line named, which the replay ignores.</returns>
    /// <exception cref="InvalidDataException">The log is not a session recording.</exception>
    public static IReadOnlyList<string> ApplyReplay(FlyOptions options, InputLog log, IReadOnlyCollection<string> named)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(named);
        InputLogSession s = log.Header.Session
                            ?? throw new InvalidDataException(
                                "this input log carries no session block - it is not a port session recording "
                                    + "(an emulator import replays through the determinism tests, not --replay-log).");

        options.Mission = s.Kind == "mission"
            ? (s.MissionSlot ?? throw new InvalidDataException("the session block names no mission slot."))
                .ToString(CultureInfo.InvariantCulture)
            : null;
        options.Custom = s.Kind == "custom" ? s.CustomSpec : null;
        options.TestFlight = s.Kind == "test-flight" ? s.Aircraft : null;
        options.Site = s.Site;
        options.Difficulty = s.Difficulty;
        options.SeedTrace = null;
        options.Replay = false;
        options.Pursue = false;
        options.Script = null;
        options.Respawn = false;
        options.StickLatch = false;
        options.EjectAt = -1;
        options.TargetCycle = 0;
        options.Fate = s.Fate == "passive" ? "off" : "on";
        options.FateHold = s.FateHoldSeconds;
        options.AiSleepCap = s.AiSleepCapSeconds;
        options.AiAdmitterColdStart = s.AdmitterColdStart ? "on" : "off";
        options.AiDtCarry = s.AiDtCarry ? "on" : "off";   // Absent in older logs = off, their law
        options.FoeHitPoints = s.FoeHitPoints;
        options.PlayerDeathAt = s.PlayerDeathAtSeconds;
        options.DebriefAt = s.DebriefAtSeconds;
        options.MissionKills = s.MissionKills;
        options.Physics = FlightRasterizer.PhysicsWord(log.Header.InitialKernel ?? ActiveKernel.Classic);

        // PRECISE GUNNERY — the law the sortie opened in; absent = classic, the law of every older log.
        options.Gunnery = string.Equals(s.Gunnery, "precise", StringComparison.Ordinal) ? "precise" : "classic";
        GunneryKnobs knobs = GunneryKnobs.Unrecorded;   // A missing knob is the frozen older value
        options.BulletRadius = (s.BulletRadiusMilliFeet ?? knobs.BulletRadiusMilliFeet) / 1000.0;
        options.BulletPower = (s.BulletPowerPermille ?? knobs.BulletPowerPermille) / 1000.0;
        options.ArmourKappa = (s.ArmourKappaMilli ?? knobs.ArmourKappaMilli) / 1000.0;

        // The hit-region knobs the sortie opened with; absent = every scale 1000 (an older log, or classic).
        options.GunneryRegionKnobsLoaded = s.GunneryRegions is { Length: GunneryRegionKnobs.ValueCount } regions
            ? GunneryRegionKnobs.FromValues(regions)
            : GunneryRegionKnobs.Default;
        // The hit-model law and the AI ammunition factor; absent = the oldest law: propellers as surfaces, factor
        // 1 with the old installation cap.
        options.ReplayGunneryLawLoaded = true;
        // Header words, newest first: "inflated-critical-path-last-exit" (exit = the last crossing on the remaining
        // segment), "inflated-critical-path", "props-excluded"; anything else (absent) = the oldest law.
        options.HitModelLoaded = string.Equals(s.HitModel, HitModelWord(HitModelLaw.InflatedCriticalPathLastExit), StringComparison.Ordinal)
            ? HitModelLaw.InflatedCriticalPathLastExit
            : string.Equals(s.HitModel, HitModelWord(HitModelLaw.InflatedCriticalPath), StringComparison.Ordinal)
            ? HitModelLaw.InflatedCriticalPath
            : string.Equals(s.HitModel, HitModelWord(HitModelLaw.PropellersExcluded), StringComparison.Ordinal)
                ? HitModelLaw.PropellersExcluded
                : HitModelLaw.PropellersAsSurfaces;
        options.AiAmmoFactorPermilleLoaded = s.AiAmmoFactorPermille;

        // The model scale; absent = the shipped size (every older log, and every default one since).
        options.ModelScalePermilleLoaded = s.ModelScalePermille ?? Core.Model.World.ModelScale.DefaultPermille;
        // The option reads in multiples of real size now (4.0 = the shipped size); the header stays ‰.
        options.ModelScale = Core.Model.World.ModelScale.TimesReal(options.ModelScalePermilleLoaded.Value);
        options.ModelScaleLawLoaded = Core.Model.World.ModelScale.LawOf(s.ModelScaleLaw);

        // The prop-era toughness; absent = 1000 ‰, the law of every older log (no toughness).
        options.PropToughnessPermilleLoaded = s.PropToughnessPermille ?? Core.Sim.Gunnery.GunneryModule.NeutralToughnessPermille;

        // The collision law; absent = the original's (every older log); the scenery knob absent = on.
        options.CollisionLawLoaded = Core.Sim.Gunnery.CollisionLaws.Of(s.Collision);
        options.CollisionSceneryLoaded = s.CollisionScenery ?? true;
        options.CollisionAiAiLoaded = s.CollisionAiAi ?? true;   // Absent = on (the older law)

        // The AI-aim law; absent = unscaled (every older log); the exponent absent = 1000 (irrelevant then).
        options.AiAimLawLoaded = Core.Sim.Gunnery.AiAimLaws.Of(s.AiAim);
        options.AiAimScaleExponentPermilleLoaded = s.AiAimScaleExponentPermille ?? Core.Sim.Gunnery.AiAimLaws.DefaultExponentPermille;

        // The AI difficulty tables; absent = the older FROZEN law (σ 4/3/2/1 mrad, λ 1000 everywhere), never the
        // current default.
        options.AiAimSigmaLoaded = DifficultyTable.FromArray(s.AiAimSigmaMilliMrad, DifficultyTable.G3eAiAimSigmaMilliMrad);
        options.AiLeadFractionLoaded = DifficultyTable.FromArray(s.AiLeadFractionMilli, DifficultyTable.G3eAiLeadFractionMilli);
        options.ReplayLogLoaded = log;
        return [.. SimulationOptions.Where(named.Contains)];
    }

    /// <summary>The header word of a hit-model law.</summary>
    /// <param name="law">The law.</param>
    public static string HitModelWord(HitModelLaw law) => law switch
    {
        HitModelLaw.InflatedCriticalPathLastExit => "inflated-critical-path-last-exit",
        HitModelLaw.InflatedCriticalPath => "inflated-critical-path",
        HitModelLaw.PropellersExcluded => "props-excluded",
        _ => "props-as-surfaces",
    };
}
