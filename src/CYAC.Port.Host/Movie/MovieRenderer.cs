using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CYAC.Port.Audio;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Sim;
using CYAC.Port.Core.Sim.Recording;
using CYAC.Port.Host.Configuration;
using CYAC.Port.Host.Headless;
using CYAC.Port.Host.Input;
using CYAC.Port.Host.Settings;
using CYAC.Port.Host.Sim;
using CYAC.Port.Host.Sound;
using CYAC.Port.Host.Stats;
using CYAC.Port.Render;
using mode13hx.Controls;

namespace CYAC.Port.Host.Movie;

/// <summary>One offline render: what <c>fly --movie</c> (or an audio-only replay) asks for.</summary>
public sealed record MovieRequest
{
    /// <summary>The recorded sortie (<c>.cyaclog</c> or plain JSON).</summary>
    public required string LogPath { get; init; }

    /// <summary>Where the frames, the sidecar and the profile copy go.</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>The render-only settings profile, or null for the live settings' values.</summary>
    public string? ProfilePath { get; init; }

    /// <summary>The live <c>settings.json</c> (read when no profile is given, never written).</summary>
    public string? LiveSettingsPath { get; init; }

    /// <summary>The long option names on the command line (the third settings precedence level).</summary>
    public IReadOnlyCollection<string> CommandLineNames { get; init; } = [];

    /// <summary>Output frames per second.</summary>
    public double Fps { get; init; } = 60.0;

    /// <summary>Simulated seconds per output second.</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>The simulated time of frame 0.</summary>
    public double FromSeconds { get; init; }

    /// <summary>The last simulated second to render, or null for the end of the log.</summary>
    public double? ToSeconds { get; init; }

    /// <summary>The camera track file, or null (then <see cref="CameraPreset"/>, <c>--view</c> or the recorded views).</summary>
    public string? CameraTrackPath { get; init; }

    /// <summary>A clip preset (<see cref="CameraTrack.Presets"/>), used when no track file is given.</summary>
    public string? CameraPreset { get; init; }

    /// <summary>
    /// Hold <c>--view</c> for the whole movie (it was given on the command line) instead of following the log's
    /// recorded views.
    /// </summary>
    public bool HoldView { get; init; }

    /// <summary>The user's ffmpeg arguments (tier B), or null for the PNG sequence.</summary>
    public string? PipeArguments { get; init; }

    /// <summary>The WAV to render the replay's audio into, or null.</summary>
    public string? WavPath { get; init; }

    /// <summary>A WAV to mux into the ffmpeg output, or null.</summary>
    public string? MuxPath { get; init; }

    /// <summary>How the muxed WAV is fitted to a movie at <see cref="Speed"/> other than 1
    /// (<c>--mux-retime</c>).</summary>
    public MuxRetime MuxRetime { get; init; } = MuxRetime.Tape;

    /// <summary>Render the audio only (no frames).</summary>
    public bool AudioOnly { get; init; }

    /// <summary>Draw the player raw (<c>--present-player raw</c>).</summary>
    public bool PresentPlayerRaw { get; init; }

    /// <summary>PNG encoder threads (0 = automatic).</summary>
    public int EncoderThreads { get; init; }

    /// <summary>The directory ffmpeg runs in, so a relative output name in <c>--pipe</c> is relative to where the
    /// command was typed (null = the process's current directory).</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The PATH to find ffmpeg on (null = the process's).</summary>
    public string? PathVariable { get; init; }

    /// <summary>Where the sidecar goes (default <c>&lt;out&gt;/movie.json</c>).</summary>
    public string? SidecarPath { get; init; }

    /// <summary>Output frame indices whose scene dump (<c>frame_%06d.scene.json</c>) is written into the output
    /// directory (<c>--movie-scene</c>).</summary>
    public IReadOnlySet<long> SceneDumpFrames { get; init; } = new HashSet<long>();

    /// <summary>
    /// Polled between frames: when it is cancelled the render stops, the sink is completed with what was written, and
    /// the result says so (the front end's Render… dialog's Cancel).  <see cref="CancellationToken.None"/> (the
    /// default, and every CLI render) never stops.
    /// </summary>
    public CancellationToken Cancel { get; init; }

    /// <summary>Told after every written frame: (frames written, frames planned).  Null (every CLI render) tells
    /// nothing.</summary>
    public Action<long, long>? Progress { get; init; }

    /// <summary>
    /// An OBSERVER called after every rendered frame with the rasterizer, the session and the frame index (the
    /// entity-evenness metrics).  Read-only by contract: it must not touch the session's state; null (the
    /// default, and every CLI render) calls nothing.
    /// </summary>
    public Action<FlightRasterizer, FlightSession, long>? AfterFrame { get; init; }
}

/// <summary>What a render did.</summary>
/// <param name="ExitCode">0, or 1 on a refusal / failed replay.</param>
/// <param name="Frames">Frames written.</param>
/// <param name="StepsRun">Simulation steps run.</param>
/// <param name="SidecarPath">The sidecar written, or null.</param>
/// <param name="Tier">png, ffmpeg or none.</param>
/// <param name="Notices">Every notice printed.</param>
/// <param name="WavFrames">Audio sample frames written.</param>
/// <param name="PipeBytes">Bytes written into ffmpeg.</param>
/// <param name="FrameSteps">Each frame's (step, pending ticks), in order.</param>
/// <param name="FrameCameras">Each frame's camera pose (<see cref="FlightRasterizer.LastCamera"/>), in order.</param>
public sealed record MovieResult(
    int ExitCode,
    long Frames,
    long StepsRun,
    string? SidecarPath,
    string Tier,
    IReadOnlyList<string> Notices,
    long WavFrames,
    long PipeBytes,
    IReadOnlyList<(long Step, double PendingTicks)> FrameSteps,
    IReadOnlyList<CameraPose> FrameCameras)
{
    /// <summary>True when <see cref="MovieRequest.Cancel"/> stopped the render early (what was written is
    /// kept).</summary>
    public bool Cancelled { get; init; }
}

/// <summary>
/// The OFFLINE MOVIE loop: a recorded sortie re-rendered at any frame rate, speed, resolution, profile and camera,
/// with a sim-aligned audio track.
/// </summary>
/// <remarks>
/// <para>
/// <b>One stepping and one drawing implementation.</b>  The sortie is reopened through
/// <c>Program.OpenSession</c> with the log's options (<see cref="SessionLogs.ApplyReplay"/>) and stepped by the
/// <see cref="SessionReplayer"/> through <see cref="FlightSession.SeekReplay"/>; every frame is the normal
/// <see cref="FlightRasterizer.Render"/> driven by the <see cref="HeadlessRunner"/>, with the replay's
/// <see cref="SessionReplayer.ExternalClock"/> set so the frame itself steps nothing.
/// </para>
/// <para>
/// <b>The output clock</b> is <see cref="MovieClock"/>: frame <c>k</c> stands at <c>t_k = from + k·speed/fps</c>,
/// the session is run to <c>⌊t_k·TicksPerSecond / 5⌋</c> steps and the presenter's remainder set to the rest
/// (<see cref="Core.Sim.StepPresenter.SetPending"/>).  No wall clock enters the loop; the only one read is the
/// progress line's.
/// </para>
/// <para>
/// <b>Audio</b> runs at the STEP cadence, not the frame's: after every step the sound path's per-frame update
/// (<see cref="HostAudio.PerFrame(FlightSession, ViewMode, in CameraPose, double)"/>) is called with one step's
/// seconds and the camera track's listener pose, evaluated by this loop's own view rig on the raw state — so the
/// WAV is a function of the log, the profile and the track only, never of <c>--fps</c> or <c>--speed</c>, and an
/// audio-only pass writes the same bytes.  The WAV starts at step 0: sample <c>n</c> is simulated time
/// <c>n / 48 000</c> (to within one sample of the carried fraction).
/// </para>
/// </remarks>
public static class MovieRenderer
{
    /// <summary>The sidecar's format string.</summary>
    public const string SidecarFormat = "cyac-movie/1";

    /// <summary>The profile copy the render actually reads, inside the output directory.</summary>
    public const string ProfileCopyName = "movie.settings.json";

    /// <summary>
    /// The zoom level in effect once <paramref name="stepsRun"/> steps have run: the last recorded
    /// change stamped at or before it, or <c>ZOOM:1</c> (7) before the first — the rule
    /// <c>SessionReplayer.TakeZoomChange</c> follows step by step, for a movie that may seek.
    /// </summary>
    /// <param name="zooms">The log's zoom events, in step order (<see cref="InputLog.Zooms"/>).</param>
    /// <param name="stepsRun">The session's step count.</param>
    internal static int ZoomLevelAt(IReadOnlyList<ZoomInputEvent> zooms, long stepsRun)
    {
        int level = Core.Sim.Recording.SessionInputRecorder.UnzoomedLevel;
        foreach (ZoomInputEvent zoom in zooms)
        {
            if (zoom.Step > stepsRun)
            {
                break;
            }

            level = zoom.Level;
        }

        return level;
    }

    /// <summary>Renders a replay.</summary>
    /// <param name="request">What to render.</param>
    /// <param name="options">The parsed command line (mutated: the profile and the log are applied to it).</param>
    /// <param name="tree">The data tree.</param>
    /// <param name="console">Where to print.</param>
    /// <returns>What was done.</returns>
    public static MovieResult Run(MovieRequest request, FlyOptions options, DataTree tree, TextWriter console)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(console);
        List<string> notices = [];
        void Notice(string text)
        {
            notices.Add(text);
            console.WriteLine("movie: " + text);
        }

        MovieResult Refuse(string text)
        {
            notices.Add(text);
            console.WriteLine("movie: " + text);
            return new MovieResult(1, 0, 0, null, "none", notices, 0, 0, [], []);
        }

        // 1 — the log: a port SESSION recording, or an EMULATOR recording, rendered LEASHED (every step
        // pinned to the genuine machine's recorded state; LeashedReplay).  A bare CYEV import still carries no
        // sortie.
        bool leashed = EmulatorRecording.IsEmulatorRecording(request.LogPath);
        InputLog? log = null;
        string logHash;
        IReadOnlyList<ViewInputEvent> recordedViews;
        if (leashed)
        {
            try
            {
                EmulatorRecording files = EmulatorRecording.Resolve(request.LogPath, options.LeashCtr);
                using FileStream trace = File.OpenRead(files.FlightTracePath);
                logHash = Convert.ToHexString(SHA256.HashData(trace));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return Refuse($"cannot read {request.LogPath}: {error.Message}");
            }

            recordedViews = [];   // an emulator recording logs no views: the cockpit, unless a track or preset says otherwise
        }
        else
        {
            try
            {
                byte[] logBytes = File.ReadAllBytes(request.LogPath);
                log = InputLogCodec.FromFileBytes(logBytes);
                logHash = Hash(logBytes);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return Refuse($"cannot read {request.LogPath}: {error.Message}");
            }

            if (log.Header.Session is null)
            {
                return Refuse(
                    $"{request.LogPath} carries no session block - it is not a port session recording. An emulator (CYEV) "
                        + "import carries no sortie either, and there is no CYEV->session adapter: "
                        + "render the recording's flight trace (.ftr) instead, which replays LEASHED "
                        + "(see the Review Film screen).");
            }

            recordedViews = log.Views();
        }

        MovieClock clock;
        try
        {
            clock = new MovieClock(request.Fps, request.Speed, request.FromSeconds);
        }
        catch (ArgumentOutOfRangeException error)
        {
            return Refuse(error.Message);
        }

        // The camera: a track file, else a clip preset, else an explicit --view held, else — the
        // default — the views the pilot recorded (the cockpit for a log that predates them).
        CameraTrack track;
        string trackSource;
        try
        {
            CameraTrack recorded = CameraTrack.FromRecordedViews(recordedViews);
            (track, trackSource) = request switch
            {
                { CameraTrackPath: { } trackPath } => (CameraTrack.Load(trackPath).Over(recorded), "file"),
                { CameraPreset: { } preset } => (CameraTrack.Preset(preset, request.FromSeconds).Over(recorded), "preset:" + preset.Trim().ToLowerInvariant()),
                { HoldView: true } => (CameraTrack.Hold(ViewNames.Parse(options.View)), "view"),
                _ => (recorded, recordedViews.Count > 0 ? "recorded" : leashed ? "cockpit (an emulator recording logs no views)" : "recorded (none in the log: cockpit)"),
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Refuse(error.Message);
        }

        // 2 — the PROFILE, applied for this render only: copied into the output directory and opened there, so
        //     nothing this run does can reach the live settings.json (or the profile itself).
        Directory.CreateDirectory(request.OutputDirectory);
        string profileCopy = Path.Combine(request.OutputDirectory, ProfileCopyName);
        string? profileSource = request.ProfilePath ?? (request.LiveSettingsPath is { } live && File.Exists(live) ? live : null);
        if (request.ProfilePath is { } profile && !File.Exists(profile))
        {
            return Refuse($"--profile {profile}: no such file.");
        }

        if (profileSource is not null)
        {
            File.Copy(profileSource, profileCopy, overwrite: true);
        }
        else if (File.Exists(profileCopy))
        {
            File.Delete(profileCopy);
        }

        PortSettingsStore settings = PortSettingsStore.Open(profileCopy, options, request.CommandLineNames);
        foreach (string warning in settings.Warnings)
        {
            Notice($"profile: {warning}");
        }

        string recordedEngine = FlightRasterizer.PhysicsWord(log?.Header.InitialKernel ?? Core.Sim.Flight.Float.ActiveKernel.Classic);
        if (request.ProfilePath is not null && ProfileNames(profileCopy, "physics")
            && PortSettings.Find("physics") is { } physicsRow
            && !string.Equals(settings.Value(physicsRow).Word, recordedEngine, StringComparison.OrdinalIgnoreCase))
        {
            Notice($"the profile's physics row ('{settings.Value(physicsRow).Word}') is ignored: physics changes the "
                + $"simulation, so the replay's recorded engine ({recordedEngine}) and its switches rule. "
                + "--present-player raw gives the classic look.");
        }

        // 3 — the log decides the sortie and every simulation option; an emulator recording's facts do.
        FlightSession session;
        if (leashed)
        {
            options.Headless = true;
            try
            {
                session = Program.OpenLeashedSession(options, tree, request.LogPath, console);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or LeashPinningException)
            {
                return Refuse(error.Message);
            }

            foreach (string notice in session.Leash!.Notices)
            {
                notices.Add("leash: " + notice);
            }
        }
        else
        {
            IReadOnlyList<string> ignored;
            try
            {
                ignored = SessionLogs.ApplyReplay(options, log!, request.CommandLineNames);
            }
            catch (InvalidDataException error)
            {
                return Refuse(error.Message);
            }

            if (ignored.Count > 0)
            {
                Notice("the log decides the sortie and every simulation option; ignored: " + string.Join(", ", ignored.Select(n => "--" + n)));
            }

            options.Headless = true;
            session = Program.OpenSession(options, tree);
        }

        using LeashedReplay? leash = session.Leash;
        session.CheatEnemyHitPoints = Math.Clamp(options.FoeHitPoints, 0, 255);   // as the rasterizer sets it
        ISessionPlayback replay = session.Playback!;
        replay.ExternalClock = true;
        long lastStep = replay.StepCount;
        double logSeconds = MovieClock.SecondsOfStep(lastStep);
        double toSeconds = Math.Min(request.ToSeconds is { } to && to >= 0 ? to : logSeconds, logSeconds);
        long endStep = request.AudioOnly || request.ToSeconds is null
            ? lastStep
            : Math.Min(lastStep, (long)Math.Ceiling(toSeconds * TickClock.TicksPerSecond / TickClock.StepTicks));
        long frameCount = request.AudioOnly ? 0 : clock.FrameCount(toSeconds);
        string plan = request.AudioOnly
            ? "audio only"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{frameCount:N0} frame(s) at {clock.Fps} fps, speed {clock.Speed}, {options.Width}x{options.Height}, sim {clock.FromSeconds:F3}..{toSeconds:F3} s");
        console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"movie: camera {trackSource}, {track.Keys.Count} key(s)"));
        console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"movie: {request.LogPath} - {lastStep:N0} steps ({logSeconds:F1} s at {TickClock.TicksPerSecond / TickClock.StepTicks:F2} Hz); {plan}"));

        // 4 — the AUDIO: step cadence, the track's listener, streamed.
        using HostAudio? audio = request.WavPath is null
            ? null
            : Program.CreateAudio(options, tree, request.WavPath, headless: true, streamWav: true);
        if (request.WavPath is not null && audio is null)
        {
            Notice("--wav: the sound path is off (--sound off, or no driver in the tree); no WAV is written.");
        }

        if (audio is not null && !request.AudioOnly && Math.Abs(clock.Speed - 1.0) > 1e-12)
        {
            Notice("the WAV is the replay's audio at speed 1 (the simulation clock); --mux retimes it (--mux-retime), or retime it in the editor.");
        }

        audio?.Attach(session);
        ViewCamera listenerRig = new ViewCamera { DistanceWorldUnits = options.ChaseDistance, ElevationDegrees = options.ChaseElevation };
        byte status = (byte)session.State.Aircraft.StatusFlags;

        // The sortie's events timeline, observed (read-only) after every step; the sidecar lists those in the span.
        SortieEvents events = new SortieEvents();
        void AfterStep()
        {
            events.Observe(session);
            if (audio is null)
            {
                return;
            }

            byte now = (byte)session.State.Aircraft.StatusFlags;
            audio.NoteCockpitToggle(status, now);
            status = now;
            double seconds = session.SimulatedSeconds;
            CameraTrackSample sample = track.Sample(seconds);
            FlightSnapshot snapshot = session.Snapshot();
            Core.Sim.Session.MissionSession? mission = session.Mission;
            CameraSourceFrame frame = new CameraSourceFrame(
                CameraSubject.FromSnapshot(in snapshot),
                mission is null ? null : FlightRasterizer.RawLockedTarget(mission),
                null,
                seconds,
                objectRef => mission is null ? null : FlightRasterizer.RawPoolSubject(mission, objectRef));
            CameraPose listener = CameraTrack.Pose(in sample, in frame, listenerRig);
            audio.PerFrame(session, sample.GateView, in listener, MovieClock.StepSeconds);
        }

        // 5 — the FRAMES.
        List<(long Step, double PendingTicks)> frameSteps = [];
        List<CameraPose> frameCameras = [];
        List<object> checkpoints = [];
        long frames = 0;
        string tier = "none";
        string? sinkDescription = null;
        long pipeBytes = 0;
        (long Step, double Pending) first = (0, 0.0);
        bool cancelled = false;
        Stopwatch wall = Stopwatch.StartNew();
        if (!request.AudioOnly)
        {
            PortStatsStore stats = PortStatsStore.Disabled(
                Path.Combine(request.OutputDirectory, "stats.json"), "a movie is not a sortie");
            using FlightRasterizer rasterizer = Program.CreateRasterizer(
                session, KeyScript.Parse(null), options, tree, readout: false, settings, stats,
                new SortieRecorder(stats, tree.Scenarios));
            ControlParamRegistry.Get("DrawFrameChart", false).Value = false;
            rasterizer.PresentPlayerRaw = request.PresentPlayerRaw;
            rasterizer.BlinkOnSteps = true;
            ViewCamera trackRig = new ViewCamera { DistanceWorldUnits = options.ChaseDistance, ElevationDegrees = options.ChaseElevation };
            CameraTrackSample current = track.Sample(clock.FromSeconds);

            // The pilot's own ZOOM goes with the pilot's own views: when the camera is the recorded one (no
            // track file, no preset, no held --view) every frame is drawn at the level the log holds for its
            // step.  Any other camera keeps the level the options start at (--zoom).
            IReadOnlyList<ZoomInputEvent>? recordedZooms =
                log is not null && request is { CameraTrackPath: null, CameraPreset: null, HoldView: false } ? log.Zooms() : null;
            rasterizer.CameraSource = frame => current.RigOnlyView is not null ? null : CameraTrack.Pose(in current, in frame, trackRig);
            HeadlessRunner runner = new HeadlessRunner(options, rasterizer);

            using IMovieFrameSink sink = OpenSink(request, options, clock, frameCount, Notice);
            tier = sink.Tier;
            sinkDescription = sink.Description;
            console.WriteLine("movie: " + sink.Description);
            long checkpointEvery = Math.Max(1, (long)Math.Round(clock.Fps));
            double lastPrint = 0;
            try
            {
                for (long k = 0; k < frameCount; k++)
                {
                    if (request.Cancel.IsCancellationRequested)
                    {
                        cancelled = true;
                        Notice($"cancelled after {frames:N0} of {frameCount:N0} frame(s); what was written is kept");
                        break;
                    }

                    double t = clock.SimSecondsOf(k);
                    (long step, double remainder) = MovieClock.Position(t);
                    if (step >= lastStep)
                    {
                        step = lastStep;
                        remainder = 0.0;
                    }

                    session.SeekReplay(step, remainder / session.Clock.StepsPerPresentedFrame, AfterStep);
                    double pending = session.PendingTicks;
                    frameSteps.Add((session.StepsRun, pending));
                    if (k == 0)
                    {
                        first = (session.StepsRun, pending);
                    }

                    if (k % checkpointEvery == 0)
                    {
                        checkpoints.Add(new { frame = k, simSeconds = t, step = session.StepsRun, pendingTicks = pending });
                    }

                    current = track.Sample(t);
                    rasterizer.SelectView(current.GateView);
                    if (recordedZooms is not null)
                    {
                        rasterizer.SetZoomLevel(ZoomLevelAt(recordedZooms, session.StepsRun));
                    }

                    long index = k;
                    runner.RenderFrameTo(clock.FramePeriodSimSeconds, (pixels, width, height, stride) => sink.Write(index, pixels, width, height, stride));
                    frameCameras.Add(rasterizer.LastCamera);
                    if (request.SceneDumpFrames.Contains(k))
                    {
                        string dump = Path.Combine(request.OutputDirectory, string.Create(CultureInfo.InvariantCulture, $"frame_{k:D6}.scene.json"));
                        Notice(rasterizer.WriteSceneDump(dump)
                            ? $"scene dump of frame {k:N0} (step {session.StepsRun:N0}, t {t:F3} s) -> {dump}"
                            : $"frame {k:N0} has no 3-D scene to dump (the F9 map)");
                    }

                    request.AfterFrame?.Invoke(rasterizer, session, k);
                    frames++;
                    request.Progress?.Invoke(frames, frameCount);

                    double elapsed = wall.Elapsed.TotalSeconds;
                    if (elapsed - lastPrint >= 2.0 || k == frameCount - 1)
                    {
                        lastPrint = elapsed;
                        double rate = frames / Math.Max(elapsed, 1e-9);
                        double eta = (frameCount - frames) / Math.Max(rate, 1e-9);
                        console.WriteLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"movie: frame {frames:N0}/{frameCount:N0}  {rate:F1} frames/s  ETA {TimeSpan.FromSeconds(Math.Round(eta)):hh\\:mm\\:ss}"));
                    }
                }

                sink.Complete();
            }
            catch (IOException error)
            {
                // ffmpeg refused its arguments or died, or a frame could not be written: say why, and stop.
                return Refuse($"the output failed after {frames:N0} frame(s): {error.Message}");
            }
            catch (LeashPinningException failure)
            {
                // Never continue past a pin that could not be made exact.
                return Refuse($"stopped after {frames:N0} frame(s): {failure.Message}");
            }

            // The audio covers the whole rendered range, to the log's end when no --to was given.
            try
            {
                if (!cancelled)
                {
                    session.SeekReplay(endStep, 0.0, AfterStep);
                }
            }
            catch (LeashPinningException failure)
            {
                return Refuse($"stopped after {frames:N0} frame(s): {failure.Message}");
            }
            if (sink is FfmpegPipeSink pipe)
            {
                pipeBytes = pipe.BytesWritten;
            }
        }
        else
        {
            try
            {
                session.SeekReplay(endStep, 0.0, AfterStep);
            }
            catch (LeashPinningException failure)
            {
                return Refuse(failure.Message);
            }
        }

        audio?.Finish();
        long wavFrames = audio?.WavFramesWritten ?? 0;
        if (audio is not null)
        {
            foreach (string line in audio.ReportLines())
            {
                console.WriteLine("   " + line);
            }
        }

        string verdict = replay.Verdict();
        int spanEvents = events.Within(clock.FromSeconds, toSeconds).Count();
        if (spanEvents > 0)
        {
            console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"movie: {spanEvents} event(s) in {clock.FromSeconds:F2}..{toSeconds:F2} s:"));
            foreach (SortieEvent e in events.Within(clock.FromSeconds, toSeconds))
            {
                console.WriteLine("   " + e.Line);
            }
        }

        console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"movie: {frames:N0} frame(s), {session.StepsRun:N0} step(s) in {wall.Elapsed.TotalSeconds:F1} s wall; replay {verdict}"));

        // 6 — the SIDECAR: everything a later mux or conform needs.
        string sidecarPath = request.SidecarPath ?? Path.Combine(request.OutputDirectory, "movie.json");
        double samplesPerStep = MovieClock.StepSeconds * AudioFormat.SampleRate;
        object sidecar = new
        {
            format = SidecarFormat,
            log = new { path = Path.GetFullPath(request.LogPath), sha256 = logHash, steps = lastStep, simSeconds = logSeconds },
            leash = leash is null
                ? null
                : new
                {
                    flightTrace = leash.Recording.FlightTracePath,
                    combatTrace = leash.Recording.CombatTracePath,
                    facts = leash.Recording.FactsPath,
                    sortie = leash.Sortie.Number,
                    session = leash.Description,
                    firstEmulatorStep = leash.Engine.FirstStep,
                    lastEmulatorStep = leash.Engine.LastStep,
                    emulatorSecondsAtZero = leash.EmulatorSecondsAtZero,
                    poolPinned = leash.PoolPinned,
                    flightPins = leash.Engine.FlightPins,
                    heldSteps = leash.Engine.FlightHolds,
                    combatPins = leash.Engine.CombatPins,
                    flightCheck = leash.FlightCheck is { } check
                        ? new { frames = check.Frames, exact = check.Exact, firstDivergence = check.FirstDivergence, firstDivergenceStep = check.FirstDivergenceStep }
                        : null,
                    note = "log.sha256 is the flight trace's; port time t = emulator det step firstEmulatorStep + t x 51.2205 Hz",
                },
            profile = new
            {
                source = profileSource is null ? null : Path.GetFullPath(profileSource),
                copy = File.Exists(profileCopy) ? profileCopy : null,
                sha256 = File.Exists(profileCopy) ? Hash(File.ReadAllBytes(profileCopy)) : null,
                physicsRuledByLog = recordedEngine,
            },
            track = request.CameraTrackPath is { } tp
                ? new { source = trackSource, path = (string?)Path.GetFullPath(tp), sha256 = (string?)Hash(File.ReadAllBytes(tp)), view = (string?)null, keys = track.Keys.Count }
                : new
                {
                    source = trackSource,
                    path = (string?)null,
                    sha256 = (string?)null,
                    view = track.Keys.Count == 1 ? (string?)ViewNames.NameOf(track.Keys[0].View) : null,
                    keys = track.Keys.Count,
                },
            output = new
            {
                tier,
                description = sinkDescription,
                directory = Path.GetFullPath(request.OutputDirectory),
                pattern = tier == "png" ? "frame_%06d.png" : null,
                width = options.Width,
                height = options.Height,
            },
            fps = clock.Fps,
            speed = clock.Speed,
            fromSeconds = clock.FromSeconds,
            toSeconds,
            frameCount = frames,
            presentPlayer = request.PresentPlayerRaw ? "raw" : "normal",
            clock = new
            {
                ticksPerSecond = TickClock.TicksPerSecond,
                stepTicks = TickClock.StepTicks,
                stepSeconds = MovieClock.StepSeconds,
                stepHz = TickClock.TicksPerSecond / TickClock.StepTicks,
            },
            firstFrame = request.AudioOnly
                ? null
                : new { step = first.Step, pendingTicks = first.Pending, simSeconds = clock.FromSeconds },
            checkpoints,
            audio = audio is null
                ? null
                : new
                {
                    wav = Path.GetFullPath(request.WavPath!),
                    sampleRate = AudioFormat.SampleRate,
                    channels = AudioFormat.Channels,
                    firstSampleStep = 0,
                    firstSampleSimSeconds = 0.0,
                    samplesPerStep,
                    frames = wavFrames,
                    stepsRendered = session.StepsRun,
                    frame0Sample = request.AudioOnly ? (double?)null : clock.FromSeconds * AudioFormat.SampleRate,
                    frame0OffsetSeconds = request.AudioOnly ? (double?)null : clock.FromSeconds,
                    note = "sample n = simulated time n/48000 s (step s starts near sample s*samplesPerStep); at speed 1 drop the WAV on the video at -frame0OffsetSeconds; slow motion is retimed in the editor.",
                },
            muxRetime = request.MuxPath is null ? null : request.MuxRetime.ToString().ToLowerInvariant(),
            replay = verdict,
            events = SortieEvents.ToJsonList(events.Within(clock.FromSeconds, toSeconds)),
            notices,
        };
        File.WriteAllText(sidecarPath, JsonSerializer.Serialize(sidecar, new JsonSerializerOptions { WriteIndented = true }));
        console.WriteLine("movie: sidecar → " + sidecarPath);

        return new MovieResult(
            replay.Failed && options.Strict ? 1 : 0,
            frames,
            session.StepsRun,
            sidecarPath,
            tier,
            notices,
            wavFrames,
            pipeBytes,
            frameSteps,
            frameCameras)
        {
            Cancelled = cancelled,
        };
    }

    /// <summary>Tier B when asked for and ffmpeg is there, tier A otherwise (with the reason).</summary>
    private static IMovieFrameSink OpenSink(
        MovieRequest request, FlyOptions options, MovieClock clock, long frameCount, Action<string> notice)
    {
        int threads = request.EncoderThreads > 0
            ? request.EncoderThreads
            : Math.Clamp(Environment.ProcessorCount / 3, 2, 4);
        if (request.PipeArguments is { } pipe)
        {
            string? ffmpeg = FfmpegPipeSink.Locate(request.PathVariable);
            if (ffmpeg is null)
            {
                notice("ffmpeg was not found on PATH - writing the PNG sequence instead (tier A).");
            }
            else
            {
                // --mux at any speed: the WAV span is the clip's SIMULATED length (frames x speed / fps), and at a
                // speed other than 1 an -af filter fits it to the picture (--mux-retime).
                string? mux = request.MuxPath;
                string? filter = mux is null ? null : MuxRetimes.Filter(request.MuxRetime, clock.Speed, AudioFormat.SampleRate);
                if (mux is not null && Math.Abs(clock.Speed - 1.0) > 1e-12)
                {
                    string how = filter is null ? "(the audio keeps its own speed, for the editor)" : "(-af " + filter + ")";
                    notice(string.Create(
                        CultureInfo.InvariantCulture,
                        $"--mux at speed {clock.Speed}: --mux-retime {request.MuxRetime.ToString().ToLowerInvariant()} {how}"));
                }

                IReadOnlyList<string> arguments = FfmpegPipeSink.Arguments(
                    options.Width, options.Height, clock.Fps, mux is null ? null : Path.GetFullPath(mux),
                    clock.FromSeconds, frameCount / clock.Fps * clock.Speed, FfmpegPipeSink.SplitArguments(pipe), filter);
                if (FfmpegPipeSink.TryStart(ffmpeg, arguments, out string? reason, request.WorkingDirectory) is { } sink)
                {
                    return sink;
                }

                notice($"{reason} - writing the PNG sequence instead (tier A).");
            }
        }

        return new PngSequenceSink(request.OutputDirectory, threads);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Whether a settings-shaped file names a row at all (a parse failure is the store's to report).</summary>
    private static bool ProfileNames(string path, string row)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(row, out _);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return false;
        }
    }
}
