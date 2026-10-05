using System.Globalization;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.Flight;
using CYAC.Port.Core.Model.Mission;
using CYAC.Port.Core.Model.World;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Flight.Trace;
using CYAC.Port.Core.Sim.Recording;
using CYAC.Port.Host.Configuration;
using CYAC.Port.Host.FrontEnd;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// The files of one EMULATOR recording, as the leashed replay needs them: the flight trace (mandatory), its
/// session-facts sidecar, the combat trace that pins the pool, and the det sidecar.
/// </summary>
/// <param name="FlightTracePath">The <c>.ftr</c> flight trace.</param>
/// <param name="FactsPath">Its <c>.session.json</c>, or null.</param>
/// <param name="CombatTracePath">The pool-carrying <c>.ctr</c>, or null (the pool re-simulates).</param>
/// <param name="DetSidecarPath">The recording's <c>.det.json</c>, or null.</param>
public sealed record EmulatorRecording(string FlightTracePath, string? FactsPath, string? CombatTracePath, string? DetSidecarPath)
{
    /// <summary>The combat trace's conventional suffix: <c>&lt;base&gt;.leash.ctr</c>.</summary>
    public const string LeashSuffix = ".leash.ctr";

    /// <summary>
    /// Whether a <c>--replay-log</c> / <c>--movie</c> argument names an emulator recording rather than a port session log:
    /// a <c>.ftr</c> flight trace, a <c>.evq</c> CYEV recording, or its <c>.det.json</c> sidecar.
    /// </summary>
    /// <param name="path">The argument.</param>
    public static bool IsEmulatorRecording(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.EndsWith(".ftr", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".evq", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".det.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds the files of a recording.  Given a <c>.ftr</c> it is used as is; <c>none</c> turns it off.
    /// </summary>
    /// <param name="path">The argument.</param>
    /// <param name="leashCtr">The <c>--leash-ctr</c> value, or null.</param>
    /// <exception cref="FileNotFoundException">No flight trace, or a named combat trace is missing.</exception>
    public static EmulatorRecording Resolve(string path, string? leashCtr)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(full) ?? ".";
        string name = Path.GetFileName(full);
        string stem = name.EndsWith(".det.json", StringComparison.OrdinalIgnoreCase)
            ? name[..^".det.json".Length]
            : Path.GetFileNameWithoutExtension(name);

        List<string> roots = [directory];
        if (Path.GetDirectoryName(directory) is { } parent)
        {
            roots.Add(parent);
        }

        roots.Add(Directory.GetCurrentDirectory());

        string? ftr = full.EndsWith(".ftr", StringComparison.OrdinalIgnoreCase) && File.Exists(full)
            ? full
            : FirstExisting(roots, stem + ".ftr", Path.Combine("flight_traces", stem + ".ftr"), Path.Combine("temp", "flight_traces", stem + ".ftr"));
        if (ftr is null)
        {
            throw new FileNotFoundException(
                $"no flight trace for {name}: the leashed replay needs {stem}.ftr (cyacemu replay ... --flight-trace; "
                    + "doc/port-recording-and-movies.md, \"Rendering an emulator recording\").", stem + ".ftr");
        }

        string ftrDirectory = Path.GetDirectoryName(ftr) ?? ".";
        List<string> traceRoots = [ftrDirectory, .. roots];
        if (Path.GetDirectoryName(ftrDirectory) is { } ftrParent)
        {
            traceRoots.Insert(1, ftrParent);
        }

        string? ctr;
        if (leashCtr is { } named && !string.IsNullOrWhiteSpace(named))
        {
            if (string.Equals(named.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            {
                ctr = null;
            }
            else
            {
                ctr = Path.GetFullPath(named);
                if (!File.Exists(ctr))
                {
                    throw new FileNotFoundException($"--leash-ctr {named}: no such file.", ctr);
                }
            }
        }
        else
        {
            ctr = FirstExisting(
                traceRoots,
                stem + LeashSuffix,
                Path.Combine("combat_traces", stem + LeashSuffix),
                Path.Combine("temp", "combat_traces", stem + LeashSuffix));
        }

        string facts = EmulatorSessionFacts.PathFor(ftr);
        string? det = FirstExisting(
            traceRoots,
            stem + ".det.json",
            Path.Combine("recordings", stem + ".det.json"),
            Path.Combine("temp", "recordings", stem + ".det.json"));
        return new EmulatorRecording(ftr, File.Exists(facts) ? facts : null, ctr, det);
    }

    private static string? FirstExisting(IEnumerable<string> roots, params string[] relatives)
    {
        foreach (string root in roots)
        {
            foreach (string relative in relatives)
            {
                string candidate = Path.GetFullPath(Path.Combine(root, relative));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

/// <summary>
/// The LEASHED REPLAY: an emulator det recording rendered through the port's session, every step PINNED to the
/// genuine machine's recorded state (<see cref="TraceLeash"/>), so the port side of a comparison video is the very
/// same flight as the emulator side, exact by construction.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it opens.</b>  The session is opened through <c>Program.OpenSession</c> for the sortie the recording flew —
/// the mission container, the custom picks or the Test Flight, the aircraft, the difficulty and the at_site draw — read
/// from the <c>.session.json</c> sidecar or a <c>--session</c> override, with
/// every simulation knob at the original's law: physics classic, no fate machine, no debrief, the AI sleep cap and the
/// admitter cold start off, no cheats, no recorder.  The opened session only supplies the static world (theatre,
/// scenery, classes, cockpit); from the first step on, what moves is the recording.
/// </para>
/// <para>
/// <b>Two modes.</b>  With a pool-carrying <c>.ctr</c> the whole register file and pool arena are pinned too, so
/// everything visible is the trace's and the port's AI is never consulted.  Without one the pool RE-SIMULATES around the
/// pinned player (the recorded stick words and random word are fed into each mission step); the run warns that the
/// enemies may drift, and counts how often the port's own flight step disagreed with <c>S7</c> before it was pinned.
/// </para>
/// </remarks>
public sealed class LeashedReplay : ISessionPlayback, IDisposable
{
    private readonly List<string> _notices = [];

    private LeashedReplay(
        EmulatorRecording recording,
        TraceLeash engine,
        LeashSortie sortie,
        EmulatorFlightFacts? facts,
        string description)
    {
        Recording = recording;
        Engine = engine;
        Sortie = sortie;
        Facts = facts;
        Description = description;
    }

    /// <summary>The recording's files.</summary>
    public EmulatorRecording Recording { get; }

    /// <summary>
    /// The pool classes the port draws by its OWN presenters, which a pinned arena nevertheless carries as pool objects:
    /// the nine <c>cloud</c> objects (<c>cloud_deck_spawn @image@0x2CC38</c>; the port's deck lattice), the <c>sun</c>
    /// (<c>[0x471C]</c>; <c>SunDisc</c>) and the <c>spheres</c> ground grid (<c>[0x4718]</c>; <c>GroundGrid</c>).  A live
    /// port arena never holds them; the scene walk skips them on a leashed session so nothing is drawn twice.
    /// </summary>
    public IReadOnlySet<ushort> PresentedElsewhere { get; private init; } = new HashSet<ushort>();

    /// <summary>The DGROUP class-record offsets of the classes in <see cref="PresentedElsewhere"/>, from the mesh documents.</summary>
    /// <param name="tree">The data tree (every mesh document publishes its registry slot's DGROUP address).</param>
    private static HashSet<ushort> PresentedElsewhereClasses(DataTree tree)
    {
        HashSet<ushort> classes = [];
        foreach (string name in new[] { CloudDeck.MeshBasename, SunDisc.MeshBasename, GroundGrid.MeshBasename })
        {
            if (tree.ExeMeshes.TryGetValue(name, out Core.Data.ExeMeshDocumentDto? document) && document.Slot?.Dgroup is { } dgroup)
            {
                classes.Add((ushort)PortHex.Parse(dgroup));
            }
        }

        return classes;
    }

    /// <summary>The pinning engine.</summary>
    public TraceLeash Engine { get; }

    /// <summary>The sortie replayed.</summary>
    public LeashSortie Sortie { get; }

    /// <summary>The session facts the sortie was opened from, or null (an override or none).</summary>
    public EmulatorFlightFacts? Facts { get; }

    /// <summary>What was opened, in one line.</summary>
    public string Description { get; }

    /// <summary>
    /// The event sounds derived from the pinned pool (<see cref="LeashSoundCues"/>) — only when the pool is pinned; a
    /// re-simulated pool raises its own, as live.
    /// </summary>
    public LeashSoundCues? SoundCues { get; private init; }

    /// <summary>Whether the pool is pinned from a combat trace (else it re-simulates).</summary>
    public bool PoolPinned => Engine.Combat is not null;

    /// <summary>Every notice the replay printed (warnings included).</summary>
    public IReadOnlyList<string> Notices => _notices;

    /// <summary>The flight half's own check — <see cref="TraceReplay"/> over the whole trace — or null when not run.</summary>
    public TraceReplayResult? FlightCheck { get; private set; }

    /// <summary>The pinning failure that stopped the replay, or null.</summary>
    public LeashPinningException? PinningFailure { get; internal set; }

    /// <summary>No-<c>.ctr</c> mode: steps whose port flight step was compared with <c>S7</c> before the pin.</summary>
    public long PortStepsCompared { get; private set; }

    /// <summary>No-<c>.ctr</c> mode: of those, how many matched.</summary>
    public long PortStepsExact { get; private set; }

    /// <summary>No-<c>.ctr</c> mode: the first port step that disagreed with <c>S7</c>, or null.</summary>
    public string? FirstPortDivergence { get; private set; }

    /// <inheritdoc/>
    public uint StepCount => Engine.StepCount;

    /// <inheritdoc/>
    public bool ExternalClock { get; set; }

    /// <inheritdoc/>
    public bool Finished { get; internal set; }

    /// <inheritdoc/>
    public bool Failed => PinningFailure is not null;

    /// <summary>Simulated seconds of the det recording at port time 0 (the first pinned step), for a side-by-side edit.</summary>
    public double EmulatorSecondsAtZero => Engine.FirstStep * FlightSession.StepSeconds;

    /// <inheritdoc/>
    public string Verdict()
    {
        string pool = PoolPinned
            ? string.Create(CultureInfo.InvariantCulture, $"pool pinned from {Path.GetFileName(Engine.Combat!.Path)} ({Engine.CombatPins:N0} step(s))")
            : "pool RE-SIMULATED (no .ctr: enemies may drift)";
        string flight = FlightCheck is { } check
            ? check.FirstDivergence is null
                ? string.Create(CultureInfo.InvariantCulture, $"flight half vs S7 {check.Exact:N0}/{check.Frames:N0} EXACT")
                : string.Create(CultureInfo.InvariantCulture, $"flight half vs S7 {check.Exact:N0}/{check.Frames:N0}, first divergence {check.FirstDivergence}")
            : "flight half not checked";
        string port = PoolPinned || PortStepsCompared == 0
            ? string.Empty
            : string.Create(
                CultureInfo.InvariantCulture,
                $"; port steps vs S7 before the pin {PortStepsExact:N0}/{PortStepsCompared:N0}{(FirstPortDivergence is null ? string.Empty : ", first " + FirstPortDivergence)}");
        string head = PinningFailure is { } failure
            ? "LEASH FAILED - " + failure.Message
            : string.Create(CultureInfo.InvariantCulture, $"LEASH EXACT - {Engine.FlightPins:N0} flight pin(s), {Engine.FlightHolds:N0} held step(s)");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{head}; det steps {Engine.FirstStep:N0}..{Engine.LastStep:N0} (sortie {Sortie.Number}); {pool}; {flight}{port}");
    }

    /// <summary>No-<c>.ctr</c> mode: compares the port's own step result with the frame's <c>S7</c> before the pin.</summary>
    /// <param name="step">The det step.</param>
    /// <param name="aircraft">The port's aircraft after its step.</param>
    /// <param name="post">The frame's <c>S7</c>.</param>
    internal void NotePortStep(uint step, Aircraft aircraft, in FlightTraceRecord post)
    {
        byte[] shadow = [.. post.Master];
        AircraftMasterCodec.WriteMasterBytes(aircraft, shadow);
        PortStepsCompared++;
        ReadOnlySpan<byte> genuine = post.Master;
        for (int i = 0; i < genuine.Length; i++)
        {
            if (i is >= 0x11A and <= 0x121)
            {
                continue;   // the two far pointers — guest addresses (TraceReplay.FirstMismatch)
            }

            if (genuine[i] != shadow[i])
            {
                FirstPortDivergence ??= string.Create(
                    CultureInfo.InvariantCulture,
                    $"step {step} S7 master +0x{i:X3}: genuine 0x{genuine[i]:X2}, port 0x{shadow[i]:X2}");
                return;
            }
        }

        PortStepsExact++;
    }

    /// <summary>
    /// Opens the leashed replay of <paramref name="path"/>: resolves its files, rebuilds <paramref name="options"/> for the
    /// sortie it flew, opens the session and pins its first frame.
    /// </summary>
    /// <param name="options">The run's options (mutated: the recording decides the sortie and every simulation option).</param>
    /// <param name="tree">The data tree.</param>
    /// <param name="path">The recording (<c>.ftr</c>, <c>.evq</c> or <c>.det.json</c>).</param>
    /// <param name="console">Where notices go.</param>
    /// <param name="checkFlight">Run <see cref="TraceReplay"/> over the trace for the flight half's first divergence.</param>
    /// <returns>The session (its <see cref="FlightSession.Leash"/> set) — dispose the leash when done.</returns>
    /// <exception cref="InvalidDataException">The recording cannot be leashed (no facts, no frame, a bad override…).</exception>
    /// <exception cref="FileNotFoundException">A file is missing.</exception>
    public static FlightSession Open(FlyOptions options, DataTree tree, string path, TextWriter console, bool checkFlight = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(console);
        EmulatorRecording recording = EmulatorRecording.Resolve(path, options.LeashCtr);
        LeashFlightFrames frames = LeashFlightFrames.Load(recording.FlightTracePath);
        if (options.Sortie < 1 || options.Sortie > frames.Sorties.Count)
        {
            throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"--sortie {options.Sortie}: the trace holds {frames.Sorties.Count} sortie(s) ({string.Join(", ", frames.Sorties.Select(s => $"{s.Number}: steps {s.FirstStep}..{s.LastStep}, {s.Count:N0} frames"))})."));
        }

        LeashSortie sortie = frames.Sorties[options.Sortie - 1];
        uint nextSortie = options.Sortie < frames.Sorties.Count ? frames.Sorties[options.Sortie].FirstStep : uint.MaxValue;
        LeashCombatFrames? combat = recording.CombatTracePath is { } ctr ? LeashCombatFrames.Open(ctr) : null;
        try
        {
            uint first = sortie.FirstStep;
            uint last = sortie.LastStep;
            if (combat is not null)
            {
                // The combat trace starts on the first gameplay frame; the flight trace's scene-start frame can precede it
                // by a few dozen frames.  Port step 0 is the first step both halves can pin.
                uint? both = frames.Frames
                    .Skip(sortie.FirstIndex).Take(sortie.Count)
                    .Select(f => (uint?)f.Step)
                    .FirstOrDefault(s => combat.Has(s!.Value));
                if (both is null)
                {
                    throw new InvalidDataException(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{combat.Path} has no frame_end record inside sortie {sortie.Number} (steps {sortie.FirstStep}..{sortie.LastStep}); regenerate it over those steps."));
                }

                first = both.Value;
                uint lastCombat = combat.Steps.Where(s => s >= first && s < nextSortie).DefaultIfEmpty(last).Max();
                last = Math.Max(last, lastCombat);
            }

            EmulatorSessionFacts? sidecar = recording.FactsPath is { } factsPath ? EmulatorSessionFacts.Load(factsPath) : null;
            EmulatorFlightFacts? facts = sidecar?.FlightAt(sortie.FirstStep);
            LeashFlightFrame firstFrame = frames.Frames[sortie.FirstIndex];
            List<string> notices = [];
            string description = ApplySortie(options, tree, facts, sortie, firstFrame, combat is not null, notices, out bool siteNamed);
            FlightSession session = OpenAtSite(options, tree, facts, firstFrame, siteNamed, notices);
            int aircraft = AircraftDefinition.FlyableBasenames.ToList().IndexOf(session.AircraftBasename);
            if (aircraft != sortie.AircraftIndex)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"the sortie flies aircraft {sortie.AircraftIndex} ({AircraftDefinition.FlyableBasenames[sortie.AircraftIndex]}) but the session opened {session.AircraftBasename}; fix --session."));
            }

            TraceLeash engine = new TraceLeash(frames, combat, first, last, aircraft);
            LeashedReplay leash = new LeashedReplay(recording, engine, sortie, facts, description)
            {
                PresentedElsewhere = PresentedElsewhereClasses(tree),
                SoundCues = combat is null ? null : new LeashSoundCues(tree),
            };
            leash._notices.AddRange(notices);
            if (combat is null)
            {
                leash._notices.Add("no combat trace (.leash.ctr): the pool RE-SIMULATES around the pinned player, so the enemies may drift from the recording; the player's trigger is not in the flight trace, so his own shots are not replayed. Regenerate one with --combat-trace-pool (doc/port-recording-and-movies.md).");
            }

            if (checkFlight)
            {
                leash.FlightCheck = new TraceReplay(recording.FlightTracePath, tree).Run();
            }

            session.AttachLeash(leash);
            foreach (string notice in leash._notices)
            {
                console.WriteLine("leash: " + notice);
            }

            console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"leash: {Path.GetFileName(recording.FlightTracePath)} sortie {sortie.Number}/{frames.Sorties.Count} - {description}; det steps {first:N0}..{last:N0} = {engine.StepCount:N0} port steps ({engine.StepCount * FlightSession.StepSeconds:F1} s); port t = 0 is emulator step {first:N0} ({leash.EmulatorSecondsAtZero:F2} s into the recording); pool {(combat is null ? "re-simulated" : "pinned from " + Path.GetFileName(combat.Path))}"));
            return session;
        }
        catch
        {
            combat?.Dispose();
            throw;
        }
    }

    /// <summary>The sortie's options, from the facts or the override; returns its description.</summary>
    private static string ApplySortie(
        FlyOptions options,
        DataTree tree,
        EmulatorFlightFacts? facts,
        LeashSortie sortie,
        in LeashFlightFrame firstFrame,
        bool poolPinned,
        List<string> notices,
        out bool siteNamed)
    {
        siteNamed = false;
        string aircraft = AircraftDefinition.FlyableBasenames[sortie.AircraftIndex];
        int difficulty = firstFrame.Pre.GlobalByte("g_briefing_difficulty_idx");

        // The original's law on every simulation knob — the leash replays what the machine did.
        options.Mission = null;
        options.Custom = null;
        options.TestFlight = null;
        options.SeedTrace = null;
        options.Replay = false;
        options.ReplayLogLoaded = null;
        options.RecorderArmed = false;
        options.Pursue = false;
        options.Script = null;
        options.Respawn = false;
        options.StickLatch = false;
        options.EjectAt = -1;
        options.TargetCycle = 0;
        options.Fate = "off";
        options.Debrief = "off";
        options.AiSleepCap = -1;
        options.AiAdmitterColdStart = "off";
        options.AiDtCarry = "off";
        options.FoeHitPoints = 0;
        options.PlayerDeathAt = -1;
        options.DebriefAt = -1;
        options.MissionKills = 0;
        options.Physics = "classic";
        options.Gunnery = "classic";   // PRECISE GUNNERY — a leashed replay never constructs the module
        options.Difficulty = difficulty;
        if (options.SessionOverride is { } spec && !string.IsNullOrWhiteSpace(spec))
        {
            return ApplyOverride(options, tree, spec, aircraft, out siteNamed);
        }

        if (facts is null)
        {
            if (!poolPinned)
            {
                throw new InvalidDataException(
                    "the recording has no .session.json sidecar and no --session names its sortie; without a combat trace the pool "
                        + "cannot be re-simulated for an unknown mission. Regenerate the trace with this build of cyacemu (it writes "
                        + "the sidecar) or pass --session mission=N|custom=SPEC|test-flight.");
            }

            notices.Add($"no .session.json sidecar and no --session: opening a Test Flight in the {aircraft} for the theatre and cockpit; the pool is pinned from the combat trace, so every aircraft, projectile and effect is still the recording's.");
            options.TestFlight = aircraft;
            return $"test flight ({aircraft}), sortie unknown";
        }

        if (facts.CloudAltitudeFeet is { } deck && IsDefaultClouds(options.Clouds))
        {
            options.Clouds = deck.ToString(CultureInfo.InvariantCulture);
        }
        else if (facts.CloudDeckActive == 0 && IsDefaultClouds(options.Clouds))
        {
            options.Clouds = CloudDeck.NoDeck.ToString(CultureInfo.InvariantCulture);
        }

        if (facts.Custom)
        {
            FrontEndStrings strings = new FrontEndStrings(tree);
            CustomMissionPicks picks = CustomMissionPicks.FromValueArray(facts.CustomPairs);
            options.Custom = CustomMissionSpec.Describe(strings, tree.CustomMissionAltitudes, picks);
            if (!poolPinned)
            {
                notices.Add("a CREATE MISSION sortie without a combat trace: the port builds the picks' geometry from its own seed (CustomMissionSpec.SeedFor), not the recording's, so the enemies start elsewhere.");
            }

            return $"custom mission \"{options.Custom}\" (difficulty {difficulty})";
        }

        if (string.Equals(facts.MissionFile, "free.s", StringComparison.OrdinalIgnoreCase))
        {
            options.TestFlight = aircraft;
            return $"test flight ({aircraft}, {facts.MissionFile})";
        }

        MissionEntry? entry = tree.Scenarios.Entries
            .Where(e => string.Equals(e.ModuleAssetName, facts.MissionFile, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.RecordIndex == facts.RecordIndex ? 0 : 1)
            .FirstOrDefault()
            ?? throw new InvalidDataException($"the recording flew '{facts.MissionFile}', which no scenario record of this data tree names.");
        options.Mission = entry.Slot.ToString(CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"mission {entry.Slot} \"{entry.Title}\" ({facts.MissionFile}, difficulty {difficulty})");
    }

    private static bool IsDefaultClouds(string? clouds) =>
        clouds is null || string.Equals(clouds.Trim(), "on", StringComparison.OrdinalIgnoreCase);

    private static string ApplyOverride(FlyOptions options, DataTree tree, string spec, string aircraft, out bool siteNamed)
    {
        siteNamed = false;
        string? kind = null;
        foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equals = part.IndexOf('=', StringComparison.Ordinal);
            string key = (equals < 0 ? part : part[..equals]).Trim().ToLowerInvariant();
            string value = equals < 0 ? string.Empty : part[(equals + 1)..].Trim();
            switch (key)
            {
                case "mission":
                    kind = "mission";
                    options.Mission = Program.ResolveMission(tree, value).ToString(CultureInfo.InvariantCulture);
                    break;
                case "custom":
                    kind = "custom";
                    options.Custom = value;
                    break;
                case "test-flight":
                    kind = "test-flight";
                    options.TestFlight = aircraft;
                    break;
                case "site":
                    options.Site = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    siteNamed = true;
                    break;
                case "difficulty":
                    options.Difficulty = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new InvalidDataException($"--session: unknown key '{key}' (mission, custom, test-flight, site, difficulty).");
            }
        }

        return kind switch
        {
            null => throw new InvalidDataException("--session names no sortie: give mission=N, custom=SPEC or test-flight."),
            "mission" => $"mission {options.Mission} (--session)",
            "custom" => $"custom mission \"{options.Custom}\" (--session)",
            _ => $"test flight ({aircraft}, --session)",
        };
    }

    /// <summary>
    /// Opens the session, inferring the at_site draw for a mission or Test Flight when nothing named it: each theatre
    /// site is tried and the one whose cold-start player lies closest to the recording's spawn origin
    /// (<c>[0xEE34]</c>) — or its first frame's position — wins.
    /// </summary>
    private static FlightSession OpenAtSite(
        FlyOptions options, DataTree tree, EmulatorFlightFacts? facts, in LeashFlightFrame firstFrame, bool siteNamed, List<string> notices)
    {
        if (options.Custom is not null || siteNamed)
        {
            return Program.OpenSession(options, tree);
        }

        ReadOnlySpan<byte> window = firstFrame.Pre.PlayerObject;
        (long X, long Y, long Z) target = facts is { SpawnOrigin.Count: 3 } f
            ? (f.SpawnOrigin[0], f.SpawnOrigin[1], f.SpawnOrigin[2])
            : (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(window[0x06..]),
               System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(window[0x0A..]),
               System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(window[0x0E..]));
        FlightSession? best = null;
        int bestSite = 0;
        double bestDistance = double.MaxValue;
        for (int site = 0; site < 3; site++)
        {
            options.Site = site;
            FlightSession candidate;
            try
            {
                candidate = Program.OpenSession(options, tree);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or KeyNotFoundException)
            {
                break;   // past the theatre's last site of the type
            }

            double dx = candidate.State.Player.X - target.X;
            double dz = candidate.State.Player.Z - target.Z;
            double distance = Math.Sqrt((dx * dx) + (dz * dz)) / 256.0;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
                bestSite = site;
            }

            if (distance < 1.0)
            {
                break;
            }
        }

        options.Site = bestSite;
        notices.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"at_site draw {bestSite} inferred (the cold-start player lies {bestDistance:F0} ft from the recording's spawn)"));
        return best ?? Program.OpenSession(options, tree);
    }

    /// <inheritdoc/>
    public void Dispose() => Engine.Dispose();
}
