using System.Globalization;
using CYAC.Port.Host.Sim;

namespace CYAC.Port.Host.Movie;

/// <summary>
/// What the recordings browser needs from the run: where the recordings are, where a take goes, and the two
/// workers (a render, an events scan).  Built by <c>Program.ReplayServicesFor</c>.
/// </summary>
public sealed class ReplayServices
{
    /// <summary>The recordings folder (<see cref="SessionLogs.RecordingDirectory"/>).</summary>
    public required string RecordingsDirectory { get; init; }

    /// <summary>The home folder (<c>&lt;home&gt;/movies</c> is where a take goes by default).</summary>
    public required string HomeDirectory { get; init; }

    /// <summary>The live <c>settings.json</c> a render reads (never writes) when no profile is picked.</summary>
    public string? LiveSettingsPath { get; init; }

    /// <summary>The settings profiles a render can pick (<c>profiles/*.json</c> under the home directory), full paths.</summary>
    public IReadOnlyList<string> Profiles { get; init; } = [];

    /// <summary>Whether ffmpeg is on the PATH (the MP4 output needs it).</summary>
    public bool FfmpegAvailable { get; init; }

    /// <summary>Starts a render on a worker (<see cref="ReplayRenderJob.Start"/>), or null when the run cannot render.</summary>
    public Func<ReplayRenderPlan, ReplayRenderJob>? StartRender { get; init; }

    /// <summary>
    /// Replays a recording headless on a worker and returns its <see cref="SortieEvents"/> timeline (and its replay
    /// verdict), or null when the run cannot scan.
    /// </summary>
    public Func<string, CancellationToken, (IReadOnlyList<SortieEvent> Events, string Verdict)>? ScanEvents { get; init; }

    /// <summary>The profiles in a folder (<c>*.json</c>, sorted), or none when it does not exist.</summary>
    /// <param name="directory">The folder.</param>
    public static IReadOnlyList<string> ProfilesIn(string? directory) =>
        directory is not null && Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)]
            : [];
}

/// <summary>Which page of the recordings browser is up.</summary>
public enum ReplayBrowserPage
{
    /// <summary>The recordings, newest first.</summary>
    List,

    /// <summary>The Render… choices for the selected recording.</summary>
    Render,

    /// <summary>A render's progress (and its cancel).</summary>
    Rendering,

    /// <summary>The events timeline of the selected recording.</summary>
    Events,

    /// <summary>"Delete this recording?" — nothing is deleted without it.</summary>
    ConfirmDelete,
}

/// <summary>
/// THE RECORDINGS BROWSER, window-free: the list of <c>&lt;home&gt;/recordings/*.cyaclog</c> newest first, the
/// selection, the Render… choices and the <see cref="ReplayRenderPlan"/> they build, the render job, the events
/// timeline, and Delete behind a confirmation.  The main menu's REVIEW FILM screen
/// (<see cref="FrontEnd.ReviewFilmScreen"/>) draws it and maps keys and clicks onto it.
/// </summary>
/// <remarks>
/// <para>
/// The player may delete a recording BY HAND (<see cref="RequestDelete"/> / <see cref="ConfirmDelete"/>), and only
/// after answering the confirmation.  Nothing is ever deleted automatically: the recorder never rotates, caps or
/// prunes the folder.
/// </para>
/// <para>
/// One browser lives as long as the front end (<see cref="FrontEnd.FrontEnd"/> keeps it), so a render started here
/// keeps running, and keeps its status line, when the player leaves the screen and comes back.
/// </para>
/// </remarks>
public sealed class ReplayBrowser
{
    /// <summary>Seconds of lead-in and lead-out an event's Render… gets.</summary>
    public const double EventMarginSeconds = 5.0;

    /// <summary>The Render… page's rows, top to bottom.</summary>
    public static readonly IReadOnlyList<string> RenderRows =
        ["Camera", "Frame rate", "Speed", "From", "To", "Size", "Profile", "Output", "Folder"];

    private readonly ReplayServices _services;
    private readonly Dictionary<string, (IReadOnlyList<SortieEvent> Events, string Verdict)> _scanned = new(StringComparer.Ordinal);
    private IReadOnlyList<ReplayEntry> _entries = [];
    private int _selected;
    private int _row;
    private int _eventCursor;
    private ReplayRenderChoices _choices;
    private ReplayRenderJob? _job;
    private string? _jobPath;
    private Task<(IReadOnlyList<SortieEvent> Events, string Verdict)>? _scan;
    private string? _scanPath;
    private CancellationTokenSource? _scanCancel;

    /// <summary>Builds the browser over the run's services; call <see cref="Refresh"/> to read the folder.</summary>
    /// <param name="services">Where the recordings are and what the run can do with them.</param>
    public ReplayBrowser(ReplayServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>The run's services.</summary>
    public ReplayServices Services => _services;

    /// <summary>Which page is up.</summary>
    public ReplayBrowserPage Page { get; private set; }

    /// <summary>The recordings, newest first (<see cref="ReplayCatalog.Scan"/>), with a scanned kill count filled in.</summary>
    public IReadOnlyList<ReplayEntry> Entries => _entries;

    /// <summary>The highlighted recording's index (0 when the list is empty).</summary>
    public int Selected => _selected;

    /// <summary>The highlighted recording, or null when the folder has none.</summary>
    public ReplayEntry? Current => _selected >= 0 && _selected < _entries.Count ? _entries[_selected] : null;

    /// <summary>The highlighted row of the Render… page.</summary>
    public int RenderRow => _row;

    /// <summary>The Render… page's choices.</summary>
    public ReplayRenderChoices Choices => _choices;

    /// <summary>The render started here (running or finished), or null.</summary>
    public ReplayRenderJob? Job => _job;

    /// <summary>The recording the render started here was made from, or null.</summary>
    public string? JobRecording => _jobPath;

    /// <summary>Whether a render is running.</summary>
    public bool Rendering => _job is { Finished: false };

    /// <summary>The recording the confirmation page is about, or null.</summary>
    public ReplayEntry? PendingDelete { get; private set; }

    /// <summary>The last thing the browser did that the player should read (a deletion, a refusal), or null.</summary>
    public string? Notice { get; private set; }

    /// <summary>The highlighted line of the Events page (0 is the replay's verdict; line n is event n−1).</summary>
    public int EventCursor => _eventCursor;

    /// <summary>Whether this run can render (a worker was supplied).</summary>
    public bool CanRender => _services.StartRender is not null;

    /// <summary>Whether this run can scan a recording's events (a worker was supplied).</summary>
    public bool CanScanEvents => _services.ScanEvents is not null;

    /// <summary>
    /// Reads the folder again (newest first), keeping the highlighted recording when it is still there, and puts the
    /// list page up.
    /// </summary>
    public void Refresh()
    {
        string? keep = Current?.Path;
        _entries = [.. ReplayCatalog.Scan(_services.RecordingsDirectory).Select(WithScannedKills)];
        int again = keep is null ? -1 : IndexOf(keep);
        _selected = again >= 0 ? again : Math.Clamp(_selected, 0, Math.Max(0, _entries.Count - 1));
        Page = ReplayBrowserPage.List;
        PendingDelete = null;
    }

    /// <summary>Highlights a recording (clamped).</summary>
    /// <param name="index">The list index.</param>
    public void Select(int index) => _selected = Math.Clamp(index, 0, Math.Max(0, _entries.Count - 1));

    /// <summary>Moves the highlight (clamped at both ends — the list does not wrap, it is long and sorted).</summary>
    /// <param name="by">Rows to move; negative is up.</param>
    public void Move(int by) => Select(_selected + by);

    /// <summary>The path to watch: the highlighted recording when it can be read, else null.</summary>
    public string? WatchPath => Current is { Readable: true } entry ? entry.Path : null;

    /// <summary>Goes back one page: every page returns to the list (a running render keeps running).</summary>
    /// <returns>False when the list was already up (the screen itself should close).</returns>
    public bool Back()
    {
        if (Page == ReplayBrowserPage.List)
        {
            return false;
        }

        if (Page == ReplayBrowserPage.ConfirmDelete)
        {
            CancelDelete();
            return true;
        }

        Page = ReplayBrowserPage.List;
        return true;
    }

    // ── Render… ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Opens the Render… page for the highlighted recording (or the progress page when a render runs).</summary>
    /// <returns>True when a page opened.</returns>
    public bool OpenRender() => Current is { Readable: true } entry && OpenRender(entry, null, null);

    /// <summary>Moves the Render… page's highlighted row (wraps).</summary>
    /// <param name="by">Rows to move.</param>
    public void MoveRenderRow(int by) => _row = ((_row + by) % RenderRows.Count + RenderRows.Count) % RenderRows.Count;

    /// <summary>Highlights a Render… row.</summary>
    /// <param name="row">The row.</param>
    public void SelectRenderRow(int row) => _row = Math.Clamp(row, 0, RenderRows.Count - 1);

    /// <summary>Changes the highlighted Render… row by one step (From/To by <paramref name="seconds"/>).</summary>
    /// <param name="step">+1 or −1.</param>
    /// <param name="seconds">The From/To step: 1 s for the arrows, 10 s for PgUp/PgDn.</param>
    public void Change(int step, double seconds = 1.0)
    {
        ReplayEntry? entry = Current;
        double end = Math.Ceiling(entry?.Seconds ?? 0);
        _choices = _row switch
        {
            0 => _choices with { CameraPreset = CycleCamera(_choices.CameraPreset, step) },
            1 => _choices with { Fps = Cycle(ReplayRenderChoices.FpsSteps, _choices.Fps, step) },
            2 => _choices with { Speed = Cycle(ReplayRenderChoices.SpeedSteps, _choices.Speed, step) },
            3 => _choices with { FromSeconds = Math.Clamp(_choices.FromSeconds + (step * seconds), 0, Math.Max(0, _choices.ToSeconds - 1)) },
            4 => _choices with { ToSeconds = Math.Clamp(_choices.ToSeconds + (step * seconds), Math.Min(end, _choices.FromSeconds + 1), end) },
            5 => CycleSize(step),
            6 => _choices with { ProfilePath = CycleProfile(_choices.ProfilePath, step) },
            7 => _choices with
            {
                Output = _services.FfmpegAvailable && _choices.Output == ReplayRenderOutput.Png ? ReplayRenderOutput.Mp4 : ReplayRenderOutput.Png,
            },
            8 => _choices with { Folder = _choices.Folder == ReplayRenderFolder.Movies ? ReplayRenderFolder.BesideRecording : ReplayRenderFolder.Movies },
            _ => _choices,
        };
    }

    /// <summary>The Render… rows' values, as the page shows them.</summary>
    public IReadOnlyList<string> RenderValues =>
    [
        _choices.CameraPreset ?? "as recorded",
        string.Create(CultureInfo.InvariantCulture, $"{_choices.Fps:0.##} fps"),
        string.Create(CultureInfo.InvariantCulture, $"{_choices.Speed:0.##}x"),
        string.Create(CultureInfo.InvariantCulture, $"{ReplayEntry.Clock(_choices.FromSeconds)} ({_choices.FromSeconds:0} s)"),
        string.Create(CultureInfo.InvariantCulture, $"{ReplayEntry.Clock(_choices.ToSeconds)} ({_choices.ToSeconds:0} s)"),
        string.Create(CultureInfo.InvariantCulture, $"{_choices.Width}x{_choices.Height}"),
        _choices.ProfilePath is { } profile ? Path.GetFileNameWithoutExtension(profile) : "live settings",
        _choices.Output == ReplayRenderOutput.Mp4 ? "MP4 (ffmpeg)" : _services.FfmpegAvailable ? "PNG + WAV" : "PNG + WAV (no ffmpeg)",
        _choices.Folder == ReplayRenderFolder.Movies ? "<home>/movies" : "beside the recording",
    ];

    /// <summary>The plan the Render… page's choices make for the highlighted recording.</summary>
    /// <exception cref="InvalidOperationException">No recording is highlighted.</exception>
    public ReplayRenderPlan BuildPlan() =>
        ReplayRenderPlan.Build(
            Current ?? throw new InvalidOperationException("no recording is highlighted."),
            _choices,
            _services.HomeDirectory,
            _services.LiveSettingsPath);

    /// <summary>Starts the render on a worker and puts the progress page up.</summary>
    /// <returns>True when a render started.</returns>
    public bool StartRender()
    {
        if (Current is null || _services.StartRender is not { } start || Rendering)
        {
            return false;
        }

        _job = start(BuildPlan());
        _jobPath = Current.Path;
        Page = ReplayBrowserPage.Rendering;
        return true;
    }

    /// <summary>Cancels the running render (what was written is kept).</summary>
    public void CancelRender() => _job?.Cancel();

    // ── Events ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Opens the Events page of the highlighted recording, starting its scan on a worker when needed.</summary>
    /// <returns>True when the page opened.</returns>
    public bool OpenEvents()
    {
        if (Current is not { Readable: true } entry)
        {
            return false;
        }

        Page = ReplayBrowserPage.Events;
        _eventCursor = 0;
        if (_scanned.ContainsKey(entry.Path) || (_scan is { IsCompleted: false } && _scanPath == entry.Path))
        {
            return true;
        }

        if (_services.ScanEvents is not { } scan)
        {
            _scanned[entry.Path] = ([], "this run cannot replay recordings");
            return true;
        }

        _scanCancel?.Cancel();
        _scanCancel = new CancellationTokenSource();
        CancellationToken token = _scanCancel.Token;
        string path = entry.Path;
        _scanPath = path;
        _scan = Task.Run(() => scan(path, token));
        return true;
    }

    /// <summary>Whether the highlighted recording's events are being scanned right now.</summary>
    public bool Scanning => _scan is { IsCompleted: false } && _scanPath == Current?.Path;

    /// <summary>The highlighted recording's events as shown (hits folded into a count), or empty before the scan.</summary>
    public IReadOnlyList<SortieEvent> Events =>
        Current is { } entry && _scanned.TryGetValue(entry.Path, out (IReadOnlyList<SortieEvent> Events, string Verdict) scan)
            ? ShownEvents(scan.Events)
            : [];

    /// <summary>The Events page's lines: the replay's verdict first, then one per shown event.</summary>
    public IReadOnlyList<string> EventLines
    {
        get
        {
            PollScan();
            if (Current is not { } entry)
            {
                return [];
            }

            if (!_scanned.TryGetValue(entry.Path, out (IReadOnlyList<SortieEvent> Events, string Verdict) scan))
            {
                return [Scanning ? "replaying the sortie to find its events..." : "no scan yet"];
            }

            return [scan.Verdict, .. ShownEvents(scan.Events).Select(e => e.Line.Trim())];
        }
    }

    /// <summary>How many hits on the player the Events page folds away, or null before the scan.</summary>
    public int? FoldedHits =>
        Current is { } entry && _scanned.TryGetValue(entry.Path, out (IReadOnlyList<SortieEvent> Events, string Verdict) scan)
            ? scan.Events.Count(e => e.Kind == SortieEventKind.Hit)
            : null;

    /// <summary>Moves the Events page's highlight (clamped).</summary>
    /// <param name="by">Lines to move.</param>
    public void MoveEvent(int by) => SelectEvent(_eventCursor + by);

    /// <summary>Highlights an Events line (clamped).</summary>
    /// <param name="line">The line.</param>
    public void SelectEvent(int line) => _eventCursor = Math.Clamp(line, 0, Math.Max(0, EventLines.Count - 1));

    /// <summary>The event under the Events page's highlight, or null (the verdict line, or no scan yet).</summary>
    public SortieEvent? HighlightedEvent
    {
        get
        {
            IReadOnlyList<SortieEvent> shown = Events;
            int index = _eventCursor - 1;
            return index >= 0 && index < shown.Count ? shown[index] : null;
        }
    }

    /// <summary>Opens Render… from <see cref="EventMarginSeconds"/> before the highlighted event to as long after it.</summary>
    /// <returns>True when the page opened.</returns>
    public bool RenderAroundEvent() =>
        Current is { } entry && HighlightedEvent is { } at
        && OpenRender(entry, at.Seconds - EventMarginSeconds, at.Seconds + EventMarginSeconds);

    /// <summary>Collects a finished scan (called every frame by the screen; cheap when nothing is pending).</summary>
    public void PollScan()
    {
        if (_scan is not { IsCompleted: true } done || _scanPath is null)
        {
            return;
        }

        _scanned[_scanPath] = done.IsCompletedSuccessfully
            ? done.Result
            : ([], "the scan failed: " + (done.Exception?.InnerException?.Message ?? "cancelled"));
        _scan = null;
        _scanPath = null;
        _entries = [.. _entries.Select(WithScannedKills)];
    }

    /// <summary>Stops a running events scan (the screen closing); a running render is left alone.</summary>
    public void StopScan() => _scanCancel?.Cancel();

    // ── Delete ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Asks to delete the highlighted recording: only the confirmation page opens, nothing is deleted.</summary>
    /// <returns>True when the confirmation page opened.</returns>
    public bool RequestDelete()
    {
        if (Current is not { } entry)
        {
            return false;
        }

        if (Rendering && string.Equals(_jobPath, entry.Path, StringComparison.Ordinal))
        {
            Notice = "it is being rendered - cancel the render first";
            return false;
        }

        PendingDelete = entry;
        Page = ReplayBrowserPage.ConfirmDelete;
        return true;
    }

    /// <summary>The confirmation's "Keep": back to the list, nothing deleted.</summary>
    public void CancelDelete()
    {
        PendingDelete = null;
        Page = ReplayBrowserPage.List;
    }

    /// <summary>
    /// The confirmation's "Delete": removes the recording's file (and nothing else — a movie rendered from it stays),
    /// re-reads the folder and puts the list back with the next recording highlighted.
    /// </summary>
    /// <returns>True when the file was deleted.</returns>
    public bool ConfirmDelete()
    {
        if (Page != ReplayBrowserPage.ConfirmDelete || PendingDelete is not { } doomed)
        {
            return false;
        }

        bool deleted = false;
        try
        {
            File.Delete(doomed.Path);
            deleted = true;
            _scanned.Remove(doomed.Path);
            Notice = "deleted " + doomed.FileName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice = "cannot delete " + doomed.FileName + ": " + error.Message;
        }

        int at = _selected;
        _selected = -1;
        Refresh();
        Select(at);
        return deleted;
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

    private int IndexOf(string path)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Path, path, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private bool OpenRender(ReplayEntry entry, double? from, double? to)
    {
        if (Rendering)
        {
            Page = ReplayBrowserPage.Rendering;
            return true;
        }

        if (_services.StartRender is null)
        {
            Notice = "this run cannot render";
            return false;
        }

        _choices = ReplayRenderChoices.Default(entry, _services.FfmpegAvailable);
        if (from is { } f)
        {
            _choices = _choices with
            {
                FromSeconds = Math.Max(0, Math.Round(f)),
                ToSeconds = Math.Min(Math.Ceiling(entry.Seconds), Math.Round(to ?? entry.Seconds)),
            };
        }

        _row = 0;
        Page = ReplayBrowserPage.Render;
        return true;
    }

    private static IReadOnlyList<SortieEvent> ShownEvents(IReadOnlyList<SortieEvent> events) =>
        [.. events.Where(e => e.Kind != SortieEventKind.Hit)];

    private ReplayEntry WithScannedKills(ReplayEntry entry) =>
        entry.Kills is null && _scanned.TryGetValue(entry.Path, out (IReadOnlyList<SortieEvent> Events, string Verdict) scan)
            ? entry with { Kills = scan.Events.Count(e => e.Kind == SortieEventKind.Kill) }
            : entry;

    private static string? CycleCamera(string? current, int step)
    {
        List<string?> words = [null, .. CameraTrack.Presets.Select(p => p.Word)];
        int at = Math.Max(0, words.FindIndex(w => string.Equals(w, current, StringComparison.OrdinalIgnoreCase)));
        return words[(at + step + words.Count) % words.Count];
    }

    private static double Cycle(IReadOnlyList<double> steps, double current, int step)
    {
        int at = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            if (Math.Abs(steps[i] - current) < 1e-9)
            {
                at = i;
            }
        }

        return steps[Math.Clamp(at + step, 0, steps.Count - 1)];
    }

    private ReplayRenderChoices CycleSize(int step)
    {
        IReadOnlyList<(int Width, int Height)> sizes = ReplayRenderChoices.SizeSteps;
        int at = 0;
        for (int i = 0; i < sizes.Count; i++)
        {
            if (sizes[i].Width == _choices.Width && sizes[i].Height == _choices.Height)
            {
                at = i;
            }
        }

        (int width, int height) = sizes[Math.Clamp(at + step, 0, sizes.Count - 1)];
        return _choices with { Width = width, Height = height };
    }

    private string? CycleProfile(string? current, int step)
    {
        List<string?> profiles = [null, .. _services.Profiles];
        int at = Math.Max(0, profiles.FindIndex(p => string.Equals(p, current, StringComparison.Ordinal)));
        return profiles[(at + step + profiles.Count) % profiles.Count];
    }
}
