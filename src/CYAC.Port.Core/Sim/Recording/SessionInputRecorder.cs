using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Flight.Float;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>
/// The session flight recorder's in-memory half: collects, per SIMULATION STEP, every input the port's
/// host handed a mission session, plus the checkpoint chain, and builds an <see cref="InputLog"/> from
/// them on demand.
/// </summary>
/// <remarks>
/// <para>
/// Steps, never host frames: every event is stamped with the step it takes effect in, which is
/// <see cref="Step"/> — the host keeps it equal to its own step count (it is the NEXT step between
/// steps, the running one inside a step).  A key pressed in a host frame that ran no step is therefore
/// stamped with the step that eventually applies it, exactly as the session applies it.
/// </para>
/// <para>
/// Continuous inputs (the stick words, the trigger) are written on CHANGE only; discrete ones (keys,
/// weapon and NAV steps, eject, an effective throttle setting, an applied engine switch) every time.
/// Slots number the events of one step in the order they were applied.
/// </para>
/// <para>OBSERVATION ONLY: nothing here reads a random stream or writes simulation state.</para>
/// </remarks>
public sealed class SessionInputRecorder : IMissionInputTap
{
    private readonly List<InputEvent> _events = [];
    private readonly List<InputLogCheckpoint> _checkpoints = [];
    private uint _slotStep = uint.MaxValue;
    private int _slot;
    private short? _stickX;
    private short? _stickY;
    private bool? _trigger;
    private bool _anyFloat;
    private int? _view;
    private int _zoom = UnzoomedLevel;

    /// <summary>The zoom level a sortie starts at when nothing says otherwise, and the one no event is written for: 7, <c>ZOOM:1</c>.</summary>
    public const int UnzoomedLevel = 7;

    /// <summary>The step the next event is stamped with (kept by the host).</summary>
    public uint Step { get; set; }

    /// <summary>The kernel the recording starts in (the engine switch applied at step 0, if any).</summary>
    public ActiveKernel InitialKernel { get; private set; } = ActiveKernel.Classic;

    /// <summary>How many events have been recorded.</summary>
    public int EventCount => _events.Count;

    /// <summary>How many checkpoints have been taken.</summary>
    public int CheckpointCount => _checkpoints.Count;

    /// <summary>Whether recording has stopped (size cap, session end); a stopped recorder ignores input.</summary>
    public bool Stopped { get; set; }

    /// <inheritdoc/>
    public void OnStepTop(short stickX, short stickY, bool trigger, IReadOnlyList<CombatLadderKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (Stopped)
        {
            return;
        }

        if (_stickX != stickX || _stickY != stickY)
        {
            Add(new StickInputEvent(Step, NextSlot(), stickX, stickY));
            _stickX = stickX;
            _stickY = stickY;
        }

        if (_trigger != trigger)
        {
            // The first step always writes it, so a replay never has to assume the released state.
            Add(new ControlInputEvent(Step, NextSlot(), ControlKind.Trigger, trigger ? 1 : 0));
            _trigger = trigger;
        }

        foreach (CombatLadderKey key in keys)
        {
            Add(new CookedKeyInputEvent(Step, NextSlot(), key.CookedKey));
        }
    }

    /// <inheritdoc/>
    public void OnControl(ControlKind kind, int value)
    {
        if (!Stopped)
        {
            Add(new ControlInputEvent(Step, NextSlot(), kind, value));
        }
    }

    /// <summary>An engine switch the driver APPLIED during step <see cref="Step"/>.</summary>
    /// <param name="to">The kernel switched to.</param>
    /// <remarks>
    /// A switch applied at step 0 (the host's own "open in the chosen engine" request) is the log's
    /// <see cref="InputLogHeader.InitialKernel"/>, not an event, so a log never has a zero-length segment.
    /// </remarks>
    public void OnKernelSwitch(ActiveKernel to)
    {
        if (Stopped)
        {
            return;
        }

        _anyFloat |= to != ActiveKernel.Classic;
        if (Step == 0)
        {
            InitialKernel = to;
            return;
        }

        Add(new KernelSwitchInputEvent(Step, NextSlot(), to));
    }

    /// <summary>
    /// The view the pilot is looking through, taken by the host after each frame's view keys
    /// (<see cref="ViewInputEvent"/>).  Written only when it differs from the last one written, stamped with
    /// <see cref="Step"/> (the first step drawn through it).  PRESENTATION ONLY: nothing reads it back into the
    /// simulation.
    /// </summary>
    /// <param name="view">The view id (<c>ViewMode</c>).</param>
    public void OnView(int view)
    {
        if (Stopped || _view == view)
        {
            return;
        }

        _view = view;
        Add(new ViewInputEvent(Step, NextSlot(), view));
    }

    /// <summary>
    /// The zoom level the pilot is looking at, taken by the host beside <see cref="OnView"/>
    /// (<see cref="ZoomInputEvent"/>).  Written only when it differs from the last one written, and the
    /// recording starts at <see cref="UnzoomedLevel"/>: a sortie flown without the zoom writes none.
    /// PRESENTATION ONLY: nothing reads it back into the simulation.
    /// </summary>
    /// <param name="level">The zoom level, 7..12.</param>
    public void OnZoom(int level)
    {
        if (Stopped || _zoom == level)
        {
            return;
        }

        _zoom = level;
        Add(new ZoomInputEvent(Step, NextSlot(), level));
    }

    /// <summary>Records a checkpoint at the top of step <paramref name="step"/>.</summary>
    /// <param name="step">The step.</param>
    /// <param name="clock">The clock's state.</param>
    /// <param name="random">The random kernel's state.</param>
    /// <param name="stateHash">The <see cref="SessionStateHash"/> at this moment.</param>
    public void Checkpoint(uint step, TickClockState clock, RandomStreamsState random, string stateHash)
    {
        if (!Stopped)
        {
            _checkpoints.Add(new InputLogCheckpoint(step, clock, random, stateHash));
        }
    }

    /// <summary>
    /// A cheap copy of what has been recorded so far — the events stamped at or before
    /// <paramref name="stepCount"/> (those AT it are the between-step controls the host applied after the
    /// last step, which the final hash includes) and the checkpoints at or before it — for a writer thread to build
    /// the document from (<see cref="SessionRecordingSnapshot.ToLog"/>).
    /// </summary>
    /// <param name="stepCount">How many steps the snapshot covers.</param>
    /// <param name="header">The header (session block included) the log carries.</param>
    public SessionRecordingSnapshot Snapshot(uint stepCount, InputLogHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        int count = _events.Count;
        while (count > 0 && _events[count - 1].Step > stepCount)
        {
            count--;
        }

        InputEvent[] events = new InputEvent[count];
        _events.CopyTo(0, events, 0, count);
        InputLogCheckpoint[] checkpoints = [.. _checkpoints.Where(c => c.Step <= stepCount)];
        return new SessionRecordingSnapshot(
            header with
            {
                // Version 4 only when the pilot zoomed (InputLogHeader.ZoomRecordingFormatVersion).
                FormatVersion = Array.Exists(events, e => e is ZoomInputEvent)
                    ? InputLogHeader.ZoomRecordingFormatVersion
                    : InputLogHeader.SessionRecordingFormatVersion,
                InitialKernel = InitialKernel == ActiveKernel.Classic ? null : InitialKernel,
                FloatKernel = _anyFloat ? FloatKernelEra.Current : null,
                CombatKernel = CombatKernelEra.Current,
                StepCount = stepCount,
            },
            events,
            checkpoints);
    }

    private int NextSlot()
    {
        if (_slotStep != Step)
        {
            _slotStep = Step;
            _slot = 0;
        }

        return _slot++;
    }

    private void Add(InputEvent e) => _events.Add(e);
}

/// <summary>An immutable copy of a recording, safe to serialise off the simulation thread.</summary>
/// <param name="Header">The header.</param>
/// <param name="Events">The events, in (step, slot) order.</param>
/// <param name="Checkpoints">The checkpoints, in step order.</param>
public sealed record SessionRecordingSnapshot(
    InputLogHeader Header,
    IReadOnlyList<InputEvent> Events,
    IReadOnlyList<InputLogCheckpoint> Checkpoints)
{
    /// <summary>The input log.</summary>
    public InputLog ToLog() => new(Header, Events, Checkpoints);
}
