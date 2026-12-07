using System.Collections.Concurrent;

namespace CYAC.Port.Audio;

/// <summary>One decoded sampler sound: mono floats at the sample's own rate, with optional loop points.</summary>
public sealed class SampleSound
{
    /// <summary>Builds a sound.</summary>
    /// <param name="pcm">The samples, -1..+1; must not be empty.</param>
    /// <param name="rate">The sample rate in Hz; must be positive and finite.</param>
    /// <param name="loopStart">The first looped frame.</param>
    /// <param name="loopEnd">One past the last looped frame; loop points outside the sound or not above <paramref name="loopStart"/> + 1 mean no loop.</param>
    /// <exception cref="ArgumentException">The PCM is empty or the rate is not usable.</exception>
    public SampleSound(float[] pcm, double rate, int loopStart, int loopEnd)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length == 0)
        {
            throw new ArgumentException("A sampler sound needs at least one frame.", nameof(pcm));
        }

        if (!(rate > 0) || double.IsInfinity(rate))
        {
            throw new ArgumentException("A sampler sound needs a positive sample rate.", nameof(rate));
        }

        Pcm = pcm;
        Rate = rate;
        HasLoop = loopStart >= 0 && loopEnd <= pcm.Length && loopEnd > loopStart + 1;
        LoopStart = HasLoop ? loopStart : 0;
        LoopEnd = HasLoop ? loopEnd : 0;
    }

    /// <summary>The samples, -1..+1.</summary>
    public float[] Pcm { get; }

    /// <summary>The sample rate in Hz.</summary>
    public double Rate { get; }

    /// <summary>The first looped frame (0 without loop points).</summary>
    public int LoopStart { get; }

    /// <summary>One past the last looped frame (0 without loop points).</summary>
    public int LoopEnd { get; }

    /// <summary>True when the resource carries valid loop points.</summary>
    public bool HasLoop { get; }
}

/// <summary>
/// A multi-voice sampler: each voice plays a <see cref="SampleSound"/> resampled on the fly to the
/// mixer's 48 kHz at a settable pitch ratio and gain, one-shot or looping.
/// </summary>
/// <remarks>
/// Control calls may come from any thread; they are queued (gain/ratio updates coalesce per key) and taken by the render thread at its next
/// sample.  Gain and ratio glide (one-pole) so a per-frame update does not click.
/// </remarks>
public sealed class SampleVoices : IAudioSource
{
    /// <summary>How many voices sound at once; a new one-shot steals the oldest one-shot, and never a looping voice.</summary>
    public const int VoiceCount = 16;

    private const double Glide = 0.002;
    private const double Silence = 1e-6;
    private const double Knee = 0.8;

    private readonly Voice[] _voices = new Voice[VoiceCount];
    private readonly ConcurrentQueue<Command> _commands = new();
    private readonly ConcurrentDictionary<int, Target> _updates = new();
    private long _serial;

    /// <summary>The sampler's own level, 0..1, on top of the mixer's master volume.</summary>
    public double Gain { get; set; } = 1.0;

    /// <summary>
    /// Starts a sound.  A looping start with the same sound already sounding under the key only updates its
    /// gain and ratio (the voice keeps playing).
    /// </summary>
    /// <param name="key">An identity for <see cref="Update"/> and <see cref="Stop"/>.</param>
    /// <param name="sound">The sound.</param>
    /// <param name="gain">Voice gain, 0..1.</param>
    /// <param name="ratio">Playback rate relative to the sound's own (1 = unchanged).</param>
    /// <param name="loop">Loop on the sound's loop points (the whole sound when it has none).</param>
    public void Start(int key, SampleSound sound, double gain, double ratio, bool loop)
    {
        ArgumentNullException.ThrowIfNull(sound);
        _updates.TryRemove(key, out _);
        _commands.Enqueue(new Command(CommandKind.Start, key, sound, gain, ratio, loop));
    }

    /// <summary>
    /// Sets the gain and ratio of the voice(s) with this key.  Only the latest pending update per key is kept, so
    /// a stalled render thread cannot make the queue grow.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="gain">Voice gain.</param>
    /// <param name="ratio">Playback rate ratio.</param>
    public void Update(int key, double gain, double ratio) => _updates[key] = new Target(gain, ratio);

    /// <summary>Stops the voice(s) with this key.</summary>
    /// <param name="key">The key.</param>
    public void Stop(int key)
    {
        _updates.TryRemove(key, out _);
        _commands.Enqueue(new Command(CommandKind.Stop, key, null, 0, 0, false));
    }

    /// <summary>Stops every voice.</summary>
    public void StopAll()
    {
        _updates.Clear();
        _commands.Enqueue(new Command(CommandKind.StopAll, 0, null, 0, 0, false));
    }

    /// <inheritdoc/>
    public double RenderSample(long sample)
    {
        if (!_commands.IsEmpty)
        {
            while (_commands.TryDequeue(out Command command))
            {
                Apply(command);
            }
        }

        if (!_updates.IsEmpty)
        {
            foreach (int key in _updates.Keys)
            {
                if (_updates.TryRemove(key, out Target target))
                {
                    SetTarget(key, target.Gain, target.Ratio);
                }
            }
        }

        double sum = 0;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref Voice v = ref _voices[i];
            if (v.Sound is not { } sound)
            {
                continue;
            }

            v.Gain += (v.TargetGain - v.Gain) * Glide;
            v.Ratio += (v.TargetRatio - v.Ratio) * Glide;
            if (v.TargetGain == 0 && v.Gain < Silence)
            {
                v.Gain = 0;
                if (!v.Loop)
                {
                    v = default;
                    continue;
                }
            }

            float[] pcm = sound.Pcm;
            int a = (int)v.Position;
            if ((uint)a >= (uint)pcm.Length)
            {
                v = default;
                continue;
            }

            double fraction = v.Position - a;
            int b = a + 1;
            if (v.Loop && b >= v.End)
            {
                b = v.Start;
            }
            else if (b >= pcm.Length)
            {
                b = pcm.Length - 1;
            }

            sum += (pcm[a] + ((pcm[b] - pcm[a]) * fraction)) * v.Gain;

            v.Position += v.Step * v.Ratio;
            if (v.Loop)
            {
                if (v.Position >= v.End)
                {
                    v.Position = v.Start + ((v.Position - v.End) % (v.End - v.Start));
                }
            }
            else if (v.Position >= pcm.Length)
            {
                v = default;
            }
        }

        return SoftLimit(sum * Gain);
    }

    private static double SoftLimit(double x)
    {
        double magnitude = Math.Abs(x);
        if (magnitude <= Knee)
        {
            return x;
        }

        double limited = Knee + ((1 - Knee) * Math.Tanh((magnitude - Knee) / (1 - Knee)));
        return x < 0 ? -limited : limited;
    }

    private void SetTarget(int key, double gain, double ratio)
    {
        for (int i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].Sound is not null && _voices[i].Key == key)
            {
                _voices[i].TargetGain = Math.Max(0, gain);
                _voices[i].TargetRatio = Math.Max(0, ratio);
            }
        }
    }

    private void Apply(Command command)
    {
        switch (command.Kind)
        {
            case CommandKind.Start:
                Begin(command);
                break;
            case CommandKind.Stop:
                for (int i = 0; i < _voices.Length; i++)
                {
                    if (_voices[i].Key == command.Key)
                    {
                        _voices[i] = default;
                    }
                }

                break;
            default:
                Array.Clear(_voices);
                break;
        }
    }

    private void Begin(Command command)
    {
        SampleSound sound = command.Sound!;
        double gain = Math.Max(0, command.Gain);
        double ratio = Math.Max(0, command.Ratio);
        int slot = -1;
        if (command.Loop)
        {
            for (int i = 0; i < _voices.Length && slot < 0; i++)
            {
                if (_voices[i].Sound is not null && _voices[i].Key == command.Key)
                {
                    slot = i;
                }
            }

            if (slot >= 0 && ReferenceEquals(_voices[slot].Sound, sound) && _voices[slot].Loop)
            {
                _voices[slot].TargetGain = gain;
                _voices[slot].TargetRatio = ratio;
                return;
            }
        }

        if (slot < 0)
        {
            slot = SlotOrDrop(command.Loop);
            if (slot < 0)
            {
                return;
            }
        }

        _voices[slot] = new Voice
        {
            Sound = sound,
            Key = command.Key,
            Loop = command.Loop,
            Position = 0,
            Gain = gain,
            TargetGain = gain,
            Ratio = ratio,
            TargetRatio = ratio,
            Serial = ++_serial,
            Step = sound.Rate / AudioFormat.SampleRate,
            Start = sound.HasLoop ? sound.LoopStart : 0,
            End = sound.HasLoop ? sound.LoopEnd : sound.Pcm.Length,
        };
    }

    private int SlotOrDrop(bool loop)
    {
        int oneShot = -1;
        int looper = -1;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref Voice v = ref _voices[i];
            if (v.Sound is null)
            {
                return i;
            }

            ref int best = ref (v.Loop ? ref looper : ref oneShot);
            if (best < 0 || v.Serial < _voices[best].Serial)
            {
                best = i;
            }
        }

        return oneShot >= 0 ? oneShot : (loop ? looper : -1);
    }

    private enum CommandKind
    {
        Start,
        Stop,
        StopAll,
    }

    private readonly record struct Target(double Gain, double Ratio);

    private readonly record struct Command(
        CommandKind Kind, int Key, SampleSound? Sound, double Gain, double Ratio, bool Loop);

    private struct Voice
    {
        public SampleSound? Sound;
        public int Key;
        public bool Loop;
        public double Position;
        public double Gain;
        public double TargetGain;
        public double Ratio;
        public double TargetRatio;
        public long Serial;
        public double Step;
        public int Start;
        public int End;
    }
}
