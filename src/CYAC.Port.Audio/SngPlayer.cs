using CYAC.Port.Core.Data;

namespace CYAC.Port.Audio;

/// <summary>
/// The music voice: a <c>.SNG</c> stream played by the transcribed AdLib sequencer
/// (<see cref="AdlSngSequencer"/>) on a register-level OPL2 (<see cref="Opl2Chip"/>), for the
/// mixer's <see cref="AudioMixer.MusicVoice"/> slot.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tempo.</b>  The driver has no clock of its own in this game: one sequencer tick is one
/// <c>cmd 0x06</c>, and CYAC issues those from its 256 Hz PIT handler
/// (<see cref="AudioFormat.TickRate"/>), so the default is 256 ticks a second — the yeagadl stream
/// is 35,793 ticks, 139.8 s a pass.  The library's own timer hook (<c>cmd 0x0E</c>, never sent by
/// CYAC) would run it at <see cref="AdlMusicLayout.StandaloneTickRate"/> ≈ 236.7 Hz instead; the
/// constructor takes the rate so the two can be compared by ear.
/// </para>
/// <para>
/// <b>Deterministic, like the rest of the audio path.</b>  Ticks land on sample
/// <c>start + ⌈k · 48000 / rate⌉</c>, the sequencer and the chip have no clock but the sample
/// count, so a render is a pure function of (driver, song, rate, sample index from the start).
/// <see cref="Start"/> and <see cref="Stop"/> may be called from any thread; they are requests the
/// render thread takes at its next sample, and the last one wins.
/// </para>
/// </remarks>
public sealed class SngPlayer : IAudioSource
{
    private readonly Opl2Chip _chip = new();
    private readonly AdlSngSequencer _sequencer;
    private readonly double _samplesPerTick;
    private volatile bool _wanted;
    private int _startRequests;
    private int _startsTaken;
    private bool _running;
    private long _startSample;
    private long _ticks;
    private double _peak;

    /// <summary>Builds a stopped player.</summary>
    /// <param name="driver">The validated <c>adldrive.drv</c> (its patch bank and tables).</param>
    /// <param name="song">The <c>audio/music/yeagadl.json</c> document.</param>
    /// <param name="tickRate">Sequencer ticks per second; 256 is the game's.</param>
    /// <exception cref="InvalidDataException">The song is not an AdLib stream, or the driver is not the one decoded.</exception>
    public SngPlayer(AdlDriverImage driver, MusicStreamDto song, double tickRate = AudioFormat.TickRate)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(song);
        if (!(tickRate is > 1 and < 10_000))
        {
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, "a tick rate in Hz");
        }

        IReadOnlyList<SngStep> steps = SngStep.FromDocument(song);
        _sequencer = new AdlSngSequencer(driver, steps, _chip.Write);
        TickRate = tickRate;
        _samplesPerTick = AudioFormat.SampleRate / tickRate;
        foreach (SngStep step in steps)
        {
            if (step.Kind == SngStepKind.Loop)
            {
                break;
            }

            LoopTicks += step.Kind == SngStepKind.Delay ? step.Operand : 0;
        }
    }

    /// <summary>Sequencer ticks per second.</summary>
    public double TickRate { get; }

    /// <summary>Delay ticks from the top of the stream to its loop event.</summary>
    public long LoopTicks { get; }

    /// <summary>One pass of the song, in seconds at <see cref="TickRate"/>.</summary>
    public double LoopSeconds => LoopTicks / TickRate;

    /// <summary>The sequencer, for its counters and its decoded layout.</summary>
    public AdlSngSequencer Sequencer => _sequencer;

    /// <summary>Whether the song is running (as of the last rendered sample).</summary>
    public bool Playing => _running && _sequencer.Playing;

    /// <summary>Ticks issued since the last start.</summary>
    public long Ticks => _ticks;

    /// <summary>The loudest |sample| rendered so far.</summary>
    public double PeakAmplitude => _peak;

    /// <summary>Register writes the chip has taken.</summary>
    public long RegisterWrites => _chip.Writes;

    /// <summary>The music's own level, 0..1, on top of the mixer's master volume.</summary>
    public double Gain { get; set; } = 1.0;

    /// <summary>Starts (or restarts) the song from the top — <c>cmd 0x16</c> — at the next rendered sample.</summary>
    public void Start()
    {
        Interlocked.Increment(ref _startRequests);
        _wanted = true;
    }

    /// <summary>Unloads the song — <c>cmd 0x18</c> — at the next rendered sample.</summary>
    public void Stop() => _wanted = false;

    /// <inheritdoc/>
    public double RenderSample(long sample)
    {
        TakeRequests(sample);
        if (_running)
        {
            while (_ticks * _samplesPerTick <= sample - _startSample)
            {
                _sequencer.Tick();
                _ticks++;
            }

            if (!_sequencer.Playing)
            {
                _running = false;                         // a zero delay or a stream end stopped it
            }
        }

        if (_chip.Silent)
        {
            return 0;
        }

        double value = _chip.Render() * Gain;
        double magnitude = Math.Abs(value);
        if (magnitude > _peak)
        {
            _peak = magnitude;
        }

        return value;
    }

    private void TakeRequests(long sample)
    {
        if (!_wanted)
        {
            if (_running || _sequencer.Playing)
            {
                _sequencer.Unload();
                _running = false;
            }

            return;
        }

        int requests = Volatile.Read(ref _startRequests);
        if (requests != _startsTaken)
        {
            _startsTaken = requests;
            _sequencer.Play();
            _running = true;
            _startSample = sample;
            _ticks = 0;
        }
    }
}
