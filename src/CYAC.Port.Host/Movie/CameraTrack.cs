using System.Globalization;
using System.Text.Json;
using CYAC.Port.Render;

namespace CYAC.Port.Host.Movie;

/// <summary>What a camera-track key asks for.</summary>
public enum CameraTrackKind
{
    /// <summary>One of the original's view keys (cockpit, chase, circling, fly-by…), placed by the view rig.</summary>
    View,

    /// <summary>A free camera: an eye point and a heading/pitch/roll.</summary>
    Free,

    /// <summary>An eye point aimed at a subject (the player, the locked target, a pool object).</summary>
    Locked,
}

/// <summary>How a key is arrived at from the key before it.</summary>
public enum CameraTrackEase
{
    /// <summary>Hold the previous key until this key's time, then jump.</summary>
    Cut,

    /// <summary>Straight-line interpolation (free/locked keys only).</summary>
    Linear,

    /// <summary>Smoothstep interpolation <c>3w² − 2w³</c> (free/locked keys only).</summary>
    Smooth,
}

/// <summary>What a locked key aims at.</summary>
/// <param name="Kind">"player", "lock" (the locked target) or "object".</param>
/// <param name="ObjectRef">The pool object reference for "object".</param>
public readonly record struct CameraTrackTarget(string Kind, ushort ObjectRef)
{
    /// <summary>The player's own aeroplane.</summary>
    public static CameraTrackTarget Player => new("player", 0);
}

/// <summary>One keyframe of a <see cref="CameraTrack"/>.</summary>
/// <param name="Seconds">The simulated time the key is reached at.</param>
/// <param name="Kind">View, free or locked.</param>
/// <param name="View">The view key for <see cref="CameraTrackKind.View"/> keys.</param>
/// <param name="Eye">The eye point (world units) for free/locked keys.</param>
/// <param name="HeadingDegrees">The free key's heading.</param>
/// <param name="PitchDegrees">The free key's pitch.</param>
/// <param name="RollDegrees">The free key's roll.</param>
/// <param name="Target">The locked key's subject.</param>
/// <param name="Ease">How this key is arrived at from the previous one.</param>
/// <param name="BlendSeconds">For a key reached by a cut: blend the pose from the previous key over this long.</param>
public readonly record struct CameraTrackKey(
    double Seconds,
    CameraTrackKind Kind,
    ViewMode View,
    Vec3 Eye,
    double HeadingDegrees,
    double PitchDegrees,
    double RollDegrees,
    CameraTrackTarget Target,
    CameraTrackEase Ease,
    double BlendSeconds)
{
    /// <summary>
    /// For a <see cref="ViewMode.Circling"/> view key: an orbit ANCHORED at this key (the <c>orbit</c> preset, or a
    /// key with <c>orbit-phase</c> / <c>orbit-period</c>), or null for the live view's absolute bearing.
    /// </summary>
    public CirclingOrbit? Orbit { get; init; }

    /// <summary>Whether this key's pose is a function of its own numbers (free/locked) rather than a view rig.</summary>
    public bool IsParametric => Kind != CameraTrackKind.View;

    /// <summary>The view the rasterizer's gates (cockpit panel, HUD, player mesh) follow for this key.</summary>
    /// <remarks>A free or locked camera is an OUTSIDE camera: the external chase view's gates.</remarks>
    public ViewMode GateView => Kind == CameraTrackKind.View ? View : ViewMode.ExternalChase;
}

/// <summary>A track evaluated at one time: at most two keys and a weight between them.</summary>
/// <param name="From">The key the pose comes from.</param>
/// <param name="To">The key it is going to (equal to <paramref name="From"/> when there is no blend).</param>
/// <param name="Weight">0 = all <paramref name="From"/>, 1 = all <paramref name="To"/> (eased).</param>
public readonly record struct CameraTrackSample(CameraTrackKey From, CameraTrackKey To, double Weight)
{
    /// <summary>The view whose gates the frame uses: the nearer key's.</summary>
    public ViewMode GateView => Weight < 0.5 ? From.GateView : To.GateView;

    /// <summary>
    /// The view the rasterizer's own rig can place alone (a single view key, no blend) — null when the
    /// sample needs <see cref="CameraTrack.Pose"/>.
    /// </summary>
    /// <remarks>An anchored orbit is never rig-only: the rasterizer's own rig places the live, absolute circling
    /// view, so an <see cref="CameraTrackKey.Orbit"/> key goes through <see cref="CameraTrack.Pose"/>.</remarks>
    public ViewMode? RigOnlyView =>
        From.Kind == CameraTrackKind.View && From.Orbit is null && (Weight <= 0.0 || From == To) ? From.View
        : To.Kind == CameraTrackKind.View && To.Orbit is null && Weight >= 1.0 ? To.View
        : null;
}

/// <summary>
/// The movie's CAMERA TRACK: keyframes in SIMULATED seconds (<c>--camera-track &lt;track.json&gt;</c>).
/// </summary>
/// <remarks>
/// <para>File shape:</para>
/// <code>
/// { "format": "cyac-camera-track/1",
///   "keys": [
///     { "t": 0,  "mode": "cockpit" },
///     { "t": 6,  "mode": "chase", "blend": 1.5 },
///     { "t": 12, "mode": "free",   "eye": [x, y, z], "hpr": [h, p, r] },
///     { "t": 18, "mode": "free",   "eye": [x, y, z], "hpr": [h, p, r], "ease": "smooth" },
///     { "t": 24, "mode": "locked", "eye": [x, y, z], "target": "player" },
///     { "t": 30, "mode": "circling" },
///     { "t": 40, "mode": "circling", "orbit-phase": 0, "orbit-period": 12 } ] }
/// </code>
/// <para>
/// <c>mode</c> is any <c>--view</c> word (<see cref="ViewNames"/>: cockpit…down, chase…above, flyby,
/// circling, planetotarget, targettoplane, targetcockpit, exttarget, missile), <c>free</c> or <c>locked</c>.
/// Positions are world units and angles degrees, exactly as <c>--camera</c> takes them.  <c>target</c> is
/// <c>player</c>, <c>lock</c> (<c>g_lockon_target [0x00BC]</c>) or <c>object:&lt;ref&gt;</c> (hex with 0x, or decimal).
/// </para>
/// <para>
/// Between two free/locked keys the pose is interpolated by the LATER key's <c>ease</c> (default
/// <c>linear</c>; <c>cut</c> holds the earlier key).  A view key is reached by a cut, softened by its
/// <c>blend</c> (seconds, default 0): over that long after the key the pose goes from the previous key's
/// (evaluated live) to this key's, smoothstep-weighted.  Angles interpolate along the shortest arc.  Before
/// the first key the first key holds; after the last, the last.  Deterministic: a pure function of the file,
/// the time and the frame's subjects.
/// </para>
/// <para>
/// A <c>circling</c> key with <c>orbit-phase</c> (degrees, default 0 = behind the aeroplane) and/or
/// <c>orbit-period</c> (seconds, default 12) is an orbit ANCHORED at its own <c>t</c> (<see cref="CirclingOrbit"/>);
/// without either it is the live view's absolute bearing, which is what a recorded or dumped track keeps.
/// </para>
/// </remarks>
public sealed class CameraTrack
{
    /// <summary>The <c>format</c> string a track file carries.</summary>
    public const string Format = "cyac-camera-track/1";

    private CameraTrack(IReadOnlyList<CameraTrackKey> keys) => Keys = keys;

    /// <summary>The keys, in time order.</summary>
    public IReadOnlyList<CameraTrackKey> Keys { get; }

    /// <summary>A track that holds one view for the whole movie (what no <c>--camera-track</c> means).</summary>
    /// <param name="view">The view (<c>--view</c>).</param>
    public static CameraTrack Hold(ViewMode view) => new(
        [new CameraTrackKey(0, CameraTrackKind.View, view, default, 0, 0, 0, CameraTrackTarget.Player, CameraTrackEase.Cut, 0)]);

    /// <summary>The clip presets <c>--camera-preset</c> takes, in help order.</summary>
    public static IReadOnlyList<(string Word, ViewMode View, string Meaning)> Presets { get; } =
    [
        ("flyby", ViewMode.FlyBy, "F10 fly-by: a point latched ahead of the aeroplane at the clip's first frame (--from); the aeroplane passes it and, 1.5 latch distances on, a new point is latched - so a longer clip shows repeated passes"),
        ("chase", ViewMode.ExternalForward, "Shift-F1 external forward: behind and above the aeroplane, looking forward"),
        ("tail", ViewMode.PlaneToTarget, "F7 plane-to-target: over the player's tail at the locked target (needs a lock; without one the rig falls back to chase)"),
        ("orbit", ViewMode.Circling, "Shift-F9 circling, ANCHORED at the clip: it starts behind the aeroplane at --from (the chase position) and goes once round every 12 s of simulated time"),
        ("target", ViewMode.ExternalTarget, "Shift-F8 external target: behind the locked target (needs a lock; chase without one)"),
        ("target-cockpit", ViewMode.TargetCockpit, "Shift-F7 the target's cockpit (needs a lock; chase without one)"),
    ];

    /// <summary>The <c>--camera-preset</c> words, for the help text and error messages.</summary>
    public static string PresetList => string.Join(" | ", Presets.Select(p => p.Word));

    /// <summary>
    /// A CLIP PRESET: one view key at the clip's first frame.
    /// </summary>
    /// <param name="word">A <see cref="Presets"/> word.</param>
    /// <param name="fromSeconds">The clip's first simulated second (<c>--from</c>): the key's time, so the fly-by
    /// latches its point there.</param>
    /// <exception cref="InvalidDataException">The word is not a preset.</exception>
    public static CameraTrack Preset(string word, double fromSeconds)
    {
        ArgumentNullException.ThrowIfNull(word);
        foreach ((string name, ViewMode view, _) in Presets)
        {
            if (string.Equals(word.Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                double at = Math.Max(0.0, fromSeconds);
                CameraTrackKey key = ViewKey(at, view);

                // The orbit starts BEHIND the aeroplane at the clip's first frame instead of at the phase
                // absolute simulated time happens to give (which could face away from the action).
                return new CameraTrack([view == ViewMode.Circling ? key with { Orbit = CirclingOrbit.BehindAt(at) } : key]);
            }
        }

        throw new InvalidDataException($"--camera-preset '{word}' is not one of {PresetList}.");
    }

    /// <summary>
    /// The pilot's RECORDED views as a track: one view key per <see cref="Core.Sim.ViewInputEvent"/> at its
    /// step's simulated time, the map (0x0C) replaced by the view it interrupted (a movie draws the world, never the
    /// 2-D map screen).  A log with no view events (one that predates view recording) is the cockpit.
    /// </summary>
    /// <param name="views">The log's view events (<see cref="Core.Sim.InputLog.Views"/>).</param>
    /// <param name="fromSeconds">Keep only what covers this span: the view in effect at <paramref name="fromSeconds"/>
    /// becomes the first key, AT it (0 = the whole log).</param>
    /// <param name="toSeconds">…and nothing after this (null = the end).</param>
    public static CameraTrack FromRecordedViews(IReadOnlyList<Core.Sim.ViewInputEvent> views, double fromSeconds = 0.0, double? toSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(views);
        List<CameraTrackKey> all = [];
        ViewMode worldView = ViewMode.CockpitForward;
        foreach (Core.Sim.ViewInputEvent e in views)
        {
            ViewMode view = (ViewMode)e.View;
            if (view == ViewMode.Map || !Enum.IsDefined(view))
            {
                view = worldView;
            }

            worldView = view;
            double seconds = MovieClock.SecondsOfStep(e.Step);
            if (all.Count > 0 && all[^1].View == view)
            {
                continue;
            }

            if (all.Count > 0 && all[^1].Seconds == seconds)
            {
                all[^1] = ViewKey(seconds, view);
                continue;
            }

            all.Add(ViewKey(seconds, view));
        }

        if (all.Count == 0)
        {
            all.Add(ViewKey(0.0, ViewMode.CockpitForward));
        }

        double from = Math.Max(0.0, fromSeconds);
        List<CameraTrackKey> keys = [];
        CameraTrackKey inEffect = all[0];
        foreach (CameraTrackKey key in all)
        {
            if (key.Seconds <= from)
            {
                inEffect = key;
            }
        }

        keys.Add(inEffect with { Seconds = from > 0 ? from : inEffect.Seconds });
        foreach (CameraTrackKey key in all)
        {
            if (key.Seconds > from && (toSeconds is not { } to || key.Seconds <= to))
            {
                keys.Add(key);
            }
        }

        return new CameraTrack(keys);
    }

    /// <summary>
    /// This track laid OVER another from its own first key on: the underlay's keys before that time, then this
    /// track's — so a clip track (or a preset) that only covers <c>--from..--to</c> leaves the rest of the
    /// sortie on the recorded views.
    /// </summary>
    /// <param name="underlay">What holds before this track's first key (the recorded views).</param>
    /// <remarks>
    /// It matters to the SOUND and to the stateful rigs: the listener runs at step cadence from take-off, so
    /// without the underlay a clip that opens on a fly-by would put the listener in the fly-by from step 0 and
    /// latch its point minutes before the picture's rig does (and a first key's <c>blend</c> now blends from the
    /// recorded view).  A track that starts at 0 is returned unchanged.
    /// </remarks>
    public CameraTrack Over(CameraTrack underlay)
    {
        ArgumentNullException.ThrowIfNull(underlay);
        double start = Keys[0].Seconds;
        if (start <= 0)
        {
            return this;
        }

        return new CameraTrack([.. underlay.Keys.Where(k => k.Seconds < start), .. Keys]);
    }

    /// <summary>
    /// The track as an editable <c>cyac-camera-track/1</c> document (what <c>--dump-track</c> writes);
    /// <see cref="Parse"/> reads it back to the same keys.
    /// </summary>
    /// <param name="comment">An optional provenance line, written as a <c>"comment"</c> property.</param>
    public string ToJson(string? comment = null)
    {
        using MemoryStream buffer = new MemoryStream();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            if (comment is not null)
            {
                writer.WriteString("comment", comment);
            }

            writer.WriteStartArray("keys");
            foreach (CameraTrackKey key in Keys)
            {
                writer.WriteStartObject();
                writer.WriteNumber("t", key.Seconds);   // shortest round-trip form: a dumped key lands on its step exactly
                switch (key.Kind)
                {
                    case CameraTrackKind.Free:
                        writer.WriteString("mode", "free");
                        WriteTriple(writer, "eye", key.Eye.X, key.Eye.Y, key.Eye.Z);
                        WriteTriple(writer, "hpr", key.HeadingDegrees, key.PitchDegrees, key.RollDegrees);
                        break;
                    case CameraTrackKind.Locked:
                        writer.WriteString("mode", "locked");
                        WriteTriple(writer, "eye", key.Eye.X, key.Eye.Y, key.Eye.Z);
                        writer.WriteString("target", key.Target.Kind == "object"
                            ? string.Create(CultureInfo.InvariantCulture, $"object:0x{key.Target.ObjectRef:X4}")
                            : key.Target.Kind);
                        break;
                    default:
                        writer.WriteString("mode", ViewNames.All.First(e => e.Mode == key.View).Option);
                        if (key.Orbit is { } orbit)
                        {
                            writer.WriteNumber("orbit-phase", orbit.PhaseDegrees);
                            writer.WriteNumber("orbit-period", orbit.PeriodSeconds);
                        }

                        break;
                }

                if (key.IsParametric && key.Ease != CameraTrackEase.Linear)
                {
                    writer.WriteString("ease", key.Ease.ToString().ToLowerInvariant());
                }

                if (key.BlendSeconds > 0)
                {
                    writer.WriteNumber("blend", key.BlendSeconds);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray()) + Environment.NewLine;
    }

    private static void WriteTriple(Utf8JsonWriter writer, string name, double a, double b, double c)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(a);
        writer.WriteNumberValue(b);
        writer.WriteNumberValue(c);
        writer.WriteEndArray();
    }

    /// <summary>A plain view key, shaped exactly as <see cref="Parse"/> reads <c>{"t": …, "mode": "&lt;view&gt;"}</c>.</summary>
    private static CameraTrackKey ViewKey(double seconds, ViewMode view) =>
        new(seconds, CameraTrackKind.View, view, default, 0, 0, 0, CameraTrackTarget.Player, CameraTrackEase.Linear, 0);

    /// <summary>Reads a track file.</summary>
    /// <param name="path">The file.</param>
    /// <exception cref="InvalidDataException">The file is not a valid track.</exception>
    public static CameraTrack Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Parses a track document.</summary>
    /// <param name="json">The JSON text.</param>
    /// <exception cref="InvalidDataException">The document is not a valid track.</exception>
    public static CameraTrack Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"camera track: not JSON ({error.Message}).", error);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out JsonElement format)
                || format.GetString() != Format)
            {
                throw new InvalidDataException($"camera track: \"format\" must be \"{Format}\".");
            }

            if (!root.TryGetProperty("keys", out JsonElement keysElement) || keysElement.ValueKind != JsonValueKind.Array
                || keysElement.GetArrayLength() == 0)
            {
                throw new InvalidDataException("camera track: \"keys\" must be a non-empty array.");
            }

            List<CameraTrackKey> keys = [];
            int index = 0;
            foreach (JsonElement element in keysElement.EnumerateArray())
            {
                CameraTrackKey key = ParseKey(element, index);
                if (keys.Count > 0 && key.Seconds < keys[^1].Seconds)
                {
                    throw new InvalidDataException($"camera track: key {index} (t={key.Seconds}) is before the key it follows.");
                }

                keys.Add(key);
                index++;
            }

            return new CameraTrack(keys);
        }
    }

    /// <summary>Evaluates the track at a simulated time.</summary>
    /// <param name="seconds">The simulated time.</param>
    public CameraTrackSample Sample(double seconds)
    {
        int next = 0;
        while (next < Keys.Count && Keys[next].Seconds <= seconds)
        {
            next++;
        }

        if (next == 0)
        {
            return new CameraTrackSample(Keys[0], Keys[0], 0.0);
        }

        CameraTrackKey current = Keys[next - 1];

        // A cut-reached key softened by its blend: from the key before it, over `blend` seconds.
        if (next >= 2 && current.BlendSeconds > 0 && Arrival(Keys[next - 2], current) == CameraTrackEase.Cut
            && seconds < current.Seconds + current.BlendSeconds)
        {
            double w = (seconds - current.Seconds) / current.BlendSeconds;
            return new CameraTrackSample(Keys[next - 2], current, SmoothStep(w));
        }

        if (next == Keys.Count)
        {
            return new CameraTrackSample(current, current, 0.0);
        }

        CameraTrackKey following = Keys[next];
        CameraTrackEase ease = Arrival(current, following);
        if (ease == CameraTrackEase.Cut || following.Seconds <= current.Seconds)
        {
            return new CameraTrackSample(current, current, 0.0);
        }

        double t = (seconds - current.Seconds) / (following.Seconds - current.Seconds);
        return new CameraTrackSample(current, following, ease == CameraTrackEase.Smooth ? SmoothStep(t) : t);
    }

    /// <summary>
    /// The camera pose a sample stands for, given the frame's subjects and a view rig for view keys.
    /// </summary>
    /// <param name="sample">The evaluated track.</param>
    /// <param name="frame">The frame's subjects.</param>
    /// <param name="rig">The view rig that places view keys (the caller's own instance: it is stateful).</param>
    /// <returns>The pose.</returns>
    public static CameraPose Pose(in CameraTrackSample sample, in CameraSourceFrame frame, ViewCamera rig)
    {
        ArgumentNullException.ThrowIfNull(rig);
        if (sample.From == sample.To || sample.Weight <= 0.0)
        {
            return KeyPose(sample.From, frame, rig);
        }

        if (sample.Weight >= 1.0)
        {
            return KeyPose(sample.To, frame, rig);
        }

        double w = sample.Weight;
        if (sample.From.Kind == CameraTrackKind.Locked && sample.To.Kind == CameraTrackKind.Locked)
        {
            // Two locked keys: the EYE and the AIM point travel, so the subject stays centred on the way.
            Vec3 eye = Lerp(sample.From.Eye, sample.To.Eye, w);
            Vec3 aim = Lerp(Aim(sample.From.Target, frame), Aim(sample.To.Target, frame), w);
            return CameraRig.LookAt(eye, aim);
        }

        CameraPose a = KeyPose(sample.From, frame, rig);
        CameraPose b = KeyPose(sample.To, frame, rig);
        return new CameraPose(
            a.EyeX + ((b.EyeX - a.EyeX) * w),
            a.EyeY + ((b.EyeY - a.EyeY) * w),
            a.EyeZ + ((b.EyeZ - a.EyeZ) * w),
            ArcLerp(a.HeadingRadians, b.HeadingRadians, w),
            ArcLerp(a.PitchRadians, b.PitchRadians, w),
            ArcLerp(a.RollRadians, b.RollRadians, w));
    }

    private static CameraPose KeyPose(in CameraTrackKey key, in CameraSourceFrame frame, ViewCamera rig) => key.Kind switch
    {
        CameraTrackKind.Free => new CameraPose(
            key.Eye.X,
            key.Eye.Y,
            key.Eye.Z,
            key.HeadingDegrees * Math.PI / 180.0,
            key.PitchDegrees * Math.PI / 180.0,
            key.RollDegrees * Math.PI / 180.0),
        CameraTrackKind.Locked => CameraRig.LookAt(key.Eye, Aim(key.Target, frame)),
        _ => rig.Build(key.View, frame.Player, frame.Target, frame.Missile, frame.Seconds, key.Orbit),
    };

    /// <summary>A locked key's aim point; the player when its subject is not there this frame.</summary>
    private static Vec3 Aim(CameraTrackTarget target, in CameraSourceFrame frame)
    {
        CameraSubject? subject = target.Kind switch
        {
            "lock" => frame.Target,
            "object" => frame.ObjectPose(target.ObjectRef),
            _ => frame.Player,
        };
        return (subject ?? frame.Player).Position;
    }

    private static CameraTrackEase Arrival(in CameraTrackKey from, in CameraTrackKey to) =>
        from.IsParametric && to.IsParametric ? to.Ease : CameraTrackEase.Cut;

    private static double SmoothStep(double w)
    {
        double x = Math.Clamp(w, 0.0, 1.0);
        return x * x * (3.0 - (2.0 * x));
    }

    private static Vec3 Lerp(Vec3 a, Vec3 b, double w) =>
        new(a.X + ((b.X - a.X) * w), a.Y + ((b.Y - a.Y) * w), a.Z + ((b.Z - a.Z) * w));

    /// <summary>Interpolates an angle in radians along the shorter arc.</summary>
    private static double ArcLerp(double a, double b, double w)
    {
        double d = Math.IEEERemainder(b - a, 2.0 * Math.PI);
        return a + (d * w);
    }

    private static CameraTrackKey ParseKey(JsonElement element, int index)
    {
        string where = string.Create(CultureInfo.InvariantCulture, $"camera track key {index}");
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"{where}: not an object.");
        }

        double seconds = Number(element, "t", where) ?? throw new InvalidDataException($"{where}: \"t\" (simulated seconds) is required.");
        if (seconds < 0)
        {
            throw new InvalidDataException($"{where}: \"t\" must be 0 or more.");
        }

        string mode = Text(element, "mode") ?? throw new InvalidDataException($"{where}: \"mode\" is required.");
        CameraTrackKind kind;
        ViewMode view = ViewMode.ExternalChase;
        if (string.Equals(mode, "free", StringComparison.OrdinalIgnoreCase))
        {
            kind = CameraTrackKind.Free;
        }
        else if (string.Equals(mode, "locked", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(mode, "target-locked", StringComparison.OrdinalIgnoreCase))
        {
            kind = CameraTrackKind.Locked;
        }
        else if (ViewNames.All.FirstOrDefault(e =>
                     string.Equals(e.Option, mode, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(e.Key, mode, StringComparison.OrdinalIgnoreCase)) is { Option: not null } entry
                 && entry.Mode != ViewMode.Map)
        {
            kind = CameraTrackKind.View;
            view = entry.Mode;
        }
        else if (string.Equals(mode, "external", StringComparison.OrdinalIgnoreCase))
        {
            kind = CameraTrackKind.View;
        }
        else
        {
            throw new InvalidDataException(
                $"{where}: mode '{mode}' is not free, locked or a view word ({ViewNames.OptionList}; not map).");
        }

        Vec3 eye = default;
        if (kind != CameraTrackKind.View)
        {
            double[] e = Triple(element, "eye", where) ?? throw new InvalidDataException($"{where}: a {mode} key needs \"eye\": [x, y, z].");
            eye = new Vec3(e[0], e[1], e[2]);
        }

        double[] hpr = [0, 0, 0];
        if (kind == CameraTrackKind.Free)
        {
            hpr = Triple(element, "hpr", where) ?? throw new InvalidDataException($"{where}: a free key needs \"hpr\": [heading, pitch, roll] in degrees.");
        }

        CameraTrackTarget target = CameraTrackTarget.Player;
        if (kind == CameraTrackKind.Locked && Text(element, "target") is { } targetText)
        {
            target = ParseTarget(targetText, where);
        }

        CameraTrackEase ease = (Text(element, "ease") ?? "linear").ToLowerInvariant() switch
        {
            "cut" => CameraTrackEase.Cut,
            "linear" => CameraTrackEase.Linear,
            "smooth" or "ease" => CameraTrackEase.Smooth,
            string other => throw new InvalidDataException($"{where}: ease '{other}' is not cut, linear or smooth."),
        };
        double blend = Number(element, "blend", where) ?? 0.0;
        if (blend < 0)
        {
            throw new InvalidDataException($"{where}: \"blend\" must be 0 or more seconds.");
        }

        // An anchored orbit on a circling key: either number makes the orbit start at this key's t, behind the
        // aeroplane plus the phase, instead of at the live view's absolute bearing.
        double? phase = Number(element, "orbit-phase", where);
        double? period = Number(element, "orbit-period", where);
        CirclingOrbit? orbit = null;
        if (phase is not null || period is not null)
        {
            if (kind != CameraTrackKind.View || view != ViewMode.Circling)
            {
                throw new InvalidDataException($"{where}: \"orbit-phase\" / \"orbit-period\" only apply to a \"circling\" key.");
            }

            if (period is { } p && p <= 0)
            {
                throw new InvalidDataException($"{where}: \"orbit-period\" must be more than 0 seconds.");
            }

            orbit = new CirclingOrbit(seconds, phase ?? 0.0, period ?? ViewCamera.CirclingPeriodSeconds);
        }

        return new CameraTrackKey(seconds, kind, view, eye, hpr[0], hpr[1], hpr[2], target, ease, blend) { Orbit = orbit };
    }

    private static CameraTrackTarget ParseTarget(string text, string where)
    {
        string word = text.Trim();
        if (string.Equals(word, "player", StringComparison.OrdinalIgnoreCase))
        {
            return CameraTrackTarget.Player;
        }

        if (string.Equals(word, "lock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(word, "target", StringComparison.OrdinalIgnoreCase))
        {
            return new CameraTrackTarget("lock", 0);
        }

        if (word.StartsWith("object:", StringComparison.OrdinalIgnoreCase))
        {
            string number = word["object:".Length..].Trim();
            bool hex = number.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (ushort.TryParse(
                    hex ? number[2..] : number,
                    hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out ushort objectRef) && objectRef != 0)
            {
                return new CameraTrackTarget("object", objectRef);
            }
        }

        throw new InvalidDataException($"{where}: target '{text}' is not player, lock or object:<ref>.");
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name, string where)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !double.IsFinite(value.GetDouble()))
        {
            throw new InvalidDataException($"{where}: \"{name}\" must be a number.");
        }

        return value.GetDouble();
    }

    private static double[]? Triple(JsonElement element, string name, string where)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3
            || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number))
        {
            throw new InvalidDataException($"{where}: \"{name}\" must be an array of three numbers.");
        }

        return [.. value.EnumerateArray().Select(v => v.GetDouble())];
    }
}
