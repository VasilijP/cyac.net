using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CYAC.Port.Core.Sim;

// Wire format of a `.rpy` input log.  JSON, not a compact binary: the log is a DOCUMENT a person
// reads and hand-edits when a replay misbehaves ("step 5,652, key 0x1C make" is a debuggable line;
// a hex blob is not), as with the hex-string addresses in the data tree.  Event densities are low
// (a sortie can be a handful of events over tens of thousands of steps), so size is a non-issue; a
// compact form can be added behind the same codec if a session ever produces millions of samples.
//
// Field names are the domain names in camelCase; enums are strings; 16/64-bit seeds are "0x…"
// strings, magnitudes are numbers.

/// <summary>Wire format of one input landmark.</summary>
#pragma warning disable CS1591
public sealed class InputEventDto
{
    [JsonPropertyName("step")]
    public uint Step { get; init; }

    [JsonPropertyName("slot")]
    public int Slot { get; init; }

    [JsonPropertyName("device")]
    public string? Device { get; init; }

    /// <summary>Key events: the scancode, break flag in bit 7.</summary>
    [JsonPropertyName("scancode")]
    public string? Scancode { get; init; }

    /// <summary>Joystick events: axis X, 0..1023 (512 = centre).</summary>
    [JsonPropertyName("axisX")]
    public int? AxisX { get; init; }

    /// <summary>Joystick events: axis Y, 0..1023 (512 = centre).</summary>
    [JsonPropertyName("axisY")]
    public int? AxisY { get; init; }

    /// <summary>Mouse events: screen X, 0..319.</summary>
    [JsonPropertyName("x")]
    public int? X { get; init; }

    /// <summary>Mouse events: screen Y, 0..199.</summary>
    [JsonPropertyName("y")]
    public int? Y { get; init; }

    /// <summary>Pressed buttons, by name.</summary>
    [JsonPropertyName("buttons")]
    public List<string>? Buttons { get; init; }

    // The engine switch's target kernel (device "Kernel" only).
    [JsonPropertyName("kernel")]
    public string? Kernel { get; init; }

    // CookedKey events: the cooked key word ("0x000D").
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    // Control events: which control.
    [JsonPropertyName("control")]
    public string? Control { get; init; }

    // Control events: its value.
    [JsonPropertyName("value")]
    public int? Value { get; init; }
}

// The combat kernel's era (CombatKernelEra), written only by a live-session recording.
public sealed class CombatKernelEraDto
{
    [JsonPropertyName("era")]
    public string? Era { get; init; }

    [JsonPropertyName("stepTicks")]
    public int StepTicks { get; init; }

    [JsonPropertyName("dtPolicy")]
    public string? DtPolicy { get; init; }

    [JsonPropertyName("streamPolicy")]
    public string? StreamPolicy { get; init; }

    [JsonPropertyName("ladderOrder")]
    public string? LadderOrder { get; init; }

    [JsonPropertyName("fieldSetHash")]
    public string? FieldSetHash { get; init; }
}

// InputLogSession on the wire.
public sealed class InputLogSessionDto
{
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("missionSlot")]
    public int? MissionSlot { get; init; }

    [JsonPropertyName("missionAsset")]
    public string? MissionAsset { get; init; }

    [JsonPropertyName("site")]
    public int Site { get; init; }

    [JsonPropertyName("difficulty")]
    public int Difficulty { get; init; }

    [JsonPropertyName("aircraft")]
    public string? Aircraft { get; init; }

    [JsonPropertyName("customSpec")]
    public string? CustomSpec { get; init; }

    [JsonPropertyName("fate")]
    public string? Fate { get; init; }

    [JsonPropertyName("fateHoldSeconds")]
    public double FateHoldSeconds { get; init; }

    [JsonPropertyName("aiSleepCapSeconds")]
    public int AiSleepCapSeconds { get; init; }

    [JsonPropertyName("admitterColdStart")]
    public bool AdmitterColdStart { get; init; }

    [JsonPropertyName("aiDtCarry")]
    public bool AiDtCarry { get; init; }

    [JsonPropertyName("gunnery")]
    public string? Gunnery { get; init; }

    [JsonPropertyName("bulletRadiusMilliFeet")]
    public int? BulletRadiusMilliFeet { get; init; }

    [JsonPropertyName("bulletPowerPermille")]
    public int? BulletPowerPermille { get; init; }

    [JsonPropertyName("armourKappaMilli")]
    public int? ArmourKappaMilli { get; init; }

    [JsonPropertyName("gunneryRegions")]
    public int[]? GunneryRegions { get; init; }

    [JsonPropertyName("hitModel")]
    public string? HitModel { get; init; }

    [JsonPropertyName("aiAmmoFactorPermille")]
    public int? AiAmmoFactorPermille { get; init; }

    [JsonPropertyName("modelScalePermille")]
    public int? ModelScalePermille { get; init; }

    [JsonPropertyName("modelScaleLaw")]
    public string? ModelScaleLaw { get; init; }

    [JsonPropertyName("propToughnessPermille")]
    public int? PropToughnessPermille { get; init; }

    /// <summary>The collision law word.</summary>
    [JsonPropertyName("collision")]
    public string? Collision { get; init; }

    /// <summary>The AI-aim law word.</summary>
    [JsonPropertyName("aiAim")]
    public string? AiAim { get; init; }

    /// <summary>The AI-aim law's exponent, ‰.</summary>
    [JsonPropertyName("aiAimScaleExponentPermille")]
    public int? AiAimScaleExponentPermille { get; init; }

    /// <summary>The collision-scenery knob.</summary>
    [JsonPropertyName("collisionScenery")]
    public bool? CollisionScenery { get; init; }

    /// <summary>The collision-ai-ai knob.</summary>
    [JsonPropertyName("collisionAiAi")]
    public bool? CollisionAiAi { get; init; }

    /// <summary>The ai-aim-sigma table, 1/1000 mrad, Easy..Expert.</summary>
    [JsonPropertyName("aiAimSigmaMilliMrad")]
    public int[]? AiAimSigmaMilliMrad { get; init; }

    /// <summary>The ai-lead-fraction table, 1/1000, Easy..Expert.</summary>
    [JsonPropertyName("aiLeadFractionMilli")]
    public int[]? AiLeadFractionMilli { get; init; }

    [JsonPropertyName("foeHitPoints")]
    public int FoeHitPoints { get; init; }

    [JsonPropertyName("playerDeathAtSeconds")]
    public double PlayerDeathAtSeconds { get; init; }

    [JsonPropertyName("debriefAtSeconds")]
    public double DebriefAtSeconds { get; init; }

    [JsonPropertyName("missionKills")]
    public int MissionKills { get; init; }

    [JsonPropertyName("portVersion")]
    public string? PortVersion { get; init; }

    [JsonPropertyName("dataIdentity")]
    public string? DataIdentity { get; init; }

    [JsonPropertyName("dataDistribution")]
    public string? DataDistribution { get; init; }

    [JsonPropertyName("hostPlatform")]
    public string? HostPlatform { get; init; }

    [JsonPropertyName("runtime")]
    public string? Runtime { get; init; }

    [JsonPropertyName("recordedUtc")]
    public string? RecordedUtc { get; init; }

    [JsonPropertyName("finalStateHash")]
    public string? FinalStateHash { get; init; }

    [JsonPropertyName("endReason")]
    public string? EndReason { get; init; }

    [JsonPropertyName("kills")]
    public int? Kills { get; init; }
}

// The float era (FloatKernelEra), written only for a log with a ClassicFloat or FreeFloat segment.
public sealed class FloatKernelEraDto
{
    [JsonPropertyName("era")]
    public string? Era { get; init; }

    [JsonPropertyName("freeEra")]
    public string? FreeEra { get; init; }

    [JsonPropertyName("subStepTicks")]
    public int SubStepTicks { get; init; }

    [JsonPropertyName("trig")]
    public string? Trig { get; init; }

    [JsonPropertyName("freeTrig")]
    public string? FreeTrig { get; init; }

    [JsonPropertyName("fieldSetHash")]
    public string? FieldSetHash { get; init; }
}

/// <summary>Wire format of one stream's generator state inside a checkpoint.</summary>
public sealed class RandomStreamStateDto
{
    [JsonPropertyName("stream")]
    public string? Stream { get; init; }

    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    /// <summary>LFSR16 streams: the 16-bit state word.</summary>
    [JsonPropertyName("word")]
    public string? Word { get; init; }

    /// <summary>xoshiro256** streams: the four state words.</summary>
    [JsonPropertyName("state")]
    public List<string>? State { get; init; }

    /// <summary>Bits drawn (LFSR) or 64-bit draws made (xoshiro).</summary>
    [JsonPropertyName("draws")]
    public long Draws { get; init; }
}

/// <summary>Wire format of the whole random kernel inside a checkpoint.</summary>
public sealed class RandomStreamsStateDto
{
    [JsonPropertyName("simMode")]
    public string? SimMode { get; init; }

    [JsonPropertyName("streams")]
    public List<RandomStreamStateDto>? Streams { get; init; }
}

/// <summary>Wire format of the tick clock inside a checkpoint.</summary>
public sealed class TickClockStateDto
{
    [JsonPropertyName("step")]
    public ulong Step { get; init; }

    [JsonPropertyName("frameTimeAccumulator")]
    public uint FrameTimeAccumulator { get; init; }

    [JsonPropertyName("compression")]
    public string? Compression { get; init; }

    [JsonPropertyName("compressionMode")]
    public string? CompressionMode { get; init; }

    /// <summary>Derived from the accumulator; written for readability, ignored on read.</summary>
    [JsonPropertyName("masterFrameCounter")]
    public int? MasterFrameCounter { get; init; }

    /// <summary>Derived from the accumulator; written for readability, ignored on read.</summary>
    [JsonPropertyName("frameCountScaled")]
    public int? FrameCountScaled { get; init; }
}

/// <summary>Wire format of a replay checkpoint.</summary>
public sealed class InputLogCheckpointDto
{
    [JsonPropertyName("step")]
    public uint Step { get; init; }

    [JsonPropertyName("clock")]
    public TickClockStateDto? Clock { get; init; }

    [JsonPropertyName("random")]
    public RandomStreamsStateDto? Random { get; init; }

    [JsonPropertyName("simStateHash")]
    public string? SimStateHash { get; init; }
}

/// <summary>Wire format of the flight kernel's era descriptor inside a log header.</summary>
public sealed class FlightKernelEraDto
{
    [JsonPropertyName("era")]
    public string? Era { get; init; }

    [JsonPropertyName("stepTicks")]
    public int StepTicks { get; init; }

    [JsonPropertyName("dtPolicy")]
    public string? DtPolicy { get; init; }

    [JsonPropertyName("streamPolicy")]
    public string? StreamPolicy { get; init; }

    /// <summary>The first 8 bytes of the SHA-256 of the kernel's field-set manifest.</summary>
    [JsonPropertyName("fieldSetHash")]
    public string? FieldSetHash { get; init; }
}

/// <summary>Wire format of a whole input log — <c>&lt;name&gt;.rpy</c>.</summary>
public sealed class InputLogDto
{
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; init; }

    [JsonPropertyName("kernelEra")]
    public string? KernelEra { get; init; }

    [JsonPropertyName("stepTicks")]
    public int StepTicks { get; init; }

    [JsonPropertyName("compressionMode")]
    public string? CompressionMode { get; init; }

    /// <summary><see cref="InputLogHeader.FlightKernel"/>.</summary>
    [JsonPropertyName("flightKernel")]
    public FlightKernelEraDto? FlightKernel { get; init; }

    // Both null (and so omitted) on a classic log, whose JSON is therefore unchanged byte for byte.
    [JsonPropertyName("initialKernel")]
    public string? InitialKernel { get; init; }

    [JsonPropertyName("floatKernel")]
    public FloatKernelEraDto? FloatKernel { get; init; }

    [JsonPropertyName("masterSeed")]
    public string? MasterSeed { get; init; }

    [JsonPropertyName("simSeedWord")]
    public string? SimSeedWord { get; init; }

    [JsonPropertyName("simStreamMode")]
    public string? SimStreamMode { get; init; }

    [JsonPropertyName("streamPolicies")]
    public Dictionary<string, string>? StreamPolicies { get; init; }

    [JsonPropertyName("stepCount")]
    public uint? StepCount { get; init; }

    /// <summary><see cref="InputLogHeader.OpensIdleSteps"/>.</summary>
    [JsonPropertyName("opensIdleSteps")]
    public bool OpensIdleSteps { get; init; }

    /// <summary><see cref="InputLogHeader.IdleStepCount"/>.</summary>
    [JsonPropertyName("idleStepCount")]
    public uint? IdleStepCount { get; init; }

    /// <summary><see cref="InputLogHeader.SourceIdleInstrThreshold"/>.</summary>
    [JsonPropertyName("sourceIdleInstrThreshold")]
    public uint? SourceIdleInstrThreshold { get; init; }

    [JsonPropertyName("notes")]
    public string? Notes { get; init; }

    /// <summary><see cref="InputLogHeader.CombatKernel"/>; null (omitted) in an older log.</summary>
    [JsonPropertyName("combatKernel")]
    public CombatKernelEraDto? CombatKernel { get; init; }

    /// <summary><see cref="InputLogHeader.Session"/>; null (omitted) in an older log.</summary>
    [JsonPropertyName("session")]
    public InputLogSessionDto? Session { get; init; }

    [JsonPropertyName("events")]
    public List<InputEventDto>? Events { get; init; }

    [JsonPropertyName("checkpoints")]
    public List<InputLogCheckpointDto>? Checkpoints { get; init; }
}
#pragma warning restore CS1591

/// <summary>
/// The source-generated serialisation context for input logs — the same no-reflection doctrine as
/// <c>Data/PortDataJson.cs</c>, kept separate because a replay is not a data-tree document.
/// </summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InputLogDto))]
public sealed partial class InputLogJsonContext : JsonSerializerContext
{
    private static readonly JsonSerializerOptions ReadableOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The context every input log is written and read through.</summary>
    public static InputLogJsonContext Readable { get; } = new(ReadableOptions);
}
