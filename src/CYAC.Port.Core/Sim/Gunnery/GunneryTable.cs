using System.Text.Json;
using System.Text.Json.Serialization;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>
/// Precise gunnery — the REAL-GUN TABLE (<c>Sim/Gunnery/gunnery.json</c>, embedded): per historical gun its muzzle
/// velocity, cyclic rate, projectile and drag, dispersion; per aircraft the battery each game weapon slot carries.
/// </summary>
/// <remarks>
/// <para>
/// PORT-AUTHORED knowledge about the historical weapons.  Nothing in it is extracted from the executable or the libraries; every number
/// carries an <c>external:</c> source or is marked <c>hypothesis</c> in the document itself.  The game's own weapon
/// table (<c>data/exe/weapons.json</c>: <c>damageScale</c>, <c>damageMultiplier</c>, <c>ammoPerShot</c>) stays the
/// authority for hit power.
/// </para>
/// <para>
/// <b>Units.</b>  The document is metric (m/s, g, mm, mrad, rpm); the world is FEET and the module's clock is seconds.
/// The conversion happens HERE, once, at load (<see cref="GunSpec"/>), and nowhere else — a test pins it.
/// </para>
/// </remarks>
public sealed class GunneryTable
{
    /// <summary>The embedded resource's logical name.</summary>
    public const string ResourceName = "CYAC.Port.Core.Sim.Gunnery.gunnery.json";

    /// <summary>The document format word this loader reads.</summary>
    public const string Format = "cyac-port-gunnery/1";

    /// <summary>Feet per metre: 1 / 0.3048 (<c>platform</c>: the international foot, exact).</summary>
    public const double FeetPerMetre = 1.0 / 0.3048;

    /// <summary>ISA sea-level air density, kg/m³ (<c>platform</c>: ICAO standard atmosphere).</summary>
    public const double SeaLevelDensity = 1.225;

    private static readonly Lazy<GunneryTable> Embedded = new(() => Parse(ReadEmbedded()));

    private readonly Dictionary<string, BatteryRow> _byName = new(StringComparer.Ordinal);

    private readonly Dictionary<string, ToughnessRow> _toughness = new(StringComparer.Ordinal);

    /// <summary>The <c>era</c> word of the WW2 propeller-era prototypes, whose toughness the <c>prop-toughness</c>
    /// knob sets.</summary>
    public const string PropEra = "ww2-prop";

    private GunneryTable(GunneryDocumentDto document)
    {
        Document = document;
        Dictionary<string, GunSpec> guns = new(StringComparer.Ordinal);
        foreach ((string id, GunDto dto) in document.Guns ?? [])
        {
            guns[id] = GunSpec.FromDto(id, dto);
        }

        Guns = guns;
        foreach ((string name, AircraftDto aircraft) in document.Aircraft ?? [])
        {
            // The toughness row (every aircraft entry, armed or not: the L-5 has no slots but a toughness).
            double toughness = aircraft.Toughness ?? 1.0;
            if (!double.IsFinite(toughness) || toughness < 0.0)
            {
                throw new InvalidDataException($"gunnery.json: {name} has a toughness of {toughness}.");
            }

            bool propEra = aircraft.Era switch
            {
                null => false,
                PropEra => true,
                _ => throw new InvalidDataException($"gunnery.json: {name} names an unknown era \"{aircraft.Era}\"."),
            };
            _toughness[name] = new ToughnessRow(toughness, propEra);

            if (aircraft.Slots is null)
            {
                continue;   // the `_about` entry
            }

            Dictionary<int, BatterySpec> slots = [];
            foreach ((string slotKey, SlotDto slot) in aircraft.Slots)
            {
                int slotIndex = int.Parse(slotKey, System.Globalization.CultureInfo.InvariantCulture);
                if (slot.Gun is null || !guns.TryGetValue(slot.Gun, out GunSpec? gun))
                {
                    throw new InvalidDataException($"gunnery.json: {name} slot {slotKey} names an unknown gun \"{slot.Gun}\".");
                }

                int[] rounds = slot.RoundsPerGun ?? [];
                if (rounds.Length != slot.Count || slot.Count <= 0)
                {
                    throw new InvalidDataException(
                        $"gunnery.json: {name} slot {slotKey} has count {slot.Count} but {rounds.Length} magazine(s).");
                }

                slots[slotIndex] = new BatterySpec(name, slotIndex, gun, slot.Count, rounds, slot.TracerEvery);
            }

            BatteryRow row = new BatteryRow(name, slots);
            _byName[name] = row;
            foreach (string alias in aircraft.Aliases ?? [])
            {
                _byName[alias] = row;
                _toughness[alias] = _toughness[name];   // The player's aircraft key reads its prototype's toughness
            }
        }
    }

    /// <summary>The parsed document, for the schema test.</summary>
    public GunneryDocumentDto Document { get; }

    /// <summary>Every gun, by its id (<c>an_m2</c>, <c>mg151_20</c>, …), already in feet and seconds.</summary>
    public IReadOnlyDictionary<string, GunSpec> Guns { get; }

    /// <summary>The table embedded in the assembly (parsed once).</summary>
    public static GunneryTable Default => Embedded.Value;

    /// <summary>The embedded document's text.</summary>
    public static string ReadEmbedded()
    {
        using Stream stream = typeof(GunneryTable).Assembly.GetManifestResourceStream(ResourceName)
                              ?? throw new InvalidOperationException($"embedded resource {ResourceName} is missing.");
        using StreamReader reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Parses a document (the embedded one, or a test's).</summary>
    /// <param name="json">The JSON text.</param>
    public static GunneryTable Parse(string json)
    {
        GunneryDocumentDto document = JsonSerializer.Deserialize<GunneryDocumentDto>(json)
                                      ?? throw new InvalidDataException("gunnery.json is empty.");
        if (!string.Equals(document.Format, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"gunnery.json format \"{document.Format}\", expected \"{Format}\".");
        }

        return new GunneryTable(document);
    }

    /// <summary>
    /// The battery one aircraft carries in one game weapon slot, by the engagement-prototype name (<c>P-51D</c>) or a
    /// player aircraft key alias (<c>p51</c>); null when the table has none (a guided slot, an unarmed type).
    /// </summary>
    /// <param name="aircraft">The prototype name or alias.</param>
    /// <param name="slot">The game's weapon slot.</param>
    public BatterySpec? Battery(string? aircraft, int slot) =>
        aircraft is not null && _byName.TryGetValue(aircraft, out BatteryRow? row) && row.Slots.TryGetValue(slot, out BatterySpec? b)
            ? b
            : null;

    /// <summary>Every slot battery an aircraft name or alias carries.</summary>
    /// <param name="aircraft">The prototype name or alias.</param>
    public IReadOnlyDictionary<int, BatterySpec> Batteries(string aircraft) =>
        _byName.TryGetValue(aircraft, out BatteryRow? row) ? row.Slots : new Dictionary<int, BatterySpec>();

    /// <summary>
    /// The TOUGHNESS of a victim (by engagement-prototype name): the factor on every bullet's damage dealt TO it,
    /// <c>toughness × (prop era? propToughness: 1)</c> — the document's per-prototype <c>toughness</c> (absent = 1.0)
    /// times the <c>prop-toughness</c> knob for the prototypes marked <c>"era": "ww2-prop"</c>.  An unknown name is
    /// 1.0.
    /// </summary>
    /// <param name="prototypeName">
    /// The victim's engagement-prototype name (<c>FW-190A</c>) or a player aircraft key alias (<c>fw190</c>), or null.
    /// </param>
    /// <param name="propToughnessPermille">The <c>prop-toughness</c> knob, ‰.</param>
    /// <returns>The factor; exactly 1.0 for every jet and for the props at 1000 ‰ (so the law is byte-inert there).</returns>
    public double Toughness(string? prototypeName, int propToughnessPermille)
    {
        if (prototypeName is null || !_toughness.TryGetValue(prototypeName, out ToughnessRow row))
        {
            return 1.0;
        }

        return row.PropEra && propToughnessPermille != 1000
            ? row.Factor * (Math.Max(0, propToughnessPermille) / 1000.0)
            : row.Factor;
    }

    /// <summary>Whether a prototype name is marked WW2 prop era (the <c>prop-toughness</c> knob applies to
    /// it).</summary>
    /// <param name="prototypeName">The engagement-prototype name.</param>
    public bool IsPropEra(string prototypeName) =>
        _toughness.TryGetValue(prototypeName, out ToughnessRow row) && row.PropEra;

    /// <summary>Whether a name or alias is in the table.</summary>
    /// <param name="aircraft">The name.</param>
    public bool Knows(string aircraft) => _byName.ContainsKey(aircraft);

    private sealed record BatteryRow(string Name, IReadOnlyDictionary<int, BatterySpec> Slots);

    private readonly record struct ToughnessRow(double Factor, bool PropEra);
}

/// <summary>One historical gun, converted to the world's units (feet, seconds, radians) at load.</summary>
/// <param name="Id">The table key.</param>
/// <param name="Name">The descriptive name.</param>
/// <param name="MuzzleVelocityFps">The muzzle velocity, ft/s.</param>
/// <param name="CyclicRpm">Rounds per minute per gun.</param>
/// <param name="CaliberFeet">The projectile diameter, feet.</param>
/// <param name="ProjectileMassKg">The projectile mass, kg.</param>
/// <param name="DragCd">The flat drag coefficient.</param>
/// <param name="DispersionSigmaRad">One standard deviation of the angular error per axis, radians.</param>
/// <param name="SeaLevelDragPerFoot">
/// <c>k = ρ₀·Cd·A / (2m)</c> at sea level, per FOOT: the drag law is <c>dv/dt = −k·ρ/ρ₀·|v|·v</c> with v in ft/s.
/// </param>
public sealed record GunSpec(
    string Id,
    string Name,
    double MuzzleVelocityFps,
    double CyclicRpm,
    double CaliberFeet,
    double ProjectileMassKg,
    double DragCd,
    double DispersionSigmaRad,
    double SeaLevelDragPerFoot)
{
    /// <summary>The interval between two rounds of ONE gun, seconds: <c>60 / rpm</c>.</summary>
    public double PeriodSeconds => 60.0 / CyclicRpm;

    /// <summary>Converts a document row — the one place metric becomes feet.</summary>
    /// <param name="id">The key.</param>
    /// <param name="dto">The row.</param>
    public static GunSpec FromDto(string id, GunDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        if (dto.MuzzleVelocityMps <= 0 || dto.CyclicRpm <= 0 || dto.ProjectileMassG <= 0 || dto.CaliberMm <= 0)
        {
            throw new InvalidDataException($"gunnery.json: gun {id} has a non-positive constant.");
        }

        double diameterMetres = dto.CaliberMm / 1000.0;
        double area = Math.PI * diameterMetres * diameterMetres / 4.0;
        double massKg = dto.ProjectileMassG / 1000.0;
        double kPerMetre = GunneryTable.SeaLevelDensity * dto.DragCd * area / (2.0 * massKg);
        return new GunSpec(
            id,
            dto.Name ?? id,
            dto.MuzzleVelocityMps * GunneryTable.FeetPerMetre,
            dto.CyclicRpm,
            diameterMetres * GunneryTable.FeetPerMetre,
            massKg,
            dto.DragCd,
            dto.DispersionSigmaMrad / 1000.0,
            kPerMetre / GunneryTable.FeetPerMetre);
    }
}

/// <summary>The guns one aircraft carries in one game weapon slot.</summary>
/// <param name="Aircraft">The table row it came from (the prototype name).</param>
/// <param name="Slot">The game's weapon slot.</param>
/// <param name="Gun">The gun.</param>
/// <param name="Count">How many of it.</param>
/// <param name="RoundsPerGun">The real per-gun magazines, in gun order.</param>
/// <param name="TracerEveryOverride">A belt's real tracer interval when the table knows one; null = the game's N.</param>
public sealed record BatterySpec(
    string Aircraft, int Slot, GunSpec Gun, int Count, IReadOnlyList<int> RoundsPerGun, int? TracerEveryOverride)
{
    /// <summary>The slot's whole load, rounds.</summary>
    public int TotalRounds => RoundsPerGun.Sum();

    /// <summary>The battery's rate, rounds per second (every gun together).</summary>
    public double RoundsPerSecond => Count * Gun.CyclicRpm / 60.0;
}

/// <summary>The document root.</summary>
public sealed class GunneryDocumentDto
{
    /// <summary>The format word.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>The guns, by id.</summary>
    [JsonPropertyName("guns")]
    public Dictionary<string, GunDto>? Guns { get; init; }

    /// <summary>The aircraft, by prototype name (one `_about` string entry is tolerated).</summary>
    [JsonPropertyName("aircraft")]
    [JsonConverter(typeof(AircraftMapConverter))]
    public Dictionary<string, AircraftDto>? Aircraft { get; init; }
}

/// <summary>One gun row (metric, as the document states it).</summary>
public sealed class GunDto
{
    /// <summary>The descriptive name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>The calibre, mm.</summary>
    [JsonPropertyName("caliberMm")]
    public double CaliberMm { get; init; }

    /// <summary>The muzzle velocity, m/s.</summary>
    [JsonPropertyName("muzzleVelocityMps")]
    public double MuzzleVelocityMps { get; init; }

    /// <summary>The cyclic rate, rounds per minute.</summary>
    [JsonPropertyName("cyclicRpm")]
    public double CyclicRpm { get; init; }

    /// <summary>The projectile mass, grams.</summary>
    [JsonPropertyName("projectileMassG")]
    public double ProjectileMassG { get; init; }

    /// <summary>The flat drag coefficient.</summary>
    [JsonPropertyName("dragCd")]
    public double DragCd { get; init; }

    /// <summary>The dispersion sigma, mrad.</summary>
    [JsonPropertyName("dispersionSigmaMrad")]
    public double DispersionSigmaMrad { get; init; }
}

/// <summary>One aircraft row.</summary>
public sealed class AircraftDto
{
    /// <summary>The player aircraft keys that name this row.</summary>
    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; init; }

    /// <summary>The slot batteries, keyed by the game slot index as a string.</summary>
    [JsonPropertyName("slots")]
    public Dictionary<string, SlotDto>? Slots { get; init; }

    /// <summary>The per-prototype factor on incoming bullet damage (absent = 1.0).</summary>
    [JsonPropertyName("toughness")]
    public double? Toughness { get; init; }

    /// <summary>The era word: <c>"ww2-prop"</c> (<see cref="GunneryTable.PropEra"/>) puts it under the
    /// <c>prop-toughness</c> knob.</summary>
    [JsonPropertyName("era")]
    public string? Era { get; init; }
}

/// <summary>One slot battery.</summary>
public sealed class SlotDto
{
    /// <summary>The gun id.</summary>
    [JsonPropertyName("gun")]
    public string? Gun { get; init; }

    /// <summary>How many guns.</summary>
    [JsonPropertyName("count")]
    public int Count { get; init; }

    /// <summary>The per-gun magazines.</summary>
    [JsonPropertyName("roundsPerGun")]
    public int[]? RoundsPerGun { get; init; }

    /// <summary>A real belt's tracer interval, when known.</summary>
    [JsonPropertyName("tracerEvery")]
    public int? TracerEvery { get; init; }
}

/// <summary>Reads the <c>aircraft</c> object, skipping its string-valued <c>_about</c> note.</summary>
internal sealed class AircraftMapConverter : JsonConverter<Dictionary<string, AircraftDto>>
{
    public override Dictionary<string, AircraftDto> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        Dictionary<string, AircraftDto> map = new(StringComparer.Ordinal);
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            map[property.Name] = property.Value.Deserialize<AircraftDto>(options)
                                 ?? throw new InvalidDataException($"gunnery.json: aircraft {property.Name} is empty.");
        }

        return map;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, AircraftDto> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
