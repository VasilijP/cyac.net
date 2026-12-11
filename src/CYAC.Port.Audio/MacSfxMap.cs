namespace CYAC.Port.Audio;

/// <summary>How a mapped DOS tone is played from a Mac sample.</summary>
public enum MacSfxKind
{
    /// <summary>Looped; pitch ratio follows the engine pitch command, gain the volume command.</summary>
    Engine,

    /// <summary>Looped while active, stopped by the stop command; fixed gain.</summary>
    Cockpit,

    /// <summary>Played once per start command.</summary>
    OneShot,
}

/// <summary>One DOS tone's Mac counterpart.</summary>
/// <param name="SoundId">The <c>snd </c> resource id.</param>
/// <param name="Kind">How it plays.</param>
/// <param name="Gain">Base gain, 0..1.</param>
public readonly record struct MacSfx(int SoundId, MacSfxKind Kind, double Gain);

/// <summary>
/// The DOS tone to Mac sample mapping and the engine pitch-to-rate law.  The sound ids are Mac <c>snd </c>
/// resource ids; which sample stands for which tone (notably the cockpit threat and stall pairs) is the port's choice.
/// The UI click tones are not mapped: they play on <see cref="UiClickVoice"/>.
/// </summary>
public static class MacSfxMap
{
    /// <summary>Playback ratio at engine pitch 0 (idle).</summary>
    public const double EngineRateIdle = 0.7;

    /// <summary>Playback ratio at the family's maximum pitch command.</summary>
    public const double EngineRateMax = 1.6;

    /// <summary>The piston family's maximum pitch command (<c>EnginePitch16</c> clamps at 0x190).</summary>
    public const int PistonPitchMax = 0x190;

    /// <summary>The jet family's maximum pitch command (<c>EnginePitch16</c> clamps at 0x1D6).</summary>
    public const int JetPitchMax = 0x1D6;

    /// <summary>The engine volume command's top value.</summary>
    public const int VolumeMax = 0x3F;

    private const double EngineGain = 0.3;
    private const double CockpitGain = 0.35;
    private const double OneShotGain = 0.5;
    private const double SoftGain = 0.25;
    private const int RadarWarningLockVolume = 0x32;

    /// <summary>Finds the Mac sound for a tone.</summary>
    /// <param name="tone">The DOS tone id.</param>
    /// <param name="volume">The start command's volume argument (picks between the two 0x11 intensities).</param>
    /// <returns>The mapping, or null when the tone stays on the FM generator.</returns>
    public static MacSfx? Lookup(int tone, int volume) => tone switch
    {
        SfxTone.JetEngine => new(8500, MacSfxKind.Engine, EngineGain),
        SfxTone.JetAfterburner => new(8501, MacSfxKind.Engine, EngineGain),
        SfxTone.JetEngineDamaged => new(8502, MacSfxKind.Engine, EngineGain),
        SfxTone.PistonEngine => new(8503, MacSfxKind.Engine, EngineGain),
        SfxTone.PistonEngineDamaged => new(8504, MacSfxKind.Engine, EngineGain),
        SfxTone.Mechanism => new(8519, MacSfxKind.Engine, EngineGain),
        SfxTone.Gun => new(8512, MacSfxKind.OneShot, OneShotGain),
        SfxTone.LockLowRadar => new(8514, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.LockHighRadar => new(8515, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.LockLowInfrared => new(8516, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.LockHighInfrared => new(8533, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.RadarWarning => new(
            volume == RadarWarningLockVolume ? 8517 : 8518, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.ImpactFallback => new(8520, MacSfxKind.OneShot, SoftGain),
        SfxTone.ImpactA => new(8521, MacSfxKind.OneShot, OneShotGain),
        SfxTone.ImpactB => new(8522, MacSfxKind.OneShot, OneShotGain),
        SfxTone.AirToGroundFire => new(8523, MacSfxKind.OneShot, OneShotGain),
        SfxTone.Stall1 => new(8530, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.Stall2 => new(8531, MacSfxKind.Cockpit, CockpitGain),
        SfxTone.CountermeasureDeploy => new(8532, MacSfxKind.OneShot, OneShotGain),
        _ => null,
    };

    /// <summary>The sound other aircraft's guns play (the player's own gun is 8512).</summary>
    public const int SourceGunSoundId = 8528;

    /// <summary>The sound the menu clicks play in the Mac edition; a guess.</summary>
    public const int UiClickSoundId = 8509;

    /// <summary>The Mac edition's menu click gain.</summary>
    public const double UiClickGain = 0.5;

    /// <summary>Finds the Mac sound for a tone on another aircraft's positional voice.</summary>
    /// <param name="tone">The DOS tone id.</param>
    /// <returns>The mapping, or null when the tone stays on the FM generator.</returns>
    public static MacSfx? LookupSource(int tone) => tone switch
    {
        SfxTone.Gun => new(SourceGunSoundId, MacSfxKind.OneShot, OneShotGain),
        SfxTone.AirToGroundFire => Lookup(tone, 0),
        >= SfxTone.JetEngine and <= SfxTone.PistonEngineDamaged => Lookup(tone, 0),
        _ => null,
    };

    /// <summary>Voice gain for a positional source's volume command: silent at 0, unlike <see cref="VolumeGain"/>.</summary>
    /// <param name="baseGain">The mapping's base gain.</param>
    /// <param name="volume">The (distance-attenuated) volume command.</param>
    public static double SourceGain(double baseGain, int volume) =>
        baseGain * Math.Clamp(volume, 0, VolumeMax) / VolumeMax;

    /// <summary>Every sound id the mapping can ask for.</summary>
    public static IReadOnlyList<int> SoundIds { get; } =
        [.. Enumerable.Range(0, SfxTone.Count)
            .SelectMany(t => new[] { 0, RadarWarningLockVolume }.Select(v => Lookup(t, v)))
            .Where(m => m is not null)
            .Select(m => m!.Value.SoundId)
            .Append(SourceGunSoundId)
            .Append(UiClickSoundId)
            .Distinct()
            .Order()];

    /// <summary>Playback ratio for an engine pitch command: linear from idle to max across the family's range.</summary>
    /// <param name="tone">The engine tone (0..4 or the mechanism tone, which plays at its own rate).</param>
    /// <param name="pitch">The pitch command.</param>
    public static double EngineRatio(int tone, int pitch)
    {
        if (tone == SfxTone.Mechanism)
        {
            return 1.0;
        }

        int max = tone is SfxTone.JetEngine or SfxTone.JetAfterburner or SfxTone.JetEngineDamaged
            ? JetPitchMax
            : PistonPitchMax;
        double t = Math.Clamp((double)pitch / max, 0, 1);
        return EngineRateIdle + ((EngineRateMax - EngineRateIdle) * t);
    }

    /// <summary>Voice gain for an engine volume command (0..0x3F).</summary>
    /// <param name="baseGain">The mapping's base gain.</param>
    /// <param name="volume">The volume command.</param>
    public static double VolumeGain(double baseGain, int volume) =>
        baseGain * (volume > 0 ? Math.Min(volume, VolumeMax) / (double)VolumeMax : 1.0);
}
