using System.Text.Json.Serialization;

namespace CYAC.Port.Core.Data;

/// <summary>
/// <c>exe/tables/cockpit_radio.json</c>: the five DGROUP pointer tables the wingmen's radio calls pick their phrases
/// from (the three <c>seg 0x31F4</c> text emitters — <c>engagement_cockpit_advisory_text_show @image@0x22161</c>,
/// <c>engagement_cockpit_radio_text_emit @image@0x22269</c> and the nationality picker <c>@image@0x21F9E</c> of the
/// sighting call).
/// </summary>
/// <remarks>
/// The tables sit INSIDE the radio-chatter string zone (<c>image@0x3E324</c>), interleaved with the literals they
/// point at; before this document the string catalogue read straight through them and six literals came out with
/// pointer bytes glued on.  Each table is anchored by the instruction that indexes it (<c>readAt</c>), and two of them
/// overlap by design: the hit call's "shot by the player" table shares its last entry with the "bomber under fire"
/// table, and the nationality table's tail is what the era pairs index.  The text is a reading aid joined from the
/// image; <c>--verify</c> re-encodes the pointer words only.
/// </remarks>
public sealed class CockpitRadioTablesDto
{
    /// <summary>The tree path.</summary>
    public const string DataPath = "exe/tables/cockpit_radio.json";

    /// <summary>The format tag.</summary>
    public const string FormatTag = "cyac.table.cockpitRadio/1";

    /// <summary>Document kind and version.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>What the document is.</summary>
    [JsonPropertyName("about")]
    public string? About { get; init; }

    /// <summary>The pointer tables.</summary>
    [JsonPropertyName("tables")]
    public List<RadioPointerTableDto>? Tables { get; init; }
}

/// <summary>One DGROUP table of near pointers to phrase literals.</summary>
public sealed class RadioPointerTableDto
{
    /// <summary>The port's key for the table.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Who says these lines and when.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    /// <summary>Where the words are.</summary>
    [JsonPropertyName("source")]
    public DataSourceDto? Source { get; init; }

    /// <summary>The instructions that index the table (<c>image@</c>), the anchors the transform reads it from.</summary>
    [JsonPropertyName("readAt")]
    public List<string>? ReadAt { get; init; }

    /// <summary>The pointers, in table order.</summary>
    [JsonPropertyName("pointers")]
    public List<RadioPointerDto>? Pointers { get; init; }
}

/// <summary>One near pointer and the literal it names.</summary>
public sealed class RadioPointerDto
{
    /// <summary>The DGROUP offset the word holds — the literal's address in <c>exe/strings.json</c>.</summary>
    [JsonPropertyName("dgroup")]
    public string? Dgroup { get; init; }

    /// <summary>The literal, as a reading aid (the catalogue is the source).</summary>
    [JsonPropertyName("text")]
    public string? Text { get; init; }
}
