namespace CYAC.Port.Audio;

/// <summary>
/// The mixer's PCM voice: one <c>.SND</c> speech clip at a time, resampled from its own rate
/// (7,168 Hz, unsigned 8-bit mono) to the mixer's 48 kHz.
/// </summary>
/// <remarks>
/// <para>
/// A new <see cref="Play"/> replaces whatever is sounding, as the original's single digitised-sound
/// channel does.  <see cref="Play"/> may be called from any thread; the render thread takes the
/// request at its next sample, so the clip starts at that sample and the output stays a pure
/// function of (clip, start sample).
/// </para>
/// </remarks>
public sealed class PcmClipVoice : IAudioSource
{
    private float[]? _pending;
    private float[]? _clip;
    private long _start;

    /// <summary>The voice's own level, 0..1, on top of the mixer's master volume.</summary>
    public double Gain { get; set; } = 1.0;

    /// <summary>Whether a clip is sounding (as of the last rendered sample).</summary>
    public bool Playing => _clip is not null;

    /// <summary>Starts a clip, at the next rendered sample.</summary>
    /// <param name="clip">Samples at <see cref="AudioFormat.SampleRate"/>, from <see cref="Decode"/>.</param>
    public void Play(float[] clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        Interlocked.Exchange(ref _pending, clip);
    }

    /// <inheritdoc/>
    public double RenderSample(long sample)
    {
        if (Interlocked.Exchange(ref _pending, null) is { } next)
        {
            _clip = next;
            _start = sample;
        }

        if (_clip is not { } clip)
        {
            return 0;
        }

        long index = sample - _start;
        if (index >= clip.Length)
        {
            _clip = null;
            return 0;
        }

        return clip[index] * Gain;
    }

    /// <summary>
    /// Turns the 8-bit mono PCM WAV the transform writes for a <c>.SND</c> clip into mixer samples.
    /// </summary>
    /// <param name="wav">The WAV file's bytes (unsigned 8-bit, one channel).</param>
    /// <param name="sourceRate">The clip's sample rate in Hz, from its header.</param>
    /// <returns>Samples in −1..+1 at <see cref="AudioFormat.SampleRate"/>, linearly interpolated.</returns>
    /// <exception cref="InvalidDataException">The bytes are not a WAV with a <c>data</c> chunk.</exception>
    public static float[] Decode(ReadOnlySpan<byte> wav, int sourceRate)
    {
        if (sourceRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceRate), sourceRate, "a sample rate in Hz");
        }

        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("not a RIFF/WAVE file");
        }

        int at = 12;
        while (at + 8 <= wav.Length)
        {
            int size = BitConverter.ToInt32(wav.Slice(at + 4, 4));
            if (size < 0)
            {
                throw new InvalidDataException("a WAV chunk declares a negative size");
            }

            if (wav.Slice(at, 4).SequenceEqual("fmt "u8) && size >= 16)
            {
                int channels = BitConverter.ToUInt16(wav.Slice(at + 10, 2));
                int bits = BitConverter.ToUInt16(wav.Slice(at + 22, 2));
                if (channels != 1 || bits != 8)
                {
                    throw new InvalidDataException($"expected unsigned 8-bit mono PCM, got {channels} channel(s) of {bits} bit");
                }
            }

            if (wav.Slice(at, 4).SequenceEqual("data"u8))
            {
                int length = Math.Clamp(size, 0, wav.Length - (at + 8));
                return Resample(wav.Slice(at + 8, length), sourceRate);
            }

            at += 8 + size + (size & 1);
        }

        throw new InvalidDataException("the WAV has no data chunk");
    }

    private static float[] Resample(ReadOnlySpan<byte> pcm, int sourceRate)
    {
        if (pcm.Length == 0)
        {
            return [];
        }

        int frames = (int)((long)pcm.Length * AudioFormat.SampleRate / sourceRate);
        float[] output = new float[frames];
        double step = (double)sourceRate / AudioFormat.SampleRate;
        for (int i = 0; i < frames; i++)
        {
            double position = i * step;
            int a = (int)position;
            int b = Math.Min(a + 1, pcm.Length - 1);
            double fraction = position - a;
            double value = (pcm[a] * (1 - fraction) + pcm[b] * fraction - 128.0) / 128.0;
            output[i] = (float)value;
        }

        return output;
    }
}
