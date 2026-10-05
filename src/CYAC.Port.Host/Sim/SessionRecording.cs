using System.Diagnostics;
using System.Globalization;
using CYAC.Port.Core.Sim;
using CYAC.Port.Core.Sim.Recording;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// The SESSION FLIGHT RECORDER's file half: one sortie's <see cref="SessionInputRecorder"/> and the
/// <c>&lt;home&gt;/recordings/session_&lt;yyyyMMdd_HHmmss&gt;.cyaclog</c> it is written to.
/// </summary>
/// <remarks>
/// <para>
/// <b>Format.</b>  The <see cref="InputLog"/> JSON document of <see cref="InputLogCodec"/>, gzip-compressed
/// (<see cref="InputLogCodec.ToGzipBytes"/>); the reader also accepts plain JSON.
/// </para>
/// <para>
/// <b>Flushing.</b> At every checkpoint (every <see cref="FlightSession.CheckpointInterval"/> steps = 5 s)
/// the recorder's contents are COPIED on the simulation thread (a reference-array copy) and the whole
/// document is serialised, compressed and written on a worker thread to <c>&lt;file&gt;.tmp</c>, then
/// renamed over the file — a crash loses at most five seconds and never leaves a half-written file.  At
/// most one write is in flight; a checkpoint that finds one still running skips its flush (the next one
/// catches up).  The sortie's end (<see cref="Close"/>: session end, restart, window close, process exit)
/// writes the final document synchronously.  Should the whole-document rewrite ever show in frame time, an
/// append-only line format (one event per line, a header line, checkpoint lines) can replace it behind the
/// same reader.
/// </para>
/// <para>
/// <b>Guards (a player's recordings are never deleted).</b> Above <see cref="RawCapBytes"/> of
/// JSON the recording of THIS sortie stops: what was written stays, a notice says so.  A folder above
/// <see cref="FolderWarnBytes"/> is only warned about — nothing is ever pruned.
/// </para>
/// </remarks>
public sealed class SessionRecording
{
    /// <summary>The raw (uncompressed JSON) size above which a sortie's recording stops: 64 MB.</summary>
    public const long RawCapBytes = 64L * 1024 * 1024;

    /// <summary>The recordings-folder size above which the start of a recording warns: 256 MB.</summary>
    public const long FolderWarnBytes = 256L * 1024 * 1024;

    /// <summary>The file extension.</summary>
    public const string Extension = ".cyaclog";

    private readonly FlightSession _session;
    private readonly InputLogSession _identity;
    private readonly object _gate = new();
    private readonly List<string> _notices = [];
    private readonly List<string> _log = [];
    private readonly EventHandler _onExit;
    private readonly UnhandledExceptionEventHandler _onCrash;
    private Task? _inFlight;
    private volatile bool _capReached;

    private SessionRecording(FlightSession session, InputLogSession identity, string path)
    {
        _session = session;
        _identity = identity;
        FilePath = path;
        _onExit = (_, _) => Close("process exit");
        _onCrash = (_, _) => Close("crash");
    }

    /// <summary>The recording's file.</summary>
    public string FilePath { get; }

    /// <summary>The raw-size cap in force (<see cref="RawCapBytes"/>, or lower).</summary>
    internal long RawCap { get; set; } = RawCapBytes;

    /// <summary>The in-memory recorder (the mission's input tap).</summary>
    public SessionInputRecorder Recorder { get; } = new();

    /// <summary>How many times the file has been written.</summary>
    public int Writes { get; private set; }

    /// <summary>How many checkpoint flushes were skipped because a write was still running.</summary>
    public int SkippedFlushes { get; private set; }

    /// <summary>The last write's uncompressed JSON size.</summary>
    public long LastRawBytes { get; private set; }

    /// <summary>The last write's file size.</summary>
    public long LastFileBytes { get; private set; }

    /// <summary>The last write's serialise + compress + write time, milliseconds (worker thread).</summary>
    public double LastWriteMilliseconds { get; private set; }

    /// <summary>The longest write so far, milliseconds.</summary>
    public double WorstWriteMilliseconds { get; private set; }

    /// <summary>Why recording stopped early (the size cap), or null.</summary>
    public string? StopReason { get; private set; }

    /// <summary>True once <see cref="Close"/> has run.</summary>
    public bool Closed { get; private set; }

    /// <summary>What the recording has said (start, stop, close), for the console.</summary>
    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_gate)
            {
                return [.. _log];
            }
        }
    }

    /// <summary>The recordings folder's total <c>.cyaclog</c> size, or 0 when it does not exist.</summary>
    /// <param name="directory">The folder.</param>
    public static long FolderBytes(string directory) =>
        Directory.Exists(directory)
            ? new DirectoryInfo(directory).EnumerateFiles("*" + Extension).Sum(f => f.Length)
            : 0;

    /// <summary>
    /// Starts recording a sortie: attaches the recorder to <paramref name="session"/> and picks the file.
    /// Nothing is written until the first checkpoint (a sortie closed before it leaves no file).
    /// </summary>
    /// <param name="session">The sortie (mission-backed).</param>
    /// <param name="identity">Which sortie it is (the per-run knobs are re-read from the session at each write).</param>
    /// <param name="directory">The recordings folder; created if absent.</param>
    /// <param name="startedLocal">The local start time the file is named after.</param>
    public static SessionRecording Start(
        FlightSession session, InputLogSession identity, string directory, DateTime startedLocal)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (session.Mission is null)
        {
            throw new InvalidOperationException("only a mission-backed sortie can be recorded.");
        }

        Directory.CreateDirectory(directory);
        string stem = "session_" + startedLocal.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string path = Path.Combine(directory, stem + Extension);
        for (int n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(directory, stem + "_" + n.ToString(CultureInfo.InvariantCulture) + Extension);
        }

        SessionRecording recording = new SessionRecording(
            session,
            identity with { RecordedUtc = startedLocal.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
            path);
        session.Recording = recording;
        AppDomain.CurrentDomain.ProcessExit += recording._onExit;
        AppDomain.CurrentDomain.UnhandledException += recording._onCrash;
        recording.Say($"recording: {path}");

        long folder = FolderBytes(directory);
        if (folder > FolderWarnBytes)
        {
            recording.Notice(string.Create(
                CultureInfo.InvariantCulture,
                $"recordings folder holds {folder / (1024.0 * 1024.0):F0} MB (> {FolderWarnBytes >> 20} MB) - nothing is deleted; tidy {directory} yourself"));
        }

        return recording;
    }

    /// <summary>The next notice for the screen (size cap, folder warning), or null.</summary>
    public string? TakeNotice()
    {
        lock (_gate)
        {
            if (_notices.Count == 0)
            {
                return null;
            }

            string text = _notices[0];
            _notices.RemoveAt(0);
            return text;
        }
    }

    /// <summary>
    /// A checkpoint at the top of <paramref name="step"/> (called by <see cref="FlightSession"/>): records
    /// it and flushes the file in the background.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="step">The step.</param>
    /// <param name="hash">The state hash at this moment.</param>
    internal void OnCheckpoint(FlightSession session, uint step, string hash)
    {
        if (Closed || Recorder.Stopped)
        {
            return;
        }

        if (_capReached)
        {
            // The last write crossed the cap: that file stays exactly as written.
            Recorder.Stopped = true;
            StopReason = string.Create(
                CultureInfo.InvariantCulture,
                $"size cap: {LastRawBytes / (1024.0 * 1024.0):F2} MB of JSON > {RawCap / (1024.0 * 1024.0):F2} MB");
            Notice($"RECORDING STOPPED ({StopReason}) - kept {Path.GetFileName(FilePath)}");
            return;
        }

        Recorder.Checkpoint(step, session.Clock.Snapshot(), session.StreamsSnapshot(), hash);
        if (_inFlight is { IsCompleted: false })
        {
            SkippedFlushes++;
            return;
        }

        SessionRecordingSnapshot snapshot = Recorder.Snapshot(step, Header(hash, "in progress (last checkpoint)"));
        _inFlight = Task.Run(() => Write(snapshot));
    }

    /// <summary>
    /// Ends the recording: waits for a running write, then writes the final document (final state hash,
    /// end reason) and detaches from the session.  Idempotent; a sortie that never ran a step leaves no file.
    /// </summary>
    /// <param name="reason">Why the sortie ended (<c>session end</c>, <c>restart</c>, …).</param>
    public void Close(string reason)
    {
        lock (_gate)
        {
            if (Closed)
            {
                return;
            }

            Closed = true;
        }

        AppDomain.CurrentDomain.ProcessExit -= _onExit;
        AppDomain.CurrentDomain.UnhandledException -= _onCrash;
        try
        {
            _inFlight?.Wait();
        }
        catch (AggregateException error)
        {
            Say($"recording: a background write failed: {error.InnerException?.Message}");
        }

        if (_session.Mission is { } mission)
        {
            mission.InputTap = null;
            if (!Recorder.Stopped && !_capReached && _session.StepsRun > 0)
            {
                string hash = SessionStateHash.Compute(mission, _session.StepsRun);
                Write(Recorder.Snapshot((uint)_session.StepsRun, Header(hash, reason)));
            }
        }

        Recorder.Stopped = true;
        Say(File.Exists(FilePath)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"recording closed ({reason}): {FilePath} - {_session.StepsRun:N0} steps, {Recorder.EventCount:N0} events, {LastFileBytes / 1024.0:F0} KB ({LastRawBytes / 1024.0:F0} KB JSON), {Writes} write(s), worst {WorstWriteMilliseconds:F1} ms")
            : $"recording closed ({reason}): no step ran, no file written");
    }

    /// <summary>The header of a write: the identity plus the per-run knobs as the session carries them now.</summary>
    /// <param name="finalHash">The state hash at the snapshot's last step.</param>
    /// <param name="reason">The end reason (or the in-progress marker).</param>
    private InputLogHeader Header(string finalHash, string reason)
    {
        MissionSession? mission = _session.Mission;
        PlayerFate? fate = _session.Fate;
        return new InputLogHeader
        {
            Random = new RandomStreamsConfig { MasterSeed = FlightSession.SessionSeed },
            Notes = _session.SeedDescription,
            Session = _identity with
            {
                Fate = fate is null ? "none" : fate.Passive ? "passive" : "on",
                FateHoldSeconds = fate?.HoldSeconds ?? 0,
                AiSleepCapSeconds = mission?.Context.Node.SleepCapSeconds ?? -1,
                AdmitterColdStart = mission?.Context.Lifecycle.AdmitterColdStart ?? false,
                AiDtCarry = mission?.Context.Node.Geometry.DtCarry.Enabled ?? false,
                FoeHitPoints = _session.CheatEnemyHitPoints,
                PlayerDeathAtSeconds = _session.CheatDeathAtSeconds,
                DebriefAtSeconds = _session.CheatDebriefAtSeconds,
                MissionKills = _session.CheatMissionKills,
                FinalStateHash = finalHash,
                EndReason = reason,
                Kills = mission?.Hits.Kills,   // For the recordings list (never read by a replay)
            },
        };
    }

    private void Write(SessionRecordingSnapshot snapshot)
    {
        Stopwatch clock = Stopwatch.StartNew();
        byte[] bytes = InputLogCodec.ToGzipBytes(snapshot.ToLog(), out long raw);
        string temporary = FilePath + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A recording must never take the game down: say so and keep flying.
            Say($"recording: could not write {FilePath}: {error.Message}");
            return;
        }

        clock.Stop();
        lock (_gate)
        {
            Writes++;
            LastRawBytes = raw;
            LastFileBytes = bytes.Length;
            LastWriteMilliseconds = clock.Elapsed.TotalMilliseconds;
            WorstWriteMilliseconds = Math.Max(WorstWriteMilliseconds, LastWriteMilliseconds);
        }

        if (raw > RawCap)
        {
            _capReached = true;
        }
    }

    private void Notice(string text)
    {
        lock (_gate)
        {
            _notices.Add(text);
        }

        Say(text);
    }

    private void Say(string text)
    {
        lock (_gate)
        {
            _log.Add(text);
        }

        Console.WriteLine("   " + text);
    }
}
