using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CYAC.Formats.Image;
using CYAC.Port.Host.Headless;

namespace CYAC.Port.Host.Movie;

/// <summary>Where a movie's frames go: a PNG sequence (tier A) or an ffmpeg pipe (tier B).</summary>
public interface IMovieFrameSink : IDisposable
{
    /// <summary>A one-line description for the console and the sidecar.</summary>
    string Description { get; }

    /// <summary>The sidecar's tier word: <c>png</c> or <c>ffmpeg</c>.</summary>
    string Tier { get; }

    /// <summary>Takes frame <paramref name="index"/> (column-major, blue-high); copies what it keeps.</summary>
    /// <param name="index">The output frame ordinal.</param>
    /// <param name="frame">The pixels, valid only during the call.</param>
    /// <param name="width">Columns.</param>
    /// <param name="height">Rows.</param>
    /// <param name="columnStride">Pixels per column.</param>
    void Write(long index, ReadOnlySpan<uint> frame, int width, int height, int columnStride);

    /// <summary>Waits for every frame to be written; throws the first failure.</summary>
    void Complete();
}

/// <summary>
/// TIER A: <c>frame_%06d.png</c> through <see cref="FrameImage"/> / <see cref="PngWriter"/> (the F12 shot's and
/// the headless runner's own encoder), on worker threads.
/// </summary>
/// <remarks>
/// The PNG costs ~21 ms a frame at 1080p and ~88 ms at 4K on one thread against ~7–8 ms to render, so the render thread only COPIES the column-major frame (a memcpy into a pooled buffer) and 2–4 workers
/// transpose, swap R/B and deflate.  The queue is bounded, so a fast renderer waits for the encoders instead of
/// filling memory.  The file bytes do not depend on the thread that wrote them.
/// </remarks>
public sealed class PngSequenceSink : IMovieFrameSink
{
    private readonly string _directory;
    private readonly BlockingCollection<(long Index, uint[] Pixels, int Width, int Height, int Stride)> _queue;
    private readonly ConcurrentBag<uint[]> _pool = [];
    private readonly Thread[] _workers;
    private Exception? _failure;
    private bool _completed;

    /// <summary>Creates the sink and starts its encoders.</summary>
    /// <param name="directory">Where the frames go (created).</param>
    /// <param name="threads">Encoder threads, clamped to 1..16.</param>
    public PngSequenceSink(string directory, int threads)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        int count = Math.Clamp(threads, 1, 16);
        _queue = new BlockingCollection<(long, uint[], int, int, int)>(count * 2);
        _workers = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            _workers[i] = new Thread(Encode) { IsBackground = true, Name = $"movie-png-{i}" };
            _workers[i].Start();
        }
    }

    /// <inheritdoc/>
    public string Description => $"PNG sequence → {_directory} ({_workers.Length} encoder thread(s))";

    /// <inheritdoc/>
    public string Tier => "png";

    /// <summary>The file name of frame <paramref name="index"/>: <c>frame_%06d.png</c>.</summary>
    /// <param name="index">The frame ordinal.</param>
    public static string FileName(long index) => string.Create(CultureInfo.InvariantCulture, $"frame_{index:D6}.png");

    /// <inheritdoc/>
    public void Write(long index, ReadOnlySpan<uint> frame, int width, int height, int columnStride)
    {
        if (_failure is { } failure)
        {
            throw new IOException("a PNG encoder failed", failure);
        }

        int size = width * columnStride;
        if (!_pool.TryTake(out uint[]? pixels) || pixels.Length != size)
        {
            pixels = new uint[size];
        }

        frame[..size].CopyTo(pixels);
        _queue.Add((index, pixels, width, height, columnStride));
    }

    /// <inheritdoc/>
    public void Complete()
    {
        if (!_completed)
        {
            _completed = true;
            _queue.CompleteAdding();
            foreach (Thread worker in _workers)
            {
                worker.Join();
            }
        }

        if (_failure is { } failure)
        {
            throw new IOException("a PNG encoder failed", failure);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_completed)
        {
            _completed = true;
            _queue.CompleteAdding();
            foreach (Thread worker in _workers)
            {
                worker.Join();
            }
        }

        _queue.Dispose();
    }

    private void Encode()
    {
        foreach ((long index, uint[] pixels, int width, int height, int stride) in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (_failure is null)
                {
                    uint[] rows = FrameImage.ToRows(pixels, width, height, stride, blueHigh: true);
                    PngWriter.WriteBgra(Path.Combine(_directory, FileName(index)), rows, width, height);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _failure ??= error;
            }

            _pool.Add(pixels);
        }
    }
}

/// <summary>How <c>--mux</c> fits the replay's audio to a movie rendered at <c>--speed</c> other than 1.</summary>
/// <remarks>
/// The WAV is always the simulation's own sound at speed 1 (the audio rule): it never depends on <c>--fps</c> or
/// <c>--speed</c>.  At speed 1 the three are the same mux; at any other speed:
/// </remarks>
public enum MuxRetime
{
    /// <summary>
    /// The default: resample like a tape run slow (or fast) — <c>asetrate=48000·speed,aresample=48000</c> — so the
    /// sound slows with the picture and its pitch drops (4× slow motion = two octaves down).
    /// </summary>
    Tape,

    /// <summary>
    /// Pitch preserved: an ffmpeg <c>atempo</c> chain (each stage 0.5…2.0, so 0.25 = <c>atempo=0.5,atempo=0.5</c>).
    /// </summary>
    Tempo,

    /// <summary>
    /// No retime: the WAV span at its own speed, for retiming in the editor (Resolve).  The audio is then shorter
    /// (slow motion) or longer (fast) than the picture.
    /// </summary>
    None,
}

/// <summary><c>--mux-retime</c> words and the ffmpeg audio filter each one stands for.</summary>
public static class MuxRetimes
{
    /// <summary>The words, in help order.</summary>
    public const string WordList = "tape | tempo | none";

    /// <summary>Parses a <c>--mux-retime</c> word (null or blank = <see cref="MuxRetime.Tape"/>).</summary>
    /// <param name="word">The word.</param>
    /// <exception cref="InvalidDataException">It is not one of <see cref="WordList"/>.</exception>
    public static MuxRetime Parse(string? word) => (word?.Trim().ToLowerInvariant() ?? string.Empty) switch
    {
        "" or "tape" => MuxRetime.Tape,
        "tempo" => MuxRetime.Tempo,
        "none" => MuxRetime.None,
        _ => throw new InvalidDataException($"--mux-retime '{word}' is not one of {WordList}."),
    };

    /// <summary>
    /// The <c>-af</c> filter that fits speed-1 audio to a movie at <paramref name="speed"/>, or null when none is
    /// needed (speed 1, or <see cref="MuxRetime.None"/>).
    /// </summary>
    /// <param name="retime">How.</param>
    /// <param name="speed">Simulated seconds per output second (<c>--speed</c>).</param>
    /// <param name="sampleRate">The WAV's rate (48 000).</param>
    public static string? Filter(MuxRetime retime, double speed, int sampleRate)
    {
        if (retime == MuxRetime.None || Math.Abs(speed - 1.0) <= 1e-12 || !(speed > 0) || !double.IsFinite(speed))
        {
            return null;
        }

        if (retime == MuxRetime.Tape)
        {
            // Declare the samples to be at speed x the rate (they play slower/faster, pitch follows), then resample
            // back to the output rate.  The declared rate is an integer, so a speed that does not land on one is
            // rounded: at 48 kHz that is under 1/48 000 of tempo error.
            long rate = Math.Max(1, (long)Math.Round(sampleRate * speed));
            return string.Create(CultureInfo.InvariantCulture, $"asetrate={rate},aresample={sampleRate}");
        }

        // atempo takes 0.5..2.0 per stage on every ffmpeg version (newer ones accept up to 100): chain stages.
        List<string> stages = [];
        double rest = speed;
        while (rest < 0.5)
        {
            stages.Add("atempo=0.5");
            rest /= 0.5;
        }

        while (rest > 2.0)
        {
            stages.Add("atempo=2");
            rest /= 2.0;
        }

        if (Math.Abs(rest - 1.0) > 1e-12)
        {
            stages.Add("atempo=" + rest.ToString("R", CultureInfo.InvariantCulture));
        }

        return string.Join(',', stages);
    }
}

/// <summary>
/// TIER B: raw frames into an <c>ffmpeg</c> process found on PATH (never linked): <c>ffmpeg -hide_banner -y -f
/// rawvideo -pix_fmt rgb0 -s WxH -r N -i - [-ss o -i mux.wav] &lt;user args&gt;</c>.
/// </summary>
/// <remarks>
/// The frame is column-major with blue high (<c>0x00BBGGRR</c>), i.e. bytes <c>R, G, B, x</c> in little-endian
/// memory — exactly ffmpeg's <c>rgb0</c> — so the pipe only TRANSPOSES (no channel swap) into row-major rows of
/// stride <c>W · 4</c> with no padding: every frame is <c>W × H × 4</c> bytes.
/// </remarks>
public sealed class FfmpegPipeSink : IMovieFrameSink
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly Task<string> _stderr;
    private byte[] _row = [];
    private bool _completed;

    private FfmpegPipeSink(Process process, string commandLine)
    {
        _process = process;
        _stdin = process.StandardInput.BaseStream;
        _stderr = process.StandardError.ReadToEndAsync();
        Description = "ffmpeg pipe: " + commandLine;
    }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public string Tier => "ffmpeg";

    /// <summary>Bytes written into the pipe so far.</summary>
    public long BytesWritten { get; private set; }

    /// <summary>The ffmpeg arguments for a frame format, rate and optional audio, before the user's own.</summary>
    /// <param name="width">Frame width.</param>
    /// <param name="height">Frame height.</param>
    /// <param name="fps">Output frames per second.</param>
    /// <param name="mux">A WAV to add as the second input, or null.</param>
    /// <param name="muxOffsetSeconds">How far into the WAV frame 0 stands.</param>
    /// <param name="muxSeconds">How much of the WAV to take (the clip's SIMULATED length), or 0 for all of it.</param>
    /// <param name="userArguments">The user's own arguments (codec, output file…).</param>
    /// <param name="audioFilter">An <c>-af</c> filter for the muxed audio (<see cref="MuxRetimes.Filter"/>), or null.
    /// It goes before the user's arguments, so a user <c>-af</c> overrides it.</param>
    public static IReadOnlyList<string> Arguments(
        int width, int height, double fps, string? mux, double muxOffsetSeconds, double muxSeconds, IReadOnlyList<string> userArguments,
        string? audioFilter = null)
    {
        ArgumentNullException.ThrowIfNull(userArguments);
        List<string> arguments =
        [
            "-hide_banner", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgb0",
            "-s", string.Create(CultureInfo.InvariantCulture, $"{width}x{height}"),
            "-r", fps.ToString("R", CultureInfo.InvariantCulture),
            "-i", "-",
        ];
        if (mux is not null)
        {
            if (muxOffsetSeconds > 0)
            {
                arguments.Add("-ss");
                arguments.Add(muxOffsetSeconds.ToString("F6", CultureInfo.InvariantCulture));
            }

            if (muxSeconds > 0)
            {
                arguments.Add("-t");
                arguments.Add(muxSeconds.ToString("F6", CultureInfo.InvariantCulture));
            }

            arguments.Add("-i");
            arguments.Add(mux);
            if (audioFilter is not null)
            {
                arguments.Add("-af");
                arguments.Add(audioFilter);
            }
        }

        arguments.AddRange(userArguments);
        return arguments;
    }

    /// <summary>Finds an executable on a PATH string, or null.</summary>
    /// <param name="pathVariable">The PATH value to search (the process's own when null).</param>
    /// <param name="name">The executable's name without extension.</param>
    public static string? Locate(string? pathVariable, string name = "ffmpeg")
    {
        string path = pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] names = OperatingSystem.IsWindows() ? [name + ".exe", name] : [name];
        foreach (string directory in path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string candidate in names)
            {
                string full = System.IO.Path.Combine(directory.Trim('"'), candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    /// <summary>Splits a user argument string on whitespace, honouring double and single quotes.</summary>
    /// <param name="text">The <c>--pipe</c> value.</param>
    public static IReadOnlyList<string> SplitArguments(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<string> parts = [];
        System.Text.StringBuilder current = new System.Text.StringBuilder();
        char quote = '\0';
        bool any = false;
        foreach (char c in text)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (any || current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (any || current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    /// <summary>Starts ffmpeg, or returns null (with the reason) when it cannot be found or started.</summary>
    /// <param name="executable">The ffmpeg found by <see cref="Locate"/>.</param>
    /// <param name="arguments">The whole argument list (<see cref="Arguments"/>).</param>
    /// <param name="reason">Why it did not start.</param>
    /// <param name="workingDirectory">Where ffmpeg runs (relative output names resolve there); null =
    /// inherited.</param>
    public static FfmpegPipeSink? TryStart(string executable, IReadOnlyList<string> arguments, out string? reason, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ProcessStartInfo start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory ?? string.Empty,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            Process? process = Process.Start(start);
            if (process is null)
            {
                reason = $"{executable} did not start";
                return null;
            }

            reason = null;
            return new FfmpegPipeSink(process, executable + " " + string.Join(' ', arguments));
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            reason = $"{executable} could not be started ({error.Message})";
            return null;
        }
    }

    /// <inheritdoc/>
    public void Write(long index, ReadOnlySpan<uint> frame, int width, int height, int columnStride)
    {
        int rowBytes = width * 4;
        if (_row.Length != rowBytes * height)
        {
            _row = new byte[rowBytes * height];
        }

        Span<uint> rows = MemoryMarshal.Cast<byte, uint>(_row.AsSpan());
        for (int x = 0; x < width; x++)
        {
            ReadOnlySpan<uint> column = frame.Slice(x * columnStride, height);
            for (int y = 0; y < height; y++)
            {
                rows[(y * width) + x] = column[y];
            }
        }

        try
        {
            _stdin.Write(_row, 0, _row.Length);
        }
        catch (IOException error)
        {
            throw new IOException("ffmpeg closed its input: " + Tail(), error);
        }

        BytesWritten += _row.Length;
    }

    /// <inheritdoc/>
    public void Complete()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        try
        {
            _stdin.Flush();
            _stdin.Dispose();
        }
        catch (IOException)
        {
            // ffmpeg may already have exited; its exit code says why.
        }

        _process.WaitForExit();
        if (_process.ExitCode != 0)
        {
            throw new IOException($"ffmpeg exited with code {_process.ExitCode}: {Tail()}");
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_completed)
        {
            try
            {
                _stdin.Dispose();
            }
            catch (IOException)
            {
                // Closing a broken pipe.
            }

            if (!_process.WaitForExit(10_000))
            {
                _process.Kill();
            }
        }

        _process.Dispose();
    }

    private string Tail()
    {
        _stderr.Wait(TimeSpan.FromSeconds(2));
        string text = _stderr.IsCompletedSuccessfully ? _stderr.Result : string.Empty;
        return text.Length > 600 ? "…" + text[^600..] : text;
    }
}
