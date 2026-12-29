using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Flight.Float;

namespace CYAC.Port.Core.Sim;

/// <summary>Which device an <see cref="InputEvent"/> came from.</summary>
/// <remarks>
/// The original's three device paths all converge on
/// <c>g_joystick_axis_x/y_clamped [0xE478]/[0xE47A]</c>.  The port keeps them apart in the log
/// because a replay has to reproduce the DEVICE, not the converged slot: the same axis pair can come
/// from a stick, from the numpad-as-joystick map (<c>kbd_numpad_joystick_position_set @0x01819</c>)
/// or from the mouse ISR (<c>mouse_event_dispatcher @0x2E046</c>).
/// </remarks>
public enum InputDevice
{
    /// <summary>A key transition (make or break) — the discrete, QUEUED device.</summary>
    Key = 0,

    /// <summary>A joystick position + button sample — a CONTINUOUS device, sampled once per step.</summary>
    Joystick = 1,

    /// <summary>A mouse position + button sample — continuous, sampled once per step.</summary>
    Mouse = 2,

    /// <summary>
    /// Not a device: the flight-ENGINE switch (<see cref="KernelSwitchInputEvent"/>), recorded as an
    /// input event because it changes what the simulation does from that step on.
    /// </summary>
    Kernel = 3,

    /// <summary>
    /// Not a device: the two CALIBRATED stick words the port's simulation applied at a step
    /// (<see cref="StickInputEvent"/>), after the keyboard stick, the analog stick or the test pilot
    /// produced them.  The port has no device-count stage, so a live session is recorded here, not as a
    /// <see cref="Joystick"/> sample.
    /// </summary>
    Stick = 4,

    /// <summary>
    /// A COOKED key word queued on the combat kernel's key ladder (<see cref="CookedKeyInputEvent"/>):
    /// what the port's host hands the simulation, after translation.
    /// </summary>
    CookedKey = 5,

    /// <summary>
    /// A port control that reaches the simulation outside the key ladder (<see cref="ControlInputEvent"/>):
    /// the trigger, the weapon selector, the absolute throttle, eject, NAV and the gunnery knobs.
    /// </summary>
    Control = 6,

    /// <summary>
    /// Not an input at all: the VIEW the pilot was looking through from a step on
    /// (<see cref="ViewInputEvent"/>).  Presentation only — a replay never applies it to the simulation; it is
    /// the movie's default camera track and what <c>--watch</c> follows.
    /// </summary>
    View = 7,

    /// <summary>
    /// Not an input either: the ZOOM LEVEL the pilot was looking at from a step on
    /// (<see cref="ZoomInputEvent"/>).  PRESENTATION ONLY, like <see cref="View"/>.
    /// </summary>
    Zoom = 8,
}

/// <summary>Which control a <see cref="ControlInputEvent"/> carries.</summary>
public enum ControlKind
{
    /// <summary>The FIRE control's held state (<c>[0x32ED]</c>): value 1 held, 0 released — written on change.</summary>
    Trigger = 0,

    /// <summary>One weapon-selector step: value −1 (previous) or +1 (next).</summary>
    Weapon = 1,

    /// <summary>An absolute throttle setting 0..100 that CHANGED the throttle target or the afterburner bit.</summary>
    Throttle = 2,

    /// <summary>The pilot's Shift-E, consumed by the eject arm at this step (value unused, 1).</summary>
    Eject = 3,

    /// <summary>One NAV waypoint cycle (<c>MissionSession.CycleNavWaypoint</c>): value +1 next, −1 previous.</summary>
    Nav = 4,

    /// <summary>
    /// The gunnery law switched between steps (<c>MissionSession.SetPreciseGunnery</c>): value 0 classic, 1 precise.
    /// The law a sortie OPENS in is the session header's <c>gunnery</c>, not an event.
    /// </summary>
    Gunnery = 5,

    /// <summary>The <c>bullet-radius</c> knob changed: value in 1/1000 ft.</summary>
    BulletRadius = 6,

    /// <summary>The <c>bullet-power</c> knob changed: value in ‰.</summary>
    BulletPower = 7,

    /// <summary>The <c>armour-kappa</c> knob changed: value in 1/1000.</summary>
    ArmourKappa = 8,

    /// <summary>
    /// One hit-region knob changed (<c>Gunnery.GunneryRegionKnobs</c>): value <c>index &lt;&lt; 24 | ‰</c>
    /// (index 0..6 the factor scales, 7..13 the threshold scales, in <c>HitSubsystem</c> order).
    /// </summary>
    GunneryRegion = 9,

    /// <summary>The <c>ai-ammo-factor</c> knob changed: value in ‰ (<c>Gunnery.GunneryModule.SetAiAmmoFactor</c>).</summary>
    AiAmmoFactor = 10,

    /// <summary>
    /// The <c>model-scale</c> knob changed: value in ‰ (<c>MissionSession.SetModelScale</c>).
    /// The aircraft are drawn and (in precise gunnery) hit at the new size from the next step.
    /// </summary>
    ModelScale = 11,

    /// <summary>The <c>prop-toughness</c> knob changed: value in ‰ (<c>MissionSession.SetPropToughness</c>).</summary>
    PropToughness = 12,

    /// <summary>
    /// The <c>collision-scenery</c> knob changed: value 1 on, 0 off (<c>MissionSession.SetSceneryCollisions</c>).
    /// </summary>
    CollisionScenery = 13,

    /// <summary>
    /// The <c>collision-ai-ai</c> knob changed: value 1 on, 0 off (<c>MissionSession.SetAiAiCollisions</c>).
    /// </summary>
    CollisionAiAi = 14,

    /// <summary>
    /// One level of the <c>ai-aim-sigma</c> table changed (<c>Gunnery.GunneryKnobs.AiAimSigmaMilliMrad</c>):
    /// value <c>level &lt;&lt; 24 | σ in 1/1000 mrad</c> (level 0..3 = Easy..Expert; <c>Gunnery.DifficultyTable.Encode</c>).
    /// </summary>
    AiAimSigma = 15,

    /// <summary>
    /// One level of the <c>ai-lead-fraction</c> table changed (<c>Gunnery.GunneryKnobs.AiLeadFractionMilli</c>):
    /// value <c>level &lt;&lt; 24 | λ in 1/1000</c>.
    /// </summary>
    AiLeadFraction = 16,
}

/// <summary>Joystick buttons, as the game reads them (<c>joystick_secondary_read @image@0x20A74</c>).</summary>
[Flags]
public enum JoystickButtons
{
    /// <summary>Nothing pressed.</summary>
    None = 0,

    /// <summary>Button 1 — the trigger.</summary>
    Trigger = 1,

    /// <summary>Button 2.</summary>
    Button2 = 2,
}

/// <summary>Mouse buttons (the INT 33h AX=0x0C button mask).</summary>
[Flags]
public enum MouseButtons
{
    /// <summary>Nothing pressed.</summary>
    None = 0,

    /// <summary>Left button.</summary>
    Left = 1,

    /// <summary>Right button.</summary>
    Right = 2,

    /// <summary>Middle button.</summary>
    Middle = 4,
}

/// <summary>
/// One input landmark: a device state change stamped with a SIMULATION step, never a clock.
/// </summary>
/// <remarks>
/// The stamp is <c>(step, slot)</c>; wall-clock time, host frame numbers and instruction counts never
/// appear in the replay.  Record and replay must share delivery dynamics by construction, and a
/// timestamp that means "wherever the machine happened to be" is not a landmark.
/// </remarks>
/// <param name="Step">The step at whose TOP this event is applied.</param>
/// <param name="Slot">The event's ordinal within that step; ties are broken by this, never by time.</param>
public abstract record InputEvent(uint Step, int Slot)
{
    /// <summary>Which device raised it.</summary>
    public abstract InputDevice Device { get; }
}

/// <summary>A key make or break.</summary>
/// <remarks>
/// The payload is the game's own scancode space, make/break in bit 7 — what
/// <c>custom_int09_keyboard_isr @image@0x295DA</c> puts in its ring and
/// <c>kbd_ring_dequeue_and_translate @image@0x296E4</c> dequeues.  E0-prefixed keys have already been
/// folded into the synthetic 0x60..0x6F space by the ISR, so the log carries exactly one byte per
/// transition.
/// </remarks>
/// <param name="Step">The step at whose top this event is applied.</param>
/// <param name="Slot">The event's ordinal within that step.</param>
/// <param name="Scancode">The scancode, break flag in bit 7.</param>
public sealed record KeyInputEvent(uint Step, int Slot, byte Scancode) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Key;

    /// <summary>The scancode without its break flag.</summary>
    public byte Code => (byte)(Scancode & 0x7F);

    /// <summary>True when this is a key RELEASE (bit 7 set).</summary>
    public bool IsBreak => (Scancode & 0x80) != 0;
}

/// <summary>A joystick device-state sample: stick position and buttons at this step.</summary>
/// <remarks>
/// Axes are the device's own 0..1023 range with 512 = centre (zero DEFLECTION, not zero count).
/// Sampling the position removes the original's capacitor-discharge timing loop
/// (<c>joystick_axis_timing_loop @image@0x20A41</c>, a CLI/STI port-0x201 read that is
/// host-timing-dependent by construction) from the simulation entirely.
/// </remarks>
/// <param name="Step">The step at whose top this sample is applied.</param>
/// <param name="Slot">The event's ordinal within that step.</param>
/// <param name="AxisX">Stick X, 0..1023, 512 = centre.</param>
/// <param name="AxisY">Stick Y, 0..1023, 512 = centre.</param>
/// <param name="Buttons">Pressed buttons.</param>
public sealed record JoystickInputEvent(
    uint Step, int Slot, int AxisX, int AxisY, JoystickButtons Buttons) : InputEvent(Step, Slot)
{
    /// <summary>The device's centre count on both axes.</summary>
    public const int AxisCentre = 512;

    /// <summary>One past the device's maximum count.</summary>
    public const int AxisRange = 1024;

    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Joystick;
}

/// <summary>A mouse sample: cursor position in SCREEN pixels and the button mask.</summary>
/// <param name="Step">The step at whose top this sample is applied.</param>
/// <param name="Slot">The event's ordinal within that step.</param>
/// <param name="X">Screen X, 0..319.</param>
/// <param name="Y">Screen Y, 0..199.</param>
/// <param name="Buttons">Pressed buttons.</param>
public sealed record MouseInputEvent(
    uint Step, int Slot, int X, int Y, MouseButtons Buttons) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Mouse;
}

/// <summary>
/// The in-game physics-engine switch as a recorded input event: from step <c>Step</c> on the player's
/// flight kernel is <paramref name="To"/>.
/// </summary>
/// <remarks>
/// Applied at the top of that step, before the kernel runs (<see cref="FlightKernelDriver.Request"/>
/// latches it to the next boundary); it opens a new kernel-era segment (<see cref="InputLog.KernelSegments"/>).
/// </remarks>
/// <param name="Step">The step the switch takes effect at.</param>
/// <param name="Slot">Ordering within the step.</param>
/// <param name="To">The kernel switched to.</param>
public sealed record KernelSwitchInputEvent(uint Step, int Slot, ActiveKernel To) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Kernel;
}

/// <summary>
/// The two stick words the simulation applied from step <c>Step</c> on (written only on change).
/// </summary>
/// <remarks>
/// These are the calibrated signed words <c>MissionSession.StickX/StickY</c> hand the flight kernel as
/// <c>g_joystick_axis_x/y_clamped [0xE478]/[0xE47A]</c> — the ±106 window of the cold start, not the
/// device's 0..1023 counts of <see cref="JoystickInputEvent"/>.  Recording the WORD, after the float
/// analog stick has been rounded onto the window (<c>KeyboardStick.Axes</c>), makes the replay
/// independent of the host's float arithmetic.
/// </remarks>
/// <param name="Step">The step whose top applies it.</param>
/// <param name="Slot">Ordering within the step.</param>
/// <param name="X">The X word.</param>
/// <param name="Y">The Y word.</param>
public sealed record StickInputEvent(uint Step, int Slot, short X, short Y) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Stick;
}

/// <summary>One cooked key word on the combat kernel's key ladder at step <c>Step</c>.</summary>
/// <param name="Step">The step whose key ladder dispatches it.</param>
/// <param name="Slot">Ordering within the step (the ladder's queue order).</param>
/// <param name="Key">The cooked key word (<c>CockpitKeys</c> / <c>MissionSession.QueueKey</c>).</param>
public sealed record CookedKeyInputEvent(uint Step, int Slot, int Key) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.CookedKey;
}

/// <summary>A port control applied at the top of step <c>Step</c> (see <see cref="ControlKind"/>).</summary>
/// <param name="Step">The step it takes effect in.</param>
/// <param name="Slot">Ordering within the step.</param>
/// <param name="Kind">Which control.</param>
/// <param name="Value">Its value (see <see cref="ControlKind"/>).</param>
public sealed record ControlInputEvent(uint Step, int Slot, ControlKind Kind, int Value) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Control;
}

/// <summary>
/// The view (camera) the pilot selected, from step <c>Step</c> on: the original's view id
/// (<c>ViewMode</c>: cockpit 0–5, external 6–0xB, map 0xC, fly-by 0xD, circling 0xE, missile 0xF, the four
/// target views 0x10–0x13; the scancode→id dispatch at <c>image@0x33256..0x332CA</c>).
/// </summary>
/// <remarks>
/// <para>
/// Presentation only: a view key never reaches the simulation, so the replayer skips this event and a
/// recorded sortie steps identically with or without it.  Written when the chosen view CHANGES (and once,
/// at the step recording starts, for the view in effect); the death camera's substitution is derived at
/// render time and never recorded.
/// </para>
/// <para>JSON: <c>{"device":"View","value":13}</c> — the view id as a decimal number.</para>
/// </remarks>
/// <param name="Step">The first step drawn through this view (the host's step count when the key was taken).</param>
/// <param name="Slot">Ordering within the step.</param>
/// <param name="View">The view id.</param>
public sealed record ViewInputEvent(uint Step, int Slot, int View) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.View;
}

/// <summary>
/// The view zoom the pilot chose, from step <c>Step</c> on: the original's <c>g_map_zoom_level [0xD8A0]</c>,
/// 7..12 (the HUD's <c>ZOOM:1</c>..<c>ZOOM:32</c>; stepped by <c>gauge_zoom_in_keyhandler @image@0x0D8B5</c> /
/// <c>gauge_zoom_out_keyhandler @image@0x0D8C4</c>).
/// </summary>
/// <remarks>
/// <para>
/// PRESENTATION ONLY in the port: the zoom changes the lens the frame is drawn through and nothing in the
/// simulation (the lock-on keeps <c>ZOOM:1</c> — a labelled deviation from the original, whose lock-on
/// projects through the same word), so the replayer skips this event and a recorded sortie steps
/// identically with or without it.  Written when the level CHANGES; a log with none was flown at 7
/// throughout.
/// </para>
/// <para>JSON: <c>{"device":"Zoom","value":9}</c> — the level as a decimal number.</para>
/// </remarks>
/// <param name="Step">The first step drawn at this level (the host's step count when the key was taken).</param>
/// <param name="Slot">Ordering within the step.</param>
/// <param name="Level">The zoom level, 7..12.</param>
public sealed record ZoomInputEvent(uint Step, int Slot, int Level) : InputEvent(Step, Slot)
{
    /// <inheritdoc/>
    public override InputDevice Device => InputDevice.Zoom;
}

/// <summary>
/// A replay checkpoint: everything needed to resume the kernel at a step, plus a hash of the
/// simulation's INT-only state so a divergence is localised to a step range.
/// </summary>
/// <param name="Step">The step this checkpoint was taken at the top of.</param>
/// <param name="Clock">The clock's state.</param>
/// <param name="Random">Every stream's state.</param>
/// <param name="SimStateHash">
/// A hash of the INT-only simulation state, or null when the host did not supply one.  It is
/// carried, not computed, here.
/// </param>
public sealed record InputLogCheckpoint(
    uint Step,
    TickClockState Clock,
    RandomStreamsState Random,
    string? SimStateHash = null);

/// <summary>
/// The header of an input log — the identity a replay is valid under.
/// </summary>
/// <remarks>
/// A replay names the kernel era it was recorded under, and is valid only under the kernel era it
/// names.  A live-session recording also names its sortie and data tree (<see cref="Session"/>); any
/// other log carries whatever provenance the writer has in <see cref="Notes"/>.
/// </remarks>
public sealed record InputLogHeader
{
    /// <summary>The on-disk format version this build writes for a log without live-session content.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>
    /// The version a live-session recording is stamped with (it carries the session event kinds and
    /// the <see cref="Session"/> block); the highest version this build reads.
    /// </summary>
    /// <remarks>
    /// Version 3 added the presentation-only <see cref="ViewInputEvent"/> (a v2 reader would refuse the
    /// unknown device, so the version says so first); v2 recordings still read unchanged.
    /// </remarks>
    public const int SessionRecordingFormatVersion = 3;

    /// <summary>
    /// The version a live-session recording is stamped with when the pilot ZOOMED in it: 4, the
    /// presentation-only <see cref="ZoomInputEvent"/> joined the event kinds.
    /// </summary>
    /// <remarks>
    /// Stamped only on a recording that holds such an event, because a version-3 reader refuses the
    /// unknown device: a sortie flown without touching the zoom is still a version-3 file, byte for
    /// byte what it was, and an older build reads it.
    /// </remarks>
    public const int ZoomRecordingFormatVersion = 4;

    /// <summary>The highest format version this build reads.</summary>
    public const int MaximumFormatVersion = ZoomRecordingFormatVersion;

    /// <summary>The determinism era of record — the profile id the <c>det_v1</c> exes are stamped with.</summary>
    public const string DetV1Era = Flight.KernelEra.DetV1;

    /// <summary>The log format version.</summary>
    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>The kernel era. A replay under another era is refused, not adapted.</summary>
    public string KernelEra { get; init; } = DetV1Era;

    /// <summary>The step length in PIT ticks — <see cref="TickClock.StepTicks"/> for <c>det_v1</c>.</summary>
    public int StepTicks { get; init; } = TickClock.StepTicks;

    /// <summary>
    /// Does this log's step index include <see cref="StepKind.Idle"/> steps (UI phases)?
    /// </summary>
    /// <remarks>
    /// Part of the ERA, not metadata: an idle step changes what a step ordinal MEANS, so a log
    /// recorded with UI-phase steps and replayed by a counter that opens none (or the reverse) lands
    /// every event on the wrong step.  Imported from the emulator's CYEV v8 era-flag bit 0
    /// (<see cref="CyevReader.EraFlagIdleSteps"/>); a v7 recording has none, which is exactly the
    /// earlier emulator rule set and is why that flag exists rather than being assumed.
    /// </remarks>
    public bool OpensIdleSteps { get; init; }

    /// <summary>
    /// For an imported log: the emulator's idle-watchdog threshold, in emulator instructions (CYEV
    /// v9 <c>idleInstr</c>; a pre-v9 file reads <see cref="CyevReader.LegacyIdleInstr"/>).
    /// </summary>
    /// <remarks>
    /// Provenance, deliberately kept even though the port's simulation cannot use it: it is an
    /// instruction count, and no port quantity is measured in emulator instructions.  It is here
    /// because it is the parameter that decides how MANY idle steps the source recording opened, so
    /// two recordings that disagree about a session can name it.  <c>null</c> = the log did not come
    /// from an emulator recording.
    /// </remarks>
    public uint? SourceIdleInstrThreshold { get; init; }

    /// <summary>
    /// How many of <see cref="InputLogHeader.StepCount"/> were UI-phase steps, when it is known.  A
    /// log whose era opens no idle steps knows the answer is 0; one that does cannot learn it from a
    /// CYEV file (records carry a step ordinal, not a step kind), and then it is null.
    /// </summary>
    public uint? IdleStepCount { get; init; }

    /// <summary>How time compression is applied (a step-schedule property, so part of the era).</summary>
    public TimeCompressionMode CompressionMode { get; init; } = TimeCompressionMode.StepMultiplier;

    /// <summary>
    /// The FLIGHT kernel's era descriptor: its step length, its <c>dt</c> policy, the random stream
    /// it draws from, and a hash over the original field set it reads and writes.
    /// </summary>
    /// <remarks>
    /// An era bump is required by a change to the step schedule, to the <c>Sim</c> draw order, or to a
    /// field's INT/DUAL/FLOAT class.  <see cref="KernelEra"/> alone cannot express the last of those, so
    /// the flight kernel stamps the field set it was built from: two builds whose
    /// <see cref="FlightKernelEra.FieldSetHash"/> differ do not simulate the same state, whatever
    /// their era string says.  <see langword="null"/> in a log written before this field existed.
    /// </remarks>
    public FlightKernelEra? FlightKernel { get; init; } = FlightKernelEra.Current;

    /// <summary>
    /// The kernel the recording STARTS in; null means <see cref="ActiveKernel.Classic"/> (every log
    /// written before the switch existed).  Omitted from the JSON when null.
    /// </summary>
    public ActiveKernel? InitialKernel { get; init; }

    /// <summary>
    /// The float eras (both flavours), present exactly when the log has a ClassicFloat or FreeFloat segment
    /// (an initial float kernel or a <see cref="KernelSwitchInputEvent"/>); null — and omitted from the JSON —
    /// for a classic log.
    /// </summary>
    public FloatKernelEra? FloatKernel { get; init; }

    /// <summary>The random kernel's seeding configuration.</summary>
    public RandomStreamsConfig Random { get; init; } = new();

    /// <summary>How many steps the recorded session ran, when the writer knew.</summary>
    public uint? StepCount { get; init; }

    /// <summary>Free-text provenance — where this log came from (e.g. an imported recording's name).</summary>
    public string? Notes { get; init; }

    /// <summary>
    /// The combat kernel's era descriptor, stamped by a live-session recording.
    /// <see langword="null"/> — and omitted from the JSON — in an imported or older log.
    /// </summary>
    public CombatKernelEra? CombatKernel { get; init; }

    /// <summary>
    /// WHICH SORTIE a live-session recording flew and everything that decides it besides the
    /// input events; null (and omitted) for an imported or hand-built log.
    /// </summary>
    public InputLogSession? Session { get; init; }
}

/// <summary>
/// The identity of a recorded port sortie: the mission choice, every simulation-affecting option in
/// force, and the provenance a replay compares against.  Presentation settings are never here — they
/// cannot change a step.
/// </summary>
/// <remarks>
/// The sortie choice is what <c>Program.OpenSession</c> is built from (<c>--mission</c> / <c>--custom</c>
/// / <c>--test-flight</c>, <c>--site</c>, <c>--difficulty</c>), so a replay reopens the sortie through
/// the SAME factory.  The per-run knobs are the values the session actually carried at step 0 (the
/// fate machine, the AI sleep cap, the admitter cold start and the four labelled cheats), read off the
/// session, not the command line.  A nullable field is null in a log written before it existed, and
/// then the law it names is the one that log flew (stated per field).
/// </remarks>
public sealed record InputLogSession
{
    /// <summary>The sortie kind: <c>mission</c>, <c>test-flight</c> or <c>custom</c>.</summary>
    public string Kind { get; init; } = "mission";

    /// <summary>The scenario catalog's picker line, for a historic mission.</summary>
    public int? MissionSlot { get; init; }

    /// <summary>The mission container's asset name (provenance; the slot is what reopens it).</summary>
    public string? MissionAsset { get; init; }

    /// <summary>The <c>at_site</c> draw (<c>--site</c>).</summary>
    public int Site { get; init; }

    /// <summary>The difficulty 0..3 (<c>--difficulty</c>).</summary>
    public int Difficulty { get; init; }

    /// <summary>The player's aircraft basename (<c>--test-flight</c> for a test flight; provenance otherwise).</summary>
    public string? Aircraft { get; init; }

    /// <summary>The CREATE MISSION spec (<c>--custom</c>), verbatim, for a custom sortie.</summary>
    public string? CustomSpec { get; init; }

    /// <summary>The player-fate machine: <c>on</c>, <c>passive</c> or <c>none</c>.</summary>
    public string Fate { get; init; } = "on";

    /// <summary>How long the fate machine holds the wreck, seconds.</summary>
    public double FateHoldSeconds { get; init; }

    /// <summary>The AI node sleep cap in force (<c>EngagementNodeContext.SleepCapSeconds</c>).</summary>
    public int AiSleepCapSeconds { get; init; }

    /// <summary>The admitter's cold start in force (<c>EngagementLifecycleContext.AdmitterColdStart</c>).</summary>
    public bool AdmitterColdStart { get; init; }

    /// <summary>The AI's sub-unit carry in force (<c>Combat.Geometry.NodeDtCarry</c>); false in every
    /// log written before it existed, which is their law.</summary>
    public bool AiDtCarry { get; init; }

    /// <summary>
    /// The gunnery law the sortie OPENED in: <c>"precise"</c>, or null for classic — the law of every log
    /// written before the gunnery module existed (switches later in the sortie are
    /// <see cref="ControlKind.Gunnery"/> events).
    /// </summary>
    public string? Gunnery { get; init; }

    /// <summary>The opening <c>bullet-radius</c>, 1/1000 ft (null when classic).</summary>
    public int? BulletRadiusMilliFeet { get; init; }

    /// <summary>The opening <c>bullet-power</c>, ‰ (null when classic).</summary>
    public int? BulletPowerPermille { get; init; }

    /// <summary>The opening <c>armour-kappa</c>, 1/1000 (null when classic).</summary>
    public int? ArmourKappaMilli { get; init; }

    /// <summary>
    /// The opening hit-region knobs (<c>Gunnery.GunneryRegionKnobs.Values</c>, 14 ‰), or null: classic,
    /// or an older log, whose law is every scale 1000.
    /// </summary>
    public int[]? GunneryRegions { get; init; }

    /// <summary>
    /// The hit-model law (<c>Gunnery.HitModelLaw</c>): <c>"props-excluded"</c>, <c>"inflated-critical-path"</c>
    /// (the inflated hit model + the critical component along the path), or null — an older log, whose law
    /// is propellers as surfaces.  Written on every new log (classic too: a live switch to precise flies the
    /// session's law).
    /// </summary>
    public string? HitModel { get; init; }

    /// <summary>
    /// The opening <c>ai-ammo-factor</c>, ‰, or null — an older log, whose law is factor 1 with the old
    /// installation cap.  Written on every new log.
    /// </summary>
    public int? AiAmmoFactorPermille { get; init; }

    /// <summary>
    /// The opening <c>model-scale</c>, ‰, written on every new mission log (the opening default is
    /// 2.5 × real = 625 ‰); null = 1000, the shipped size every log without the field flew.
    /// </summary>
    public int? ModelScalePermille { get; init; }

    /// <summary>
    /// The opening <c>prop-toughness</c>, ‰ (the factor on bullet damage dealt TO the WW2 prop-era
    /// prototypes, <c>Gunnery.GunneryToughness</c>), or null — an older log, whose law is 1000 (no toughness).
    /// Written on every new mission log; a change mid-sortie is a <see cref="ControlKind.PropToughness"/> event.
    /// </summary>
    public int? PropToughnessPermille { get; init; }

    /// <summary>
    /// The collision law (<c>Gunnery.CollisionLaw</c>): <c>"mesh"</c> (hit-model collision, both
    /// parties die, scenery collidable; replaces the original's asymmetric proximity kill in precise gunnery) or
    /// <c>"original"</c>; null — an older log, whose law is the original's.  Written on every new mission log
    /// (classic too: a live switch to precise flies it).
    /// </summary>
    public string? Collision { get; init; }

    /// <summary>
    /// The AI-aim law (<c>Gunnery.AiAimLaw</c>): <c>"scaled"</c> (σ_AI × f^k, the AI's aim error in proportion
    /// to the model size), <c>"unscaled"</c>, or <c>"lead"</c> (σ scaled AND the AI's rounds born along the
    /// module's ballistic lead toward the engagement's target — the law of a new sortie); null — an older log,
    /// whose law is unscaled.  Written on every new mission log.
    /// </summary>
    public string? AiAim { get; init; }

    /// <summary>The AI-aim law's exponent k, ‰, or null (an older log: irrelevant, unscaled).</summary>
    public int? AiAimScaleExponentPermille { get; init; }

    /// <summary>
    /// The opening <c>ai-aim-sigma</c> table (σ_AI per difficulty Easy..Expert, 1/1000 mrad, four values), or
    /// null — an older log, whose law is 4 / 3 / 2 / 1 mrad (<c>Gunnery.DifficultyTable.G3eAiAimSigmaMilliMrad</c>).
    /// Written on every new mission log; a change mid-sortie is a <see cref="ControlKind.AiAimSigma"/> event.
    /// </summary>
    public int[]? AiAimSigmaMilliMrad { get; init; }

    /// <summary>
    /// The opening <c>ai-lead-fraction</c> table (λ per difficulty Easy..Expert, 1/1000, four values), or
    /// null — an older log, whose law is the full lead (1000) at every level.  Written on every new mission
    /// log; a change mid-sortie is a <see cref="ControlKind.AiLeadFraction"/> event.
    /// </summary>
    public int[]? AiLeadFractionMilli { get; init; }

    /// <summary>
    /// The opening <c>collision-scenery</c> knob, or null (an older log: irrelevant, its law is the
    /// original's).  A change mid-sortie is a <see cref="ControlKind.CollisionScenery"/> event.
    /// </summary>
    public bool? CollisionScenery { get; init; }

    /// <summary>
    /// The opening <c>collision-ai-ai</c> knob, or null (an older log: on under mesh collision, irrelevant
    /// under the original's).  A change mid-sortie is a <see cref="ControlKind.CollisionAiAi"/> event.
    /// </summary>
    public bool? CollisionAiAi { get; init; }

    /// <summary>
    /// The model-scale pivot law (<c>Model.World.ModelScaleLaw</c>): <c>"ground-fade"</c> (own origin + a
    /// world-space ground shift), or null — an older log, whose law is a body-frame pivot.  Written on every
    /// new mission log (the scale can change live, and then flies this law).
    /// </summary>
    public string? ModelScaleLaw { get; init; }

    /// <summary>CHEAT <c>--foe-hp</c> (0 off).</summary>
    public int FoeHitPoints { get; init; }

    /// <summary>CHEAT <c>--player-death-at</c> (negative off).</summary>
    public double PlayerDeathAtSeconds { get; init; } = -1.0;

    /// <summary>CHEAT <c>--debrief-at</c> (negative off).</summary>
    public double DebriefAtSeconds { get; init; } = -1.0;

    /// <summary>CHEAT <c>--mission-kills</c> (0 off).</summary>
    public int MissionKills { get; init; }

    /// <summary>The port build that recorded it (<c>AssemblyInformationalVersion</c>).</summary>
    public string? PortVersion { get; init; }

    /// <summary>
    /// The data tree's identity: SHA-256 over the transform tool version, the tree format, the
    /// distribution id and every INPUT file's name and SHA-256 — the tree is a pure function of those.
    /// </summary>
    public string? DataIdentity { get; init; }

    /// <summary>The data tree's distribution id (readable provenance beside <see cref="DataIdentity"/>).</summary>
    public string? DataDistribution { get; init; }

    /// <summary>The recording host's runtime identifier (e.g. <c>osx-arm64</c>) — what a free-float segment is exact on.</summary>
    public string? HostPlatform { get; init; }

    /// <summary>The recording host's .NET runtime.</summary>
    public string? Runtime { get; init; }

    /// <summary>When the sortie started, UTC, ISO 8601.</summary>
    public string? RecordedUtc { get; init; }

    /// <summary>The session-state hash after the last recorded step (<c>SessionStateHash</c>), or null while recording.</summary>
    public string? FinalStateHash { get; init; }

    /// <summary>Why the recording ended (<c>session end</c>, <c>restart</c>, <c>size cap</c>, …), or null while recording.</summary>
    public string? EndReason { get; init; }

    /// <summary>
    /// The kill tally <c>[0xF106]</c> (<c>HitCensus.Kills</c>) at the last write, so a recordings list can show
    /// it without replaying the sortie; null in an older log.  Informational only: a replay never reads it.
    /// </summary>
    public int? Kills { get; init; }
}

/// <summary>
/// The port's replay format: step-indexed input plus the seeds that make the mission reproducible.
/// </summary>
/// <remarks>
/// <para>
/// The port's replay is an INPUT LOG, re-simulated — not a telemetry stream.  The original's <c>.F</c>
/// film is the other thing and stays a game feature: it records <i>outcomes</i>, contains no input, no
/// seed and not even every object (<c>film_obj_include_filter @image@0x303B0</c>), so it can be
/// re-rendered but never re-simulated and can never prove the port's simulation correct.
/// </para>
/// <para>
/// The events are kept sorted by <c>(Step, Slot)</c>, which is the order a step applies them in — at
/// the TOP of the step, before any subsystem runs, with nothing reading input again until the next
/// step.
/// </para>
/// </remarks>
public sealed class InputLog
{
    private readonly List<InputEvent> _events;

    /// <summary>Creates a log.</summary>
    /// <param name="header">The replay identity.</param>
    /// <param name="events">The input landmarks; sorted by <c>(Step, Slot)</c> on construction.</param>
    /// <param name="checkpoints">Optional checkpoints, sorted by step.</param>
    public InputLog(
        InputLogHeader header,
        IEnumerable<InputEvent>? events = null,
        IEnumerable<InputLogCheckpoint>? checkpoints = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        Header = header;
        _events = (events ?? []).OrderBy(e => e.Step).ThenBy(e => e.Slot).ToList();
        Checkpoints = (checkpoints ?? []).OrderBy(c => c.Step).ToList();
    }

    /// <summary>The replay identity.</summary>
    public InputLogHeader Header { get; }

    /// <summary>Every input landmark, in <c>(Step, Slot)</c> order.</summary>
    public IReadOnlyList<InputEvent> Events => _events;

    /// <summary>The checkpoint chain, in step order.</summary>
    public IReadOnlyList<InputLogCheckpoint> Checkpoints { get; }

    /// <summary>The last step any event is stamped for, or null when the log has no events.</summary>
    public uint? LastEventStep => _events.Count == 0 ? null : _events[^1].Step;

    /// <summary>
    /// The recorded VIEW changes (<see cref="ViewInputEvent"/>), in step order; empty for a log without
    /// them.  Presentation only.
    /// </summary>
    public IReadOnlyList<ViewInputEvent> Views() => [.. _events.OfType<ViewInputEvent>()];

    /// <summary>
    /// The recorded ZOOM changes (<see cref="ZoomInputEvent"/>), in step order; empty for a sortie flown
    /// at <c>ZOOM:1</c> throughout and for a log that predates them.  Presentation only.
    /// </summary>
    public IReadOnlyList<ZoomInputEvent> Zooms() => [.. _events.OfType<ZoomInputEvent>()];

    /// <summary>The events a given step applies, in slot order.</summary>
    /// <param name="step">The step ordinal.</param>
    public IEnumerable<InputEvent> EventsForStep(uint step) => _events.Where(e => e.Step == step);

    /// <summary>
    /// The kernel-era segments, DERIVED from the header's initial kernel and the switch events (never
    /// stored, so they cannot disagree with them): each entry is the first step of a segment and the
    /// kernel it runs.
    /// </summary>
    public IReadOnlyList<(uint FromStep, ActiveKernel Kernel)> KernelSegments()
    {
        List<(uint FromStep, ActiveKernel Kernel)> segments = [(0u, Header.InitialKernel ?? ActiveKernel.Classic)];
        foreach (KernelSwitchInputEvent e in _events.OfType<KernelSwitchInputEvent>())
        {
            if (e.To != segments[^1].Kernel)
            {
                segments.Add((e.Step, e.To));
            }
        }

        return segments;
    }

    /// <summary>
    /// Imports a <c>det_v1</c>-era emulator recording (CYEV v7/v8/v9) as an input log.
    /// </summary>
    /// <param name="stream">The <c>.evq</c> stream.</param>
    /// <param name="notes">Provenance to record in the header.</param>
    public static InputLog FromCyev(Stream stream, string? notes = null) =>
        CyevReader.Import(stream, notes).Log;

    /// <summary>
    /// Imports a <c>det_v1</c>-era emulator recording (CYEV v7/v8/v9) as an input log.
    /// </summary>
    /// <param name="bytes">The <c>.evq</c> bytes.</param>
    /// <param name="notes">Provenance to record in the header.</param>
    public static InputLog FromCyev(ReadOnlySpan<byte> bytes, string? notes = null) =>
        CyevReader.Import(bytes, notes).Log;

    /// <summary>Reads a JSON input log.</summary>
    /// <param name="stream">The document stream.</param>
    public static InputLog Read(Stream stream) => InputLogCodec.Read(stream);

    /// <summary>Writes this log as JSON.</summary>
    /// <param name="stream">The destination stream.</param>
    public void Write(Stream stream) => InputLogCodec.Write(this, stream);
}
