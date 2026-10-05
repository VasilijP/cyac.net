using System.Globalization;
using CYAC.Port.Core.Sim;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// One recorded sortie as the front end's recordings list shows it: read from the <c>.cyaclog</c>'s own header (the
/// session block the recorder writes), never by replaying it.
/// </summary>
/// <param name="Path">The recording's full path.</param>
/// <param name="Recorded">When the sortie started, local time: the header's <c>recordedUtc</c>, else the file name's
/// <c>session_&lt;yyyyMMdd&gt;_&lt;HHmmss&gt;</c>, else the file's last write.</param>
/// <param name="Kind"><c>mission</c>, <c>custom</c> or <c>test-flight</c> (null for an unreadable file).</param>
/// <param name="Mission">The mission's module asset (<c>ABB.S</c>), the custom spec, or null.</param>
/// <param name="Aircraft">The player's aircraft basename, or null.</param>
/// <param name="Steps">How many simulation steps the log holds.</param>
/// <param name="Kills">The kill tally the header carries (newer logs), a later scan's, or null when unknown.</param>
/// <param name="EndReason">Why the recording ended, as the header says, or null.</param>
/// <param name="Bytes">The file's size.</param>
/// <param name="Error">Why the file could not be read, or null.</param>
public sealed record ReplayEntry(
    string Path,
    DateTime Recorded,
    string? Kind,
    string? Mission,
    string? Aircraft,
    long Steps,
    int? Kills,
    string? EndReason,
    long Bytes,
    string? Error)
{
    /// <summary>The recorded length in simulated seconds (<c>steps × 5 / 256.1026</c>).</summary>
    public double Seconds => Steps * FlightSession.StepSeconds;

    /// <summary>The file name alone.</summary>
    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>Whether the file can be watched, rendered and scanned.</summary>
    public bool Readable => Error is null;

    /// <summary>What was flown, in a few words: <c>ABB.S p51</c>, <c>custom f86/20000/…</c>.</summary>
    public string What => Error is not null
        ? "unreadable"
        : Kind switch
        {
            "custom" => $"custom {Mission}",
            "test-flight" => $"test flight {Aircraft}",
            _ => $"{Mission ?? "mission"} {Aircraft}".Trim(),
        };

    /// <summary>The list row: <c> 06:20 ABB.S p51 10:00 2 kills</c>.</summary>
    public string Line => string.Create(
        CultureInfo.InvariantCulture,
        $"{Recorded:yyyy-MM-dd HH:mm}  {What}  {Clock(Seconds)}  {KillsText}");

    /// <summary>The kills column: <c>2 kills</c>, <c>1 kill</c>, <c>? kills</c>.</summary>
    public string KillsText => Kills switch
    {
        null => "? kills",
        1 => "1 kill",
        { } n => string.Create(CultureInfo.InvariantCulture, $"{n} kills"),
    };

    /// <summary><c>m:ss</c> (or <c>h:mm:ss</c>) of a span of seconds.</summary>
    /// <param name="seconds">The span.</param>
    public static string Clock(double seconds)
    {
        TimeSpan span = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The recordings folder as a list: every <c>*.cyaclog</c>, NEWEST FIRST, with what its header says.  Window-free.
/// </summary>
public static class ReplayCatalog
{
    /// <summary>
    /// Reads every recording in <paramref name="directory"/>; a missing folder is an empty list, and a file that
    /// cannot be read is listed with its <see cref="ReplayEntry.Error"/> rather than dropped.
    /// </summary>
    /// <param name="directory">The recordings folder (<see cref="SessionLogs.RecordingDirectory"/>).</param>
    /// <returns>The entries, newest first (<see cref="Sort"/>).</returns>
    public static IReadOnlyList<ReplayEntry> Scan(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        List<ReplayEntry> entries = [];
        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("*" + SessionRecording.Extension))
        {
            entries.Add(Read(file));
        }

        return Sort(entries);
    }

    /// <summary>Newest first: by the recorded time, then by file name (later names first) so the order is total.</summary>
    /// <param name="entries">The entries.</param>
    public static IReadOnlyList<ReplayEntry> Sort(IEnumerable<ReplayEntry> entries) =>
    [
        .. (entries ?? []).OrderByDescending(e => e.Recorded).ThenByDescending(e => e.FileName, StringComparer.Ordinal),
    ];

    /// <summary>One file's entry, from its header.</summary>
    /// <param name="file">The recording.</param>
    public static ReplayEntry Read(FileInfo file)
    {
        ArgumentNullException.ThrowIfNull(file);
        DateTime fallback = FromFileName(file.Name) ?? file.LastWriteTime;
        try
        {
            InputLog log = InputLogCodec.FromFileBytes(File.ReadAllBytes(file.FullName));
            InputLogSession? session = log.Header.Session;
            if (session is null)
            {
                return new ReplayEntry(file.FullName, fallback, null, null, null, 0, null, null, file.Length,
                    "no session block (not a port sortie recording)");
            }

            DateTime recorded = DateTime.TryParse(
                session.RecordedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime utc)
                ? utc.ToLocalTime()
                : fallback;
            return new ReplayEntry(
                file.FullName,
                recorded,
                session.Kind,
                session.Kind == "custom" ? session.CustomSpec : session.MissionAsset,
                session.Aircraft,
                log.Header.StepCount ?? 0,
                session.Kills,
                session.EndReason,
                file.Length,
                null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            return new ReplayEntry(file.FullName, fallback, null, null, null, 0, null, null, file.Length, error.Message);
        }
    }

    /// <summary>The start time a recorder-made name carries (<c>session_YYYYMMDD_HHMMSS[_n].cyaclog</c>), or null.</summary>
    /// <param name="name">The file name.</param>
    public static DateTime? FromFileName(string name)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(name ?? string.Empty);
        if (!stem.StartsWith("session_", StringComparison.Ordinal) || stem.Length < "session_yyyyMMdd_HHmmss".Length)
        {
            return null;
        }

        return DateTime.TryParseExact(
            stem.AsSpan("session_".Length, "yyyyMMdd_HHmmss".Length),
            "yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal,
            out DateTime at)
            ? at
            : null;
    }
}
