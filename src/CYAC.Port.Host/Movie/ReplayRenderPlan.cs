using System.Diagnostics;
using System.Globalization;
using CYAC.Port.Core.Data;
using CYAC.Port.Host.Configuration;
using CYAC.Port.Host.Sim;

namespace CYAC.Port.Host.Movie;

/// <summary>The Render… dialog's output kinds.</summary>
public enum ReplayRenderOutput
{
    /// <summary>An H.264 <c>.mp4</c> with the sortie's sound, through ffmpeg (tier B + <c>--mux</c>).</summary>
    Mp4,

    /// <summary>The PNG sequence plus the WAV (tier A) — what an editor takes, and what works without ffmpeg.</summary>
    Png,
}

/// <summary>Where the Render… dialog writes.</summary>
public enum ReplayRenderFolder
{
    /// <summary><c>&lt;home&gt;/movies/&lt;take&gt;</c>.</summary>
    Movies,

    /// <summary>Beside the recording: <c>&lt;recordings&gt;/&lt;take&gt;</c>.</summary>
    BesideRecording,
}

/// <summary>
/// What the front end's Render… dialog asks for: the <c>--movie</c> options a player can pick without a command line.
/// A value type with the dialog's defaults.
/// </summary>
/// <param name="CameraPreset">A <see cref="CameraTrack.Presets"/> word, or null for the views as recorded.</param>
/// <param name="Fps">Output frames per second.</param>
/// <param name="Speed">Simulated seconds per output second.</param>
/// <param name="FromSeconds">The first simulated second.</param>
/// <param name="ToSeconds">The last simulated second (clamped to the log's end).</param>
/// <param name="Width">Output width.</param>
/// <param name="Height">Output height.</param>
/// <param name="ProfilePath">A settings profile (<c>*.json</c>), or null for the live settings.</param>
/// <param name="Output">MP4 through ffmpeg, or the PNG sequence.</param>
/// <param name="Folder">Where the take goes.</param>
public readonly record struct ReplayRenderChoices(
    string? CameraPreset,
    double Fps,
    double Speed,
    double FromSeconds,
    double ToSeconds,
    int Width,
    int Height,
    string? ProfilePath,
    ReplayRenderOutput Output,
    ReplayRenderFolder Folder)
{
    /// <summary>The dialog's frame rates.</summary>
    public static IReadOnlyList<double> FpsSteps { get; } = [24, 25, 30, 50, 60, 120];

    /// <summary>The dialog's speeds.</summary>
    public static IReadOnlyList<double> SpeedSteps { get; } = [0.25, 0.5, 1, 2];

    /// <summary>The dialog's sizes.</summary>
    public static IReadOnlyList<(int Width, int Height)> SizeSteps { get; } = [(1280, 720), (1920, 1080), (2560, 1440), (3840, 2160)];

    /// <summary>
    /// The defaults for a recording: the recorded views, 60 fps at speed 1, 1080p, the live settings, the whole
    /// sortie, and an MP4 when ffmpeg is on the PATH (else the PNG sequence).
    /// </summary>
    /// <param name="entry">The recording.</param>
    /// <param name="ffmpegAvailable">Whether ffmpeg was found.</param>
    public static ReplayRenderChoices Default(ReplayEntry entry, bool ffmpegAvailable)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new ReplayRenderChoices(
            null, 60, 1, 0, Math.Ceiling(entry.Seconds), 1920, 1080, null,
            ffmpegAvailable ? ReplayRenderOutput.Mp4 : ReplayRenderOutput.Png, ReplayRenderFolder.Movies);
    }
}

/// <summary>One render the dialog built: the passes to run and where the result lands.</summary>
/// <param name="AudioPass">The audio-only pass that writes the WAV the MP4 muxes, or null (a PNG take writes its WAV in the frame pass).</param>
/// <param name="FramePass">The frame pass.</param>
/// <param name="Width">Output width (the frame pass's <c>-w</c>).</param>
/// <param name="Height">Output height (<c>-h</c>).</param>
/// <param name="OutputDirectory">The take's folder.</param>
/// <param name="ResultPath">What the player opens: the <c>.mp4</c>, or the folder of PNGs.</param>
/// <param name="CommandLine">The equivalent <c>cyac-fly</c> command(s), for the log and the user guide.</param>
public sealed record ReplayRenderPlan(
    MovieRequest? AudioPass,
    MovieRequest FramePass,
    int Width,
    int Height,
    string OutputDirectory,
    string ResultPath,
    IReadOnlyList<string> CommandLine)
{
    /// <summary>The ffmpeg arguments an MP4 take pipes into (H.264, CRF 18, with AAC sound).</summary>
    public const string H264Arguments = "-c:v libx264 -crf 18 -pix_fmt yuv420p -c:a aac -b:a 192k";

    /// <summary>
    /// Builds the render for <paramref name="entry"/>: the take is named after the recording, the camera and the span
    /// (<c>session_YYYYMMDD_HHMMSS_orbit_405-411</c>), an MP4 is an audio pass then a muxed frame pass, a PNG take is
    /// one pass that writes its WAV beside the frames.
    /// </summary>
    /// <param name="entry">The recording.</param>
    /// <param name="choices">The dialog's choices.</param>
    /// <param name="homeDirectory">The home folder (<c>&lt;home&gt;/movies</c>).</param>
    /// <param name="liveSettingsPath">The live <c>settings.json</c> (read, never written).</param>
    public static ReplayRenderPlan Build(ReplayEntry entry, ReplayRenderChoices choices, string homeDirectory, string? liveSettingsPath)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        double end = Math.Max(0, entry.Seconds);
        double to = Math.Clamp(choices.ToSeconds, 0, end);
        double from = Math.Clamp(choices.FromSeconds, 0, to);
        string camera = choices.CameraPreset?.Trim().ToLowerInvariant() is { Length: > 0 } preset ? preset : "recorded";
        string take = string.Create(
            CultureInfo.InvariantCulture,
            $"{System.IO.Path.GetFileNameWithoutExtension(entry.Path)}_{camera}_{from:0.#}-{to:0.#}");
        string parent = choices.Folder == ReplayRenderFolder.BesideRecording
            ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(entry.Path))!
            : System.IO.Path.Combine(homeDirectory, "movies");
        string directory = System.IO.Path.Combine(parent, take);
        string wav = System.IO.Path.Combine(directory, take + ".wav");
        string mp4 = System.IO.Path.Combine(parent, take + ".mp4");

        MovieRequest frames = new MovieRequest
        {
            LogPath = System.IO.Path.GetFullPath(entry.Path),
            OutputDirectory = directory,
            ProfilePath = choices.ProfilePath,
            LiveSettingsPath = liveSettingsPath,
            Fps = choices.Fps,
            Speed = choices.Speed,
            FromSeconds = from,
            ToSeconds = to,
            CameraPreset = choices.CameraPreset,
            WorkingDirectory = parent,
        };

        List<string> command = [];
        string common = string.Create(
            CultureInfo.InvariantCulture,
            $"cyac-fly --movie \"{entry.Path}\"{(choices.CameraPreset is null ? string.Empty : " --camera-preset " + camera)}"
                + $"{(choices.ProfilePath is null ? string.Empty : $" --profile \"{choices.ProfilePath}\"")} --from {from:0.###}");
        if (choices.Output == ReplayRenderOutput.Mp4)
        {
            MovieRequest audio = frames with { AudioOnly = true, WavPath = wav, SidecarPath = System.IO.Path.ChangeExtension(wav, ".audio.json") };
            frames = frames with
            {
                PipeArguments = $"{H264Arguments} -y \"{mp4}\"",
                MuxPath = wav,
            };
            command.Add($"{common} --audio-only --wav \"{wav}\"");
            command.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{common} --to {to:0.###} --fps {choices.Fps:0.##} --speed {choices.Speed:0.##} -w {choices.Width} -h {choices.Height} --out \"{directory}\" --mux \"{wav}\" \"--pipe={H264Arguments} -y {mp4}\""));
            return new ReplayRenderPlan(audio, frames, choices.Width, choices.Height, directory, mp4, command);
        }

        frames = frames with { WavPath = wav };
        command.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"{common} --to {to:0.###} --fps {choices.Fps:0.##} --speed {choices.Speed:0.##} -w {choices.Width} -h {choices.Height} --out \"{directory}\" --wav \"{wav}\""));
        return new ReplayRenderPlan(null, frames, choices.Width, choices.Height, directory, directory, command);
    }
}

/// <summary>
/// A render running OFF the UI thread: the <see cref="MovieRenderer"/> on a worker, on its own copy of the run's
/// options, reporting a one-line progress and honouring a cancel between frames.
/// </summary>
/// <remarks>
/// The movie builds its own session, rasterizer, settings store (a copy of the profile in the take's folder) and
/// statistics stub, so nothing it does reaches the sortie the menu has frozen, <c>settings.json</c> or
/// <c>stats.json</c>.  The one process-wide knob it touches — mode-13hx's <c>DrawFrameChart</c> control, which a
/// movie switches off — is put back when the job ends.
/// </remarks>
public sealed class ReplayRenderJob
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _gate = new();
    private string _status = "starting";
    private long _done;
    private long _total;

    private ReplayRenderJob(ReplayRenderPlan plan) => Plan = plan;

    /// <summary>What is being rendered.</summary>
    public ReplayRenderPlan Plan { get; }

    /// <summary>The worker, for a caller that must wait.</summary>
    public Task<MovieResult?> Task { get; private set; } = System.Threading.Tasks.Task.FromResult<MovieResult?>(null);

    /// <summary>The one-line progress: <c>audio pass…</c>, <c>frame 120/600  41.3 fps  ETA 0:12</c>, the verdict.</summary>
    public string Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>Whether the worker has finished (done, failed or cancelled).</summary>
    public bool Finished => Task.IsCompleted;

    /// <summary>
    /// The frame pass's progress (frames written, frames in the take), or (0, 0) before the first frame — what REVIEW
    /// FILM's progress bar draws.
    /// </summary>
    public (long Done, long Total) FrameProgress
    {
        get
        {
            lock (_gate)
            {
                return (_done, _total);
            }
        }
    }

    /// <summary>Whether a cancel was asked for.</summary>
    public bool CancelRequested => _cancel.IsCancellationRequested;

    /// <summary>Asks the worker to stop after the frame in hand; what was written is kept.</summary>
    public void Cancel() => _cancel.Cancel();

    /// <summary>Starts a render on a worker thread.</summary>
    /// <param name="plan">The plan (<see cref="ReplayRenderPlan.Build"/>).</param>
    /// <param name="options">The run's options — COPIED here; the job never touches the caller's.</param>
    /// <param name="tree">The data tree.</param>
    /// <param name="console">Where the renderer's own lines go (the process console).</param>
    public static ReplayRenderJob Start(ReplayRenderPlan plan, FlyOptions options, DataTree tree, TextWriter console)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(console);
        ReplayRenderJob job = new ReplayRenderJob(plan);
        FlyOptions audioOptions = options.CopyForReplay();
        FlyOptions frameOptions = options.CopyForReplay();
        frameOptions.Width = plan.Width;
        frameOptions.Height = plan.Height;
        job.Task = System.Threading.Tasks.Task.Run(() => job.Run(audioOptions, frameOptions, tree, console));
        return job;
    }

    private MovieResult? Run(FlyOptions audioOptions, FlyOptions frameOptions, DataTree tree, TextWriter console)
    {
        mode13hx.Controls.ControlParam<bool> chart = mode13hx.Controls.ControlParamRegistry.Get("DrawFrameChart", false);
        bool chartWas = chart.Value;
        Stopwatch wall = Stopwatch.StartNew();
        try
        {
            if (Plan.AudioPass is { } audio)
            {
                Say("audio pass (the sortie's sound, once)...");
                MovieResult sound = MovieRenderer.Run(audio with { Cancel = _cancel.Token }, audioOptions, tree, console);
                if (sound.ExitCode != 0 || _cancel.IsCancellationRequested)
                {
                    Say(_cancel.IsCancellationRequested ? "cancelled" : "FAILED: " + string.Join("; ", sound.Notices));
                    return sound;
                }
            }

            MovieResult result = MovieRenderer.Run(
                Plan.FramePass with
                {
                    Cancel = _cancel.Token,
                    Progress = (done, total) =>
                    {
                        lock (_gate)
                        {
                            (_done, _total) = (done, total);
                        }

                        double rate = done / Math.Max(wall.Elapsed.TotalSeconds, 1e-9);
                        double eta = (total - done) / Math.Max(rate, 1e-9);
                        Say(string.Create(
                            CultureInfo.InvariantCulture,
                            $"frame {done:N0}/{total:N0}  {rate:F1} fps  ETA {ReplayEntry.Clock(eta)}"));
                    },
                },
                frameOptions,
                tree,
                console);
            Say(result.Cancelled
                ? string.Create(CultureInfo.InvariantCulture, $"cancelled after {result.Frames:N0} frame(s) - kept in {Plan.OutputDirectory}")
                : result.ExitCode == 0
                    ? string.Create(CultureInfo.InvariantCulture, $"done: {result.Frames:N0} frame(s) in {wall.Elapsed.TotalSeconds:F0} s -> {Plan.ResultPath}")
                    : "FAILED: " + string.Join("; ", result.Notices));
            return result;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                          or InvalidOperationException or Core.Sim.Recording.LeashPinningException)
        {
            Say("FAILED: " + error.Message);
            return null;
        }
        finally
        {
            chart.Value = chartWas;
        }
    }

    private void Say(string text)
    {
        lock (_gate)
        {
            _status = text;
        }
    }
}
