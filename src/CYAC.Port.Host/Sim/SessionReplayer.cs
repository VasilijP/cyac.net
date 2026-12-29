using System.Globalization;
using System.Runtime.InteropServices;
using CYAC.Port.Core.Sim;
using CYAC.Port.Core.Sim.Flight.Float;
using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// Drives a <see cref="FlightSession"/> from a recorded session log (<c>--replay-log</c>) and verifies it
/// against the log's checkpoint chain.
/// </summary>
/// <remarks>
/// <para>
/// ONE stepping implementation: the replayer never steps anything itself.  <see cref="FlightSession.Step"/>
/// consults it at the top of every mission step, and it applies that step's recorded inputs through the
/// SAME doors the live host uses — <see cref="MissionSession.QueueKey"/>,
/// <see cref="MissionSession.SelectNextWeapon"/>, <see cref="FlightSession.ApplyThrottlePercent"/>,
/// <see cref="FlightSession.EjectRequested"/>, <see cref="MissionSession.CycleNavWaypoint"/>, the engine
/// driver's <see cref="FlightKernelDriver.Request"/> — and supplies the recorded stick words and trigger in
/// place of the keyboard stick.  The headless door loops <see cref="FlightSession.Step"/>; <c>--watch</c>
/// lets the normal window's <see cref="FlightSession.Advance"/> pace the very same steps.
/// </para>
/// <para>
/// A divergence is reported at the FIRST checkpoint whose <see cref="Core.Sim.Recording.SessionStateHash"/>
/// differs.  One after a <c>free-float</c> segment has started is PLATFORM-DEPENDENT (that engine uses
/// <c>System.Math</c>) and is a warning unless the replay is strict.
/// </para>
/// </remarks>
public sealed class SessionReplayer : ISessionPlayback
{
    private readonly IReadOnlyList<InputEvent> _events;
    private readonly Dictionary<uint, InputLogCheckpoint> _checkpoints;
    private readonly IReadOnlyList<(uint FromStep, ActiveKernel Kernel)> _segments;
    private readonly IReadOnlyList<ViewInputEvent> _views;
    private readonly IReadOnlyList<ZoomInputEvent> _zooms;
    private int _next;
    private int _nextView;
    private int _nextZoom;
    private bool _trigger;

    /// <summary>Creates a replayer over a session log.</summary>
    /// <param name="log">The log (<see cref="InputLogHeader.Session"/> set).</param>
    /// <param name="strict">Fail on a free-float divergence too.</param>
    public SessionReplayer(InputLog log, bool strict)
    {
        ArgumentNullException.ThrowIfNull(log);
        Log = log;
        Strict = strict;
        _events = log.Events;
        _checkpoints = log.Checkpoints.GroupBy(c => c.Step).ToDictionary(g => g.Key, g => g.First());
        _segments = log.KernelSegments();
        _views = log.Views();
        _zooms = log.Zooms();
        StepCount = log.Header.StepCount
                    ?? Math.Max(
                        (log.LastEventStep ?? 0) + 1,
                        log.Checkpoints.Count == 0 ? 0 : log.Checkpoints[^1].Step);
        InitialKernel = log.Header.InitialKernel ?? ActiveKernel.Classic;
    }

    /// <summary>This host's runtime identifier, as a recording stamps it.</summary>
    public static string CurrentPlatform => RuntimeInformation.RuntimeIdentifier;

    /// <summary>The log.</summary>
    public InputLog Log { get; }

    /// <summary>Whether a platform-dependent divergence fails the replay.</summary>
    public bool Strict { get; }

    /// <summary>How many steps the log covers.</summary>
    public uint StepCount { get; }

    /// <summary>The engine the log starts in.</summary>
    public ActiveKernel InitialKernel { get; }

    /// <summary>
    /// The replay is paced by an EXTERNAL output clock (the offline movie loop): while set,
    /// <see cref="FlightSession.Advance"/> runs no step and banks no time, and the host positions the session
    /// itself with <see cref="FlightSession.SeekReplay"/>.
    /// </summary>
    public bool ExternalClock { get; set; }

    /// <summary>The stick words in effect.</summary>
    public (short X, short Y) Stick { get; private set; }

    /// <summary>How many checkpoints matched.</summary>
    public int CheckpointsMatched { get; private set; }

    /// <summary>How many checkpoints differed.</summary>
    public int CheckpointsDiverged { get; private set; }

    /// <summary>The first divergence, or null.</summary>
    public ReplayDivergence? FirstDivergence { get; private set; }

    /// <summary>Whether the final state hash matched; null until the last step ran or when the log has none.</summary>
    public bool? FinalMatched { get; private set; }

    /// <summary>True once the log's last step has run.</summary>
    public bool Finished { get; private set; }

    /// <summary>True when the replay FAILED: a divergence that is not a (non-strict) free-float warning.</summary>
    public bool Failed => FirstDivergence is { } d && (!d.PlatformDependent || Strict);

    /// <summary>
    /// Applies the recorded inputs of <paramref name="step"/> — called by <see cref="FlightSession"/> at the
    /// top of the step, before the eject arm, the cheats and the frame itself.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="mission">Its mission.</param>
    /// <param name="step">The step about to run.</param>
    public void ApplyStepTop(FlightSession session, MissionSession mission, uint step)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(mission);
        if (step == 0 && InitialKernel != ActiveKernel.Classic)
        {
            session.Kernel.Request(InitialKernel);
        }

        session.EjectRequested = false;
        while (_next < _events.Count && _events[_next].Step < step)
        {
            _next++;
        }

        for (; _next < _events.Count && _events[_next].Step == step; _next++)
        {
            switch (_events[_next])
            {
                case StickInputEvent stick:
                    Stick = (stick.X, stick.Y);
                    break;
                case CookedKeyInputEvent key:
                    mission.QueueKey(key.Key);
                    break;
                case KernelSwitchInputEvent kernel:
                    session.Kernel.Request(kernel.To);
                    break;
                case ControlInputEvent { Kind: ControlKind.Trigger } trigger:
                    _trigger = trigger.Value != 0;
                    break;
                case ControlInputEvent { Kind: ControlKind.Weapon } weapon:
                    if (weapon.Value < 0)
                    {
                        mission.SelectPreviousWeapon();
                    }
                    else
                    {
                        mission.SelectNextWeapon();
                    }

                    break;
                case ControlInputEvent { Kind: ControlKind.Throttle } throttle:
                    session.ApplyThrottlePercent(throttle.Value);
                    break;
                case ControlInputEvent { Kind: ControlKind.Eject }:
                    session.EjectRequested = true;
                    break;
                case ControlInputEvent { Kind: ControlKind.Nav } nav:
                    mission.CycleNavWaypoint(nav.Value);
                    break;
                case ControlInputEvent { Kind: ControlKind.Gunnery } gunnery:
                    // PRECISE GUNNERY — the recorded law switch, through the session's own door.
                    session.ApplyGunneryMode(gunnery.Value != 0
                        ? Core.Sim.Gunnery.GunneryMode.Precise
                        : Core.Sim.Gunnery.GunneryMode.Classic);
                    break;
                case ControlInputEvent { Kind: ControlKind.BulletRadius } radius:
                    mission.SetGunneryKnobs(mission.GunneryKnobs with { BulletRadiusMilliFeet = radius.Value });
                    break;
                case ControlInputEvent { Kind: ControlKind.BulletPower } power:
                    mission.SetGunneryKnobs(mission.GunneryKnobs with { BulletPowerPermille = power.Value });
                    break;
                case ControlInputEvent { Kind: ControlKind.ArmourKappa } kappa:
                    mission.SetGunneryKnobs(mission.GunneryKnobs with { ArmourKappaMilli = kappa.Value });
                    break;
                case ControlInputEvent { Kind: ControlKind.AiAimSigma } sigma:
                    // One level of the σ_AI table, through the session's own door.
                    mission.SetGunneryKnobs(mission.GunneryKnobs with { AiAimSigmaMilliMrad = mission.GunneryKnobs.AiAimSigmaMilliMrad.Apply(sigma.Value) });
                    break;
                case ControlInputEvent { Kind: ControlKind.AiLeadFraction } lead:
                    // One level of the λ table, through the session's own door.
                    mission.SetGunneryKnobs(mission.GunneryKnobs with { AiLeadFractionMilli = mission.GunneryKnobs.AiLeadFractionMilli.Apply(lead.Value) });
                    break;
                case ControlInputEvent { Kind: ControlKind.GunneryRegion } region:
                    // One hit-region knob, through the session's own door.
                    mission.SetGunneryRegionKnobs(mission.GunneryRegionKnobs.Apply(region.Value));
                    break;
                case ControlInputEvent { Kind: ControlKind.AiAmmoFactor } factor:
                    // The AI ammunition factor, through the session's own door.
                    mission.SetAiAmmoFactor(factor.Value);
                    break;
                case ControlInputEvent { Kind: ControlKind.PropToughness } toughness:
                    // The prop-era toughness, through the session's own door.
                    mission.SetPropToughness(toughness.Value);
                    break;
                case ControlInputEvent { Kind: ControlKind.CollisionScenery } scenery:
                    // The collision-scenery knob, through the session's own door.
                    mission.SetSceneryCollisions(scenery.Value != 0);
                    break;
                case ControlInputEvent { Kind: ControlKind.CollisionAiAi } aiAi:
                    // The collision-ai-ai knob, through the session's own door.
                    mission.SetAiAiCollisions(aiAi.Value != 0);
                    break;
                case ControlInputEvent { Kind: ControlKind.ModelScale } scale:
                    // The model scale, through the session's own door.
                    mission.SetModelScale(scale.Value);
                    break;
                default:
                    // Device-level events (raw scancodes, joystick counts, the mouse) come from an emulator
                    // import, not a port session; they have no door here.  A View event is presentation only
                    // and deliberately has none either (TakeViewChange hands it to --watch).
                    break;
            }
        }

        mission.Trigger = _trigger;
    }

    /// <summary>
    /// The recorded view to switch to now that <paramref name="stepsRun"/> steps have run: the newest
    /// <see cref="ViewInputEvent"/> stamped at or before it that has not been handed out yet, or null when no
    /// new one was passed (so a view key the watcher pressed holds until the next recorded change).
    /// Presentation only — <c>--watch</c> follows the pilot's own views with it.
    /// </summary>
    /// <param name="stepsRun">The session's step count.</param>
    /// <returns>The view id, or null.</returns>
    public int? TakeViewChange(uint stepsRun)
    {
        int? view = null;
        for (; _nextView < _views.Count && _views[_nextView].Step <= stepsRun; _nextView++)
        {
            view = _views[_nextView].View;
        }

        return view;
    }

    /// <summary>
    /// The recorded zoom level to switch to now that <paramref name="stepsRun"/> steps have run, or null when
    /// no new <see cref="ZoomInputEvent"/> was passed — <see cref="TakeViewChange"/>'s rule, for the zoom.
    /// Presentation only.
    /// </summary>
    /// <param name="stepsRun">The session's step count.</param>
    /// <returns>The zoom level (7..12), or null.</returns>
    public int? TakeZoomChange(uint stepsRun)
    {
        int? level = null;
        for (; _nextZoom < _zooms.Count && _zooms[_nextZoom].Step <= stepsRun; _nextZoom++)
        {
            level = _zooms[_nextZoom].Level;
        }

        return level;
    }

    /// <summary>Checks the state hash at the top of <paramref name="step"/> against the log's checkpoint, if it has one.</summary>
    /// <param name="step">The step.</param>
    /// <param name="hash">The replay's <see cref="Core.Sim.Recording.SessionStateHash"/>.</param>
    public void Verify(uint step, string hash)
    {
        if (!_checkpoints.TryGetValue(step, out InputLogCheckpoint? checkpoint) || checkpoint.SimStateHash is not { } expected)
        {
            return;
        }

        Compare(step, expected, hash);
    }

    /// <summary>Checks the state after the last step against the log's final hash.</summary>
    /// <param name="hash">The replay's hash.</param>
    public void VerifyFinal(string hash)
    {
        Finished = true;
        if (Log.Header.Session?.FinalStateHash is not { } expected)
        {
            return;
        }

        FinalMatched = Compare(StepCount, expected, hash);
    }

    /// <summary>One line: the verdict, with the first divergence when there is one.</summary>
    public string Verdict()
    {
        string final = FinalMatched switch
        {
            true => "final state MATCHES",
            false => "final state DIFFERS",
            null => Finished ? "no final hash in the log" : "not finished",
        };
        string head = string.Create(
            CultureInfo.InvariantCulture,
            $"{StepCount:N0} steps, {CheckpointsMatched} checkpoint(s) matched, {CheckpointsDiverged} diverged, {final}");
        if (FirstDivergence is not { } d)
        {
            return "REPLAY EXACT — " + head;
        }

        return (Failed ? "REPLAY DIVERGED — " : "REPLAY WARNING — ") + head + ". " + d.Message;
    }

    private bool Compare(uint step, string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal))
        {
            CheckpointsMatched++;
            return true;
        }

        CheckpointsDiverged++;
        if (FirstDivergence is null)
        {
            // A checkpoint at the top of `step` covers steps 0..step-1: a free-float segment that began
            // before it can explain the divergence on another platform.
            (uint FromStep, ActiveKernel Kernel)? free = _segments
                .Where(s => s.Kernel == ActiveKernel.FreeFloat && s.FromStep < step)
                .Select(s => ((uint, ActiveKernel)?)s)
                .FirstOrDefault();
            string recorded = Log.Header.Session?.HostPlatform ?? "(unknown platform)";
            string message = string.Create(
                CultureInfo.InvariantCulture,
                $"first divergent checkpoint: step {step:N0} (expected {expected}, got {actual})");
            if (free is { } segment)
            {
                string era = Log.Header.FloatKernel?.FreeEra ?? FloatKernelEra.FreeFloatV1;
                message += string.Create(
                    CultureInfo.InvariantCulture,
                    $"; the sortie flew a {era} segment from step {segment.FromStep:N0}, which is exact per platform only — recorded on {recorded}, replayed on {CurrentPlatform}")
                    + (Strict ? " (--strict: a failure)" : " (a warning; --strict makes it a failure)");
            }

            FirstDivergence = new ReplayDivergence(step, expected, actual, free is not null, message);
        }

        return false;
    }
}

/// <summary>The first checkpoint a replay did not reproduce.</summary>
/// <param name="Step">The checkpoint's step.</param>
/// <param name="Expected">The recorded hash.</param>
/// <param name="Actual">The replay's hash.</param>
/// <param name="PlatformDependent">A free-float segment precedes it (a warning unless strict).</param>
/// <param name="Message">The readable one-line description.</param>
public sealed record ReplayDivergence(uint Step, string Expected, string Actual, bool PlatformDependent, string Message);
