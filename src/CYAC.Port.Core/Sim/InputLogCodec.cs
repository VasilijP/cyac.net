using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using CYAC.Port.Core.Sim.Combat;
using CYAC.Port.Core.Sim.Flight;
using CYAC.Port.Core.Sim.Flight.Float;

namespace CYAC.Port.Core.Sim;

/// <summary>
/// Reads and writes <see cref="InputLog"/> documents (JSON).
/// </summary>
/// <remarks>
/// A log written and read back is the same log, event for event and checkpoint for checkpoint.
/// </remarks>
public static class InputLogCodec
{
    /// <summary>The document's <c>format</c> tag.</summary>
    public const string FormatTag = "cyac.input-log/1";

    /// <summary>The <c>about</c> line every written log carries.</summary>
    public const string About =
        "CYAC port replay: step-indexed input landmarks + the seeds that reproduce the mission.";

    /// <summary>Writes a log as JSON.</summary>
    /// <param name="log">The log to write.</param>
    /// <param name="stream">The destination.</param>
    public static void Write(InputLog log, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(stream);
        JsonSerializer.Serialize(stream, ToDto(log), InputLogJsonContext.Readable.InputLogDto);
    }

    /// <summary>Serialises a log to a JSON string.</summary>
    /// <param name="log">The log to write.</param>
    public static string ToJson(InputLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        return JsonSerializer.Serialize(ToDto(log), InputLogJsonContext.Readable.InputLogDto);
    }

    /// <summary>Reads a log from JSON.</summary>
    /// <param name="stream">The document stream.</param>
    /// <exception cref="InvalidDataException">The document is empty or malformed.</exception>
    public static InputLog Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        InputLogDto dto;
        try
        {
            dto = JsonSerializer.Deserialize(stream, InputLogJsonContext.Readable.InputLogDto)
                  ?? throw new InvalidDataException("the input log document is empty.");
        }
        catch (JsonException error)
        {
            // A truncated or corrupt document is refused with one exception type.
            throw new InvalidDataException($"the input log is not valid JSON: {error.Message}", error);
        }

        return FromDto(dto);
    }

    /// <summary>Reads a log from a JSON string.</summary>
    /// <param name="json">The document text.</param>
    /// <exception cref="InvalidDataException">The document is empty or malformed.</exception>
    public static InputLog FromJson(string json)
    {
        InputLogDto dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, InputLogJsonContext.Readable.InputLogDto)
                  ?? throw new InvalidDataException("the input log document is empty.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"the input log is not valid JSON: {error.Message}", error);
        }

        return FromDto(dto);
    }

    /// <summary>
    /// Reads a log from its file bytes: gzip (a <c>.cyaclog</c> the recorder wrote) or plain
    /// JSON (a hand-edited or older log), told apart by the gzip magic <c>1F 8B</c>.
    /// </summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <exception cref="InvalidDataException">The file is empty, truncated or not an input log.</exception>
    public static InputLog FromFileBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            using MemoryStream inflated = new MemoryStream();
            try
            {
                using GZipStream gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                gzip.CopyTo(inflated);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"the input log's gzip stream is corrupt: {error.Message}", error);
            }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException("the input log's gzip stream is truncated.", error);
            }

            inflated.Position = 0;
            return Read(inflated);
        }

        using MemoryStream plain = new MemoryStream(bytes);
        return Read(plain);
    }

    /// <summary>The log as a gzip-compressed JSON document (the recorder's file format).</summary>
    /// <param name="log">The log.</param>
    /// <param name="rawBytes">The uncompressed JSON length, for the size guard.</param>
    public static byte[] ToGzipBytes(InputLog log, out long rawBytes)
    {
        ArgumentNullException.ThrowIfNull(log);
        using MemoryStream json = new MemoryStream();
        Write(log, json);
        rawBytes = json.Length;
        json.Position = 0;
        using MemoryStream packed = new MemoryStream();
        using (GZipStream gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            json.CopyTo(gzip);
        }

        return packed.ToArray();
    }

    private static InputLogDto ToDto(InputLog log)
    {
        InputLogHeader header = log.Header;
        Dictionary<string, string> policies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (RandomStreamId id in RandomStreamCatalog.All)
        {
            policies[RandomStreamCatalog.Name(id)] = header.Random.PolicyFor(id).ToString();
        }

        return new InputLogDto
        {
            Format = FormatTag,
            About = About,
            FormatVersion = header.FormatVersion,
            KernelEra = header.KernelEra,
            StepTicks = header.StepTicks,
            CompressionMode = header.CompressionMode.ToString(),
            FlightKernel = header.FlightKernel is { } kernel
                ? new FlightKernelEraDto
                {
                    Era = kernel.Era,
                    StepTicks = kernel.StepTicks,
                    DtPolicy = kernel.DtPolicy.ToString(),
                    StreamPolicy = kernel.StreamPolicy,
                    FieldSetHash = kernel.FieldSetHash,
                }
                : null,
            InitialKernel = header.InitialKernel?.ToString(),
            FloatKernel = header.FloatKernel is { } era
                ? new FloatKernelEraDto
                {
                    Era = era.Era,
                    FreeEra = era.FreeEra,
                    SubStepTicks = era.SubStepTicks,
                    Trig = era.Trig,
                    FreeTrig = era.FreeTrig,
                    FieldSetHash = era.FieldSetHash,
                }
                : null,
            MasterSeed = Hex64(header.Random.MasterSeed),
            SimSeedWord = header.Random.SimSeedWord is { } word ? Hex16(word) : null,
            SimStreamMode = header.Random.SimMode.ToString(),
            StreamPolicies = policies,
            StepCount = header.StepCount,
            OpensIdleSteps = header.OpensIdleSteps,
            IdleStepCount = header.IdleStepCount,
            SourceIdleInstrThreshold = header.SourceIdleInstrThreshold,
            Notes = header.Notes,
            CombatKernel = header.CombatKernel is { } combat
                ? new CombatKernelEraDto
                {
                    Era = combat.Era,
                    StepTicks = combat.StepTicks,
                    DtPolicy = combat.DtPolicy.ToString(),
                    StreamPolicy = combat.StreamPolicy,
                    LadderOrder = combat.LadderOrder,
                    FieldSetHash = combat.FieldSetHash,
                }
                : null,
            Session = header.Session is { } session ? ToDto(session) : null,
            Events = log.Events.Select(ToDto).ToList(),
            Checkpoints = log.Checkpoints.Count == 0
                ? null
                : log.Checkpoints.Select(ToDto).ToList(),
        };
    }

    private static InputEventDto ToDto(InputEvent e) => e switch
    {
        KeyInputEvent key => new InputEventDto
        {
            Step = key.Step,
            Slot = key.Slot,
            Device = InputDevice.Key.ToString(),
            Scancode = Hex8(key.Scancode),
        },
        JoystickInputEvent stick => new InputEventDto
        {
            Step = stick.Step,
            Slot = stick.Slot,
            Device = InputDevice.Joystick.ToString(),
            AxisX = stick.AxisX,
            AxisY = stick.AxisY,
            Buttons = FlagNames((int)stick.Buttons, JoystickButtonNames),
        },
        MouseInputEvent mouse => new InputEventDto
        {
            Step = mouse.Step,
            Slot = mouse.Slot,
            Device = InputDevice.Mouse.ToString(),
            X = mouse.X,
            Y = mouse.Y,
            Buttons = FlagNames((int)mouse.Buttons, MouseButtonNames),
        },
        KernelSwitchInputEvent kernel => new InputEventDto
        {
            Step = kernel.Step,
            Slot = kernel.Slot,
            Device = InputDevice.Kernel.ToString(),
            Kernel = kernel.To.ToString(),
        },
        StickInputEvent stick => new InputEventDto
        {
            Step = stick.Step,
            Slot = stick.Slot,
            Device = InputDevice.Stick.ToString(),
            X = stick.X,
            Y = stick.Y,
        },
        CookedKeyInputEvent key => new InputEventDto
        {
            Step = key.Step,
            Slot = key.Slot,
            Device = InputDevice.CookedKey.ToString(),
            Key = "0x" + key.Key.ToString("X4", CultureInfo.InvariantCulture),
        },
        ControlInputEvent control => new InputEventDto
        {
            Step = control.Step,
            Slot = control.Slot,
            Device = InputDevice.Control.ToString(),
            Control = control.Kind.ToString(),
            Value = control.Value,
        },
        ViewInputEvent view => new InputEventDto
        {
            Step = view.Step,
            Slot = view.Slot,
            Device = InputDevice.View.ToString(),
            Value = view.View,
        },
        ZoomInputEvent zoom => new InputEventDto
        {
            Step = zoom.Step,
            Slot = zoom.Slot,
            Device = InputDevice.Zoom.ToString(),
            Value = zoom.Level,
        },
        _ => throw new InvalidDataException($"unknown input event type {e.GetType().Name}"),
    };

    private static InputLogSessionDto ToDto(InputLogSession s) => new()
    {
        Kind = s.Kind,
        MissionSlot = s.MissionSlot,
        MissionAsset = s.MissionAsset,
        Site = s.Site,
        Difficulty = s.Difficulty,
        Aircraft = s.Aircraft,
        CustomSpec = s.CustomSpec,
        Fate = s.Fate,
        FateHoldSeconds = s.FateHoldSeconds,
        AiSleepCapSeconds = s.AiSleepCapSeconds,
        AdmitterColdStart = s.AdmitterColdStart,
        AiDtCarry = s.AiDtCarry,
        Gunnery = s.Gunnery,
        BulletRadiusMilliFeet = s.BulletRadiusMilliFeet,
        BulletPowerPermille = s.BulletPowerPermille,
        ArmourKappaMilli = s.ArmourKappaMilli,
        GunneryRegions = s.GunneryRegions,
        HitModel = s.HitModel,
        AiAmmoFactorPermille = s.AiAmmoFactorPermille,
        ModelScalePermille = s.ModelScalePermille,
        ModelScaleLaw = s.ModelScaleLaw,
        PropToughnessPermille = s.PropToughnessPermille,
        Collision = s.Collision,
        AiAim = s.AiAim,
        AiAimScaleExponentPermille = s.AiAimScaleExponentPermille,
        CollisionScenery = s.CollisionScenery,
        CollisionAiAi = s.CollisionAiAi,
        AiAimSigmaMilliMrad = s.AiAimSigmaMilliMrad,
        AiLeadFractionMilli = s.AiLeadFractionMilli,
        FoeHitPoints = s.FoeHitPoints,
        PlayerDeathAtSeconds = s.PlayerDeathAtSeconds,
        DebriefAtSeconds = s.DebriefAtSeconds,
        MissionKills = s.MissionKills,
        PortVersion = s.PortVersion,
        DataIdentity = s.DataIdentity,
        DataDistribution = s.DataDistribution,
        HostPlatform = s.HostPlatform,
        Runtime = s.Runtime,
        RecordedUtc = s.RecordedUtc,
        FinalStateHash = s.FinalStateHash,
        EndReason = s.EndReason,
        Kills = s.Kills,
    };

    private static InputLogSession FromDto(InputLogSessionDto d) => new()
    {
        Kind = d.Kind ?? "mission",
        MissionSlot = d.MissionSlot,
        MissionAsset = d.MissionAsset,
        Site = d.Site,
        Difficulty = d.Difficulty,
        Aircraft = d.Aircraft,
        CustomSpec = d.CustomSpec,
        Fate = d.Fate ?? "on",
        FateHoldSeconds = d.FateHoldSeconds,
        AiSleepCapSeconds = d.AiSleepCapSeconds,
        AdmitterColdStart = d.AdmitterColdStart,
        AiDtCarry = d.AiDtCarry,
        Gunnery = d.Gunnery,
        BulletRadiusMilliFeet = d.BulletRadiusMilliFeet,
        BulletPowerPermille = d.BulletPowerPermille,
        ArmourKappaMilli = d.ArmourKappaMilli,
        GunneryRegions = d.GunneryRegions,
        HitModel = d.HitModel,
        AiAmmoFactorPermille = d.AiAmmoFactorPermille,
        ModelScalePermille = d.ModelScalePermille,
        ModelScaleLaw = d.ModelScaleLaw,
        PropToughnessPermille = d.PropToughnessPermille,
        Collision = d.Collision,
        AiAim = d.AiAim,
        AiAimScaleExponentPermille = d.AiAimScaleExponentPermille,
        CollisionScenery = d.CollisionScenery,
        CollisionAiAi = d.CollisionAiAi,
        AiAimSigmaMilliMrad = d.AiAimSigmaMilliMrad,
        AiLeadFractionMilli = d.AiLeadFractionMilli,
        FoeHitPoints = d.FoeHitPoints,
        PlayerDeathAtSeconds = d.PlayerDeathAtSeconds,
        DebriefAtSeconds = d.DebriefAtSeconds,
        MissionKills = d.MissionKills,
        PortVersion = d.PortVersion,
        DataIdentity = d.DataIdentity,
        DataDistribution = d.DataDistribution,
        HostPlatform = d.HostPlatform,
        Runtime = d.Runtime,
        RecordedUtc = d.RecordedUtc,
        FinalStateHash = d.FinalStateHash,
        EndReason = d.EndReason,
        Kills = d.Kills,
    };

    private static InputLogCheckpointDto ToDto(InputLogCheckpoint checkpoint) => new()
    {
        Step = checkpoint.Step,
        Clock = new TickClockStateDto
        {
            Step = checkpoint.Clock.Step,
            FrameTimeAccumulator = checkpoint.Clock.FrameTimeAccumulator,
            Compression = checkpoint.Clock.Compression.ToString(),
            CompressionMode = checkpoint.Clock.Mode.ToString(),
            MasterFrameCounter = (int)(checkpoint.Clock.FrameTimeAccumulator >> 8) & 0xFFFF,
            FrameCountScaled = (int)(checkpoint.Clock.FrameTimeAccumulator >> 6) & 0xFFFF,
        },
        Random = new RandomStreamsStateDto
        {
            SimMode = checkpoint.Random.SimMode.ToString(),
            Streams = checkpoint.Random.Streams.Select(s => new RandomStreamStateDto
            {
                Stream = s.Stream,
                Kind = s.Kind.ToString(),
                Word = s.Kind == RandomStreamKind.Lfsr16 ? Hex16(s.Word) : null,
                State = s.Kind == RandomStreamKind.Lfsr16
                    ? null
                    : [Hex64(s.S0), Hex64(s.S1), Hex64(s.S2), Hex64(s.S3)],
                Draws = s.Draws,
            }).ToList(),
        },
        SimStateHash = checkpoint.SimStateHash,
    };

    private static InputLog FromDto(InputLogDto dto)
    {
        if (!string.Equals(dto.Format, FormatTag, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"expected an input log tagged \"{FormatTag}\", found \"{dto.Format}\".");
        }

        Dictionary<RandomStreamId, RandomStreamPolicy> policies = new Dictionary<RandomStreamId, RandomStreamPolicy>();
        if (dto.StreamPolicies is { } table)
        {
            foreach ((string name, string policy) in table)
            {
                policies[RandomStreamCatalog.Parse(name)] = ParseEnum<RandomStreamPolicy>(policy);
            }
        }

        InputLogHeader header = new InputLogHeader
        {
            FormatVersion = dto.FormatVersion,
            KernelEra = dto.KernelEra ?? InputLogHeader.DetV1Era,
            StepTicks = dto.StepTicks == 0 ? TickClock.StepTicks : dto.StepTicks,
            CompressionMode = ParseEnum<TimeCompressionMode>(
                dto.CompressionMode ?? nameof(TimeCompressionMode.StepMultiplier)),
            FlightKernel = dto.FlightKernel is { } kernel
                ? new FlightKernelEra(
                    kernel.Era ?? InputLogHeader.DetV1Era,
                    kernel.StepTicks == 0 ? TickClock.StepTicks : kernel.StepTicks,
                    ParseEnum<DtPolicy>(kernel.DtPolicy ?? nameof(DtPolicy.TickClock)),
                    kernel.StreamPolicy ?? FlightKernelEra.KernelStreamPolicy,
                    kernel.FieldSetHash ?? string.Empty)
                : null,
            InitialKernel = dto.InitialKernel is null ? null : ParseEnum<ActiveKernel>(dto.InitialKernel),
            FloatKernel = dto.FloatKernel is { } era
                ? new FloatKernelEra(
                    era.Era ?? FloatKernelEra.ClassicFloatV1,
                    era.FreeEra ?? FloatKernelEra.FreeFloatV1,
                    era.SubStepTicks == 0 ? FlightKernelDriver.SubStepTicks : era.SubStepTicks,
                    era.Trig ?? FloatKernelEra.TableTrig,
                    era.FreeTrig ?? FloatKernelEra.SystemMathTrig,
                    era.FieldSetHash ?? string.Empty)
                : null,
            Random = new RandomStreamsConfig
            {
                MasterSeed = ParseHex64(dto.MasterSeed),
                SimSeedWord = dto.SimSeedWord is null ? null : (ushort)ParseHex64(dto.SimSeedWord),
                SimMode = ParseEnum<SimStreamMode>(dto.SimStreamMode ?? nameof(SimStreamMode.Split)),
                Policies = policies.Count == 0 ? null : policies,
            },
            StepCount = dto.StepCount,
            OpensIdleSteps = dto.OpensIdleSteps,
            IdleStepCount = dto.IdleStepCount,
            SourceIdleInstrThreshold = dto.SourceIdleInstrThreshold,
            Notes = dto.Notes,
            CombatKernel = dto.CombatKernel is { } combat
                ? new CombatKernelEra(
                    combat.Era ?? InputLogHeader.DetV1Era,
                    combat.StepTicks == 0 ? TickClock.StepTicks : combat.StepTicks,
                    ParseEnum<CombatDtPolicy>(combat.DtPolicy ?? nameof(CombatDtPolicy.TickClock)),
                    combat.StreamPolicy ?? CombatKernelEra.KernelStreamPolicy,
                    combat.LadderOrder ?? string.Empty,
                    combat.FieldSetHash ?? string.Empty)
                : null,
            Session = dto.Session is { } session ? FromDto(session) : null,
        };

        if (header.FormatVersion > InputLogHeader.MaximumFormatVersion)
        {
            throw new InvalidDataException(
                $"the input log is format version {header.FormatVersion}; this build reads up to "
                    + $"{InputLogHeader.MaximumFormatVersion}.");
        }

        List<InputEvent> events = (dto.Events ?? []).Select(FromDto).ToList();
        List<InputLogCheckpoint> checkpoints = (dto.Checkpoints ?? []).Select(FromDto).ToList();
        return new InputLog(header, events, checkpoints);
    }

    private static InputEvent FromDto(InputEventDto dto)
    {
        InputDevice device = ParseEnum<InputDevice>(dto.Device);
        return device switch
        {
            InputDevice.Key => new KeyInputEvent(dto.Step, dto.Slot, (byte)ParseHex64(dto.Scancode)),
            InputDevice.Joystick => new JoystickInputEvent(
                dto.Step,
                dto.Slot,
                dto.AxisX ?? JoystickInputEvent.AxisCentre,
                dto.AxisY ?? JoystickInputEvent.AxisCentre,
                (JoystickButtons)ParseFlags(dto.Buttons, JoystickButtonNames)),
            InputDevice.Mouse => new MouseInputEvent(
                dto.Step,
                dto.Slot,
                dto.X ?? 0,
                dto.Y ?? 0,
                (MouseButtons)ParseFlags(dto.Buttons, MouseButtonNames)),
            InputDevice.Kernel => new KernelSwitchInputEvent(dto.Step, dto.Slot, ParseEnum<ActiveKernel>(dto.Kernel)),
            InputDevice.Stick => new StickInputEvent(
                dto.Step,
                dto.Slot,
                StickWord(dto.X, dto.Step),
                StickWord(dto.Y, dto.Step)),
            InputDevice.CookedKey => new CookedKeyInputEvent(dto.Step, dto.Slot, (int)ParseHex64(dto.Key)),
            InputDevice.Control => new ControlInputEvent(
                dto.Step,
                dto.Slot,
                ParseEnum<ControlKind>(dto.Control),
                dto.Value ?? throw new InvalidDataException($"Control event at step {dto.Step} has no value.")),
            InputDevice.View => new ViewInputEvent(
                dto.Step,
                dto.Slot,
                dto.Value ?? throw new InvalidDataException($"View event at step {dto.Step} has no value.")),
            InputDevice.Zoom => new ZoomInputEvent(
                dto.Step,
                dto.Slot,
                dto.Value ?? throw new InvalidDataException($"Zoom event at step {dto.Step} has no value.")),
            _ => throw new InvalidDataException($"unknown input device \"{dto.Device}\""),
        };
    }

    private static InputLogCheckpoint FromDto(InputLogCheckpointDto dto)
    {
        TickClockStateDto clockDto = dto.Clock
                                     ?? throw new InvalidDataException($"checkpoint at step {dto.Step} has no clock state.");
        RandomStreamsStateDto randomDto = dto.Random
                                          ?? throw new InvalidDataException($"checkpoint at step {dto.Step} has no random state.");

        TickClockState clock = new TickClockState(
            clockDto.Step,
            clockDto.FrameTimeAccumulator,
            ParseEnum<TimeCompression>(clockDto.Compression ?? nameof(TimeCompression.Off)),
            ParseEnum<TimeCompressionMode>(
                clockDto.CompressionMode ?? nameof(TimeCompressionMode.StepMultiplier)));

        List<RandomStreamSnapshot> streams = new List<RandomStreamSnapshot>();
        foreach (RandomStreamStateDto s in randomDto.Streams ?? [])
        {
            RandomStreamKind kind = ParseEnum<RandomStreamKind>(s.Kind);
            if (kind == RandomStreamKind.Lfsr16)
            {
                streams.Add(new RandomStreamSnapshot(
                    s.Stream ?? string.Empty, kind, (ushort)ParseHex64(s.Word), 0, 0, 0, 0, s.Draws));
            }
            else
            {
                List<string> words = s.State ?? throw new InvalidDataException(
                    $"stream \"{s.Stream}\" is xoshiro256** but carries no state array.");
                if (words.Count != 4)
                {
                    throw new InvalidDataException(
                        $"stream \"{s.Stream}\" carries {words.Count} state word(s); xoshiro256** has 4.");
                }

                streams.Add(new RandomStreamSnapshot(
                    s.Stream ?? string.Empty,
                    kind,
                    0,
                    ParseHex64(words[0]),
                    ParseHex64(words[1]),
                    ParseHex64(words[2]),
                    ParseHex64(words[3]),
                    s.Draws));
            }
        }

        return new InputLogCheckpoint(
            dto.Step,
            clock,
            new RandomStreamsState(
                ParseEnum<SimStreamMode>(randomDto.SimMode ?? nameof(SimStreamMode.Split)), streams),
            dto.SimStateHash);
    }

    private static short StickWord(int? value, uint step) =>
        value is { } v && v >= short.MinValue && v <= short.MaxValue
            ? (short)v
            : throw new InvalidDataException($"Stick event at step {step} carries no 16-bit word.");

    private static readonly string[] JoystickButtonNames =
        [nameof(JoystickButtons.Trigger), nameof(JoystickButtons.Button2)];

    private static readonly string[] MouseButtonNames =
        [nameof(MouseButtons.Left), nameof(MouseButtons.Right), nameof(MouseButtons.Middle)];

    private static List<string> FlagNames(int mask, string[] names)
    {
        List<string> set = new List<string>();
        for (int bit = 0; bit < names.Length; bit++)
        {
            if ((mask & (1 << bit)) != 0)
            {
                set.Add(names[bit]);
            }
        }

        return set;
    }

    private static int ParseFlags(List<string>? set, string[] names)
    {
        int mask = 0;
        foreach (string name in set ?? [])
        {
            int bit = Array.FindIndex(names, n => string.Equals(n, name, StringComparison.Ordinal));
            if (bit < 0)
            {
                throw new InvalidDataException(
                    $"\"{name}\" is not one of {string.Join(", ", names)}");
            }

            mask |= 1 << bit;
        }

        return mask;
    }

    private static TEnum ParseEnum<TEnum>(string? text)
        where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(text, ignoreCase: false, out TEnum value)
            ? value
            : throw new InvalidDataException(
                $"\"{text}\" is not a {typeof(TEnum).Name}; expected one of "
                    + string.Join(", ", Enum.GetNames<TEnum>()));

    private static string Hex8(byte value) =>
        "0x" + value.ToString("X2", CultureInfo.InvariantCulture);

    private static string Hex16(ushort value) =>
        "0x" + value.ToString("X4", CultureInfo.InvariantCulture);

    private static string Hex64(ulong value) =>
        "0x" + value.ToString("X16", CultureInfo.InvariantCulture);

    private static ulong ParseHex64(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException("expected a hex value like \"0xABCD\", found nothing");
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong value)
            ? value
            : throw new InvalidDataException($"\"{text}\" is not a hex value like \"0xABCD\"");
    }
}
