using System.Globalization;
using System.Text.Json;

namespace CYAC.Port.Core.Sim.Recording;

/// <summary>
/// One flight's facts from the <c>&lt;trace&gt;.session.json</c> sidecar written beside an emulator flight trace:
/// what the flight trace's records do not carry — which mission container the
/// sortie flew, the custom-mission picks, the cloud deck.
/// </summary>
/// <param name="Step">The det step of the S0 record the facts were read at (the flight's first frame).</param>
/// <param name="MissionFile"><c>g_record_filename_buf [0xEF82]</c> — <c>"abb.s"</c>, <c>"free.s"</c>, ….</param>
/// <param name="RecordIndex"><c>g_record_index [0xEE2E]</c> — the scenario catalog line 0..49.</param>
/// <param name="Custom"><c>g_use_custom_mission_flag [0xEE04]</c> — a CREATE MISSION sortie.</param>
/// <param name="CustomPairCount">The pick pair count <c>[0xC2E2]</c> (the form's FLY exit).</param>
/// <param name="CustomValues">The 0x28-byte pick value array at <c>[0xC2E4]</c> (meaningful when <paramref name="Custom"/>).</param>
/// <param name="Era"><c>g_scenario_era_selector [0x2A0E]</c>.</param>
/// <param name="Aircraft"><c>g_active_aircraft_idx [0xC31A]</c>.</param>
/// <param name="Difficulty"><c>g_briefing_difficulty_idx [0xF10E]</c>.</param>
/// <param name="PrngState"><c>g_prng_state [0x07A8]</c> at that frame.</param>
/// <param name="SpawnOrigin"><c>g_mission_spawn_origin [0xEE34]</c> — X, Y, Z in object units (world × 256).</param>
/// <param name="CloudDeckActive"><c>g_cloud_deck_active_flag [0x3608]</c>.</param>
/// <param name="CloudObjectY">The first cloud object's Y (object units) through <c>[0xBC1E]</c>, or null.</param>
public sealed record EmulatorFlightFacts(
    uint Step,
    string MissionFile,
    int RecordIndex,
    bool Custom,
    int CustomPairCount,
    byte[] CustomValues,
    int Era,
    int Aircraft,
    int Difficulty,
    ushort PrngState,
    IReadOnlyList<int> SpawnOrigin,
    int CloudDeckActive,
    int? CloudObjectY)
{
    /// <summary>
    /// The picks' pairs only — the first <see cref="CustomPairCount"/> of the array; the rest of the 0x28 bytes is
    /// whatever the buffer held (zeros read as further "aircraft 0" pairs).
    /// </summary>
    public ReadOnlySpan<byte> CustomPairs => CustomValues.AsSpan(0, Math.Clamp(CustomPairCount * 2, 0, CustomValues.Length));

    /// <summary>The cloud deck's altitude in feet, or null when the scene spawned none.</summary>
    public int? CloudAltitudeFeet => CloudDeckActive != 0 && CloudObjectY is { } y ? y >> 8 : null;
}

/// <summary>The whole <c>cyac-session-facts</c> sidecar.</summary>
/// <param name="Path">Where it was read from.</param>
/// <param name="Recording">The <c>.evq</c> the leg replayed, as stamped.</param>
/// <param name="Flights">One entry per flight, in step order.</param>
public sealed record EmulatorSessionFacts(string Path, string? Recording, IReadOnlyList<EmulatorFlightFacts> Flights)
{
    /// <summary>The sidecar's <c>kind</c> value.</summary>
    public const string Kind = "cyac-session-facts";

    /// <summary>The sidecar path of a flight trace: <c>&lt;trace&gt;.session.json</c>.</summary>
    /// <param name="tracePath">The <c>.ftr</c> path.</param>
    public static string PathFor(string tracePath) => tracePath + ".session.json";

    /// <summary>The newest flight whose first frame is at or before <paramref name="step"/>, or null.</summary>
    /// <param name="step">A det step.</param>
    public EmulatorFlightFacts? FlightAt(uint step) =>
        Flights.Where(f => f.Step <= step).OrderBy(f => f.Step).LastOrDefault();

    /// <summary>Reads a sidecar.</summary>
    /// <param name="path">The file.</param>
    /// <exception cref="InvalidDataException">It is not a <c>cyac-session-facts</c> document.</exception>
    public static EmulatorSessionFacts Load(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("kind", out JsonElement kind) || kind.GetString() != Kind)
        {
            throw new InvalidDataException($"{path}: not a {Kind} sidecar.");
        }

        List<EmulatorFlightFacts> flights = [];
        foreach (JsonElement f in root.GetProperty("flights").EnumerateArray())
        {
            string hex = f.GetProperty("customValues").GetString() ?? string.Empty;
            byte[] values = new byte[hex.Length / 2];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }

            flights.Add(new EmulatorFlightFacts(
                f.GetProperty("step").GetUInt32(),
                f.GetProperty("missionFile").GetString() ?? string.Empty,
                f.GetProperty("recordIndex").GetInt32(),
                f.GetProperty("custom").GetBoolean(),
                f.GetProperty("customPairCount").GetInt32(),
                values,
                f.GetProperty("era").GetInt32(),
                f.GetProperty("aircraft").GetInt32(),
                f.GetProperty("difficulty").GetInt32(),
                (ushort)f.GetProperty("prngState").GetInt32(),
                [.. f.GetProperty("spawnOrigin").EnumerateArray().Select(v => v.GetInt32())],
                f.GetProperty("cloudDeckActive").GetInt32(),
                f.GetProperty("cloudObjectY").ValueKind == JsonValueKind.Null ? null : f.GetProperty("cloudObjectY").GetInt32()));
        }

        string? recording = root.TryGetProperty("recording", out JsonElement r) && r.ValueKind == JsonValueKind.String
            ? r.GetString()
            : null;
        return new EmulatorSessionFacts(path, recording, flights);
    }
}
