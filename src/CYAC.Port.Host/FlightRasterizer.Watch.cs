using CYAC.Port.Host.Sim;
using CYAC.Port.Render;

namespace CYAC.Port.Host;

/// <summary>Where a watched replay goes back to when it ends.</summary>
public enum WatchReturn
{
    // A watch opened mid-sortie by code returns to the sortie as Debrief.

    /// <summary>The sortie's own debrief overlay (direct mode's "W - watch this sortie").</summary>
    Debrief,

    /// <summary>
    /// Nothing in this rasterizer: it was opened for the replay alone (menu mode's DEBRIEFING screen, key W; the
    /// main menu's REVIEW FILM → Watch), and the shell tears it down and puts the screen it came from back
    /// (<see cref="FlightRasterizer.WatchFinished"/>).
    /// </summary>
    Shell,
}

/// <summary>
/// WATCHING A RECORDING IN THE WINDOW: the debrief's "watch last sortie" (item 1) and the main menu's Review Film →
/// Watch (<see cref="WatchReturn.Shell"/>, <c>FrontEnd/ReviewFilmScreen.cs</c>).
/// </summary>
/// <remarks>
/// <para>
/// It is the <c>--watch</c> path, in place: the replay's session (<c>Program.OpenSession</c> on a copy of the
/// run's options after <see cref="SessionLogs.ApplyReplay"/>, so its <see cref="FlightSession.Replay"/> drives every
/// step) is swapped in for the sortie being flown, which is KEPT, frozen, and swapped back when the replay ends or ESC
/// is pressed.  Everything <c>--watch</c> does follows from <see cref="FlightSession.Playback"/> being set: the
/// simulation keys are dropped (<c>FlightRasterizer.Frame</c>), the recorded views are followed, the end is
/// announced on the strip.
/// </para>
/// <para>
/// What the swap adds is what a watched replay must NOT do to the sortie behind it: it is never counted in the
/// statistics (<see cref="Stats"/> is not told), it never restarts (<c>--respawn</c> and the script words are
/// ignored), it never raises <see cref="ReturnToMenuRequested"/> (its own debrief is the recording's, not the
/// player's), and the host-side presentation state is reset both ways (<see cref="ResetForNewSession"/>, the same
/// list <see cref="Reopen"/> resets), with the sound path re-wired to whichever session is on screen.
/// </para>
/// </remarks>
public sealed partial class FlightRasterizer
{
    /// <summary>How long the ended replay's last frame (and its "REPLAY ENDED" line) stays before the watch returns.</summary>
    public const double WatchEndHoldSeconds = 3.0;

    private WatchState? _watch;
    private double _watchEndedSeconds;

    /// <summary>Whether a front-end watch is running (the session on screen is a replay).</summary>
    public bool Watching => _watch is not null;

    /// <summary>What is being watched (the recording's file name), or null.</summary>
    public string? WatchLabel => _watch?.Label;

    /// <summary>
    /// The sortie the player owns: the one flying, or — while a watch runs — the one frozen behind it.  What the shell
    /// counts and closes; <see cref="Session"/> is the one on SCREEN.
    /// </summary>
    public FlightSession LiveSession => _watch?.Live ?? _session;

    /// <summary>
    /// Set when a <see cref="WatchReturn.Shell"/> watch has ended: the shell disposes this rasterizer and puts the
    /// DEBRIEFING screen back.  Never set otherwise.
    /// </summary>
    public bool WatchFinished { get; private set; }

    /// <summary>
    /// Every watch, one line each (begin and end), for the headless summary.
    /// </summary>
    public IReadOnlyList<string> WatchLog => _watchLog;

    private readonly List<string> _watchLog = [];

    /// <summary>
    /// Opens a recording's REPLAY session (<c>Program.OpenReplaySession</c> on a copy of the run's options), or null when
    /// the run was built without one (a movie, a test).  Set by <c>Program.CreateRasterizer</c>.
    /// </summary>
    public Func<string, FlightSession>? OpenReplay { get; set; }

    /// <summary>
    /// Watches a recording in place: opens its replay and <see cref="BeginWatch"/>s it, or says on the strip why not.
    /// </summary>
    /// <param name="path">The <c>.cyaclog</c>.</param>
    /// <param name="back">Where the watch returns.</param>
    /// <returns>True when the watch began.</returns>
    public bool WatchRecording(string path, WatchReturn back)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Watching)
        {
            return false;
        }

        if (OpenReplay is not { } open)
        {
            PostNotice("THIS RUN CANNOT OPEN A REPLAY");
            return false;
        }

        FlightSession replay;
        try
        {
            replay = open(path);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            PostNotice("CANNOT WATCH: " + error.Message);
            Console.Error.WriteLine($"watch: {path}: {error.Message}");
            return false;
        }

        BeginWatch(replay, back, Path.GetFileName(path));
        return true;
    }

    /// <summary>
    /// The debrief's "watch this sortie": closes the sortie's recording (the sortie is over; its file gets its final
    /// document) and watches it, returning to the debrief.
    /// </summary>
    /// <returns>True when the watch began.</returns>
    public bool WatchLastSortie()
    {
        if (_session.Recording is not { } recording)
        {
            PostNotice("THIS SORTIE WAS NOT RECORDED (Flight > Record sorties)");
            return false;
        }

        recording.Close("sortie over - watched from the debrief");
        _session.Recording = null;
        if (!File.Exists(recording.FilePath))
        {
            PostNotice("NOTHING WAS RECORDED");
            return false;
        }

        return WatchRecording(recording.FilePath, WatchReturn.Debrief);
    }

    /// <summary>
    /// Swaps a REPLAY session onto the screen; the sortie being flown is kept, frozen, until <see cref="EndWatch"/>.
    /// </summary>
    /// <param name="replay">A session whose <see cref="FlightSession.Playback"/> drives it (<c>Program.OpenReplaySession</c>).</param>
    /// <param name="back">Where the watch returns.</param>
    /// <param name="label">What is being watched, for the strip.</param>
    /// <exception cref="InvalidOperationException">A watch is already running, or the session is not a replay.</exception>
    public void BeginWatch(FlightSession replay, WatchReturn back, string label)
    {
        ArgumentNullException.ThrowIfNull(replay);
        if (_watch is not null)
        {
            throw new InvalidOperationException("a replay is already being watched.");
        }

        if (replay.Playback is null)
        {
            throw new InvalidOperationException("BeginWatch shows a REPLAY; this session is live.");
        }

        _watch = new WatchState(back == WatchReturn.Shell ? null : _session, back, _view, label);
        _session = replay;
        ResetForNewSession();
        Audio?.NoteSessionReopen(_session);
        _replayEndAnnounced = false;
        _watchEndedSeconds = 0;
        _watchLog.Add($"watch {label} (returns to {back.ToString().ToLowerInvariant()}) at host frame {_hostFrames:N0}");
        PostNotice($"WATCHING {label} - ESC returns");
    }

    /// <summary>Ends the watch: the frozen sortie comes back on screen (or the shell is told), exactly as it was left.</summary>
    /// <param name="why">What ended it, for <see cref="WatchLog"/>.</param>
    public void EndWatch(string why)
    {
        if (_watch is not { } watch)
        {
            return;
        }

        _watch = null;
        _watchLog.Add($"watch {watch.Label} ended ({why}) at replay step {_session.StepsRun:N0}");
        if (watch.Live is not { } live)
        {
            WatchFinished = true;
            return;
        }

        _session = live;
        ResetForNewSession();
        Audio?.NoteSessionReopen(_session);
        _replayEndAnnounced = false;
        SelectView(watch.ViewBefore);
    }

    /// <summary>
    /// Called once per presented frame after the step: holds the ended replay for <see cref="WatchEndHoldSeconds"/>
    /// wall seconds (the "REPLAY ENDED" line is on the strip), then returns.
    /// </summary>
    /// <param name="secondsSinceLastFrame">The frame's wall time.</param>
    /// <param name="paused">Whether the menu froze the frame (a paused frame does not count down).</param>
    private void AdvanceWatch(double secondsSinceLastFrame, bool paused)
    {
        if (_watch is null || paused || _session.Playback is not { Finished: true })
        {
            return;
        }

        _watchEndedSeconds += Math.Max(0.0, secondsSinceLastFrame);
        if (_watchEndedSeconds >= WatchEndHoldSeconds)
        {
            EndWatch("the replay ended");
        }
    }

    /// <summary>
    /// The host-side presentation state that belongs to ONE session (the list <see cref="Reopen"/> resets): the canopy and
    /// gunsight history, the message strip, the pose smoother, the frame cache, the advisor.  The camera and the map's
    /// framing are the player's standing choice and are not reset.
    /// </summary>
    private void ResetForNewSession()
    {
        _hudState.Reset();
        _seenHudPosts = 0;
        _hudMessage = null;
        _hudMessageExpiry = 0;
        _smoother.Reset();
        _smoothedObjects = 0;
        _framePoses.Clear();
        _orphanShadows.Clear();
        _advisor?.Reset();
        _advisorWiredTo = null;
        _lastAdvisorLines = 0;
        _suppressObjectRef = 0;
    }

    /// <summary>The frozen sortie, where the watch returns, the view to restore and the label.</summary>
    private sealed record WatchState(FlightSession? Live, WatchReturn Return, ViewMode ViewBefore, string Label);
}
