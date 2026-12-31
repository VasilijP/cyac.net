namespace CYAC.Port.Audio;

/// <summary>A looping sampled tune for the mixer's <see cref="AudioMixer.MusicVoice"/> slot.</summary>
public sealed class SampleMusicPlayer : IAudioSource
{
    private readonly SampleVoices _voices = new();
    private readonly SampleSound _sound;

    /// <summary>Builds a stopped player.</summary>
    /// <param name="sound">The tune; it loops on its loop points, or whole when it has none.</param>
    public SampleMusicPlayer(SampleSound sound)
    {
        ArgumentNullException.ThrowIfNull(sound);
        _sound = sound;
    }

    /// <summary>One pass of the tune, in seconds.</summary>
    public double LoopSeconds => (_sound.HasLoop ? _sound.LoopEnd - _sound.LoopStart : _sound.Pcm.Length) / _sound.Rate;

    /// <summary>The music's own level, 0..1, on top of the mixer's master volume.</summary>
    public double Gain
    {
        get => _voices.Gain;
        set => _voices.Gain = value;
    }

    /// <summary>Starts the tune from the top at the next rendered sample.</summary>
    public void Start()
    {
        _voices.StopAll();
        _voices.Start(0, _sound, 1.0, 1.0, loop: true);
    }

    /// <summary>Stops the tune at the next rendered sample.</summary>
    public void Stop() => _voices.StopAll();

    /// <inheritdoc/>
    public double RenderSample(long sample) => _voices.RenderSample(sample);
}
