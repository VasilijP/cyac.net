namespace CYAC.Port.Audio;

/// <summary>
/// The menu's two click sounds, rendered on the chip model: the driver's own tone chains, each
/// stage a short constant-pitch FM tone keyed on for its own length and then released.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not the tone engine.</b>  Both clicks are chains of single-segment tones with no ramp: a
/// patch, one F-Number and octave, one length per stage.  The SFX generators render FM through an
/// approximation (<see cref="FmVoice"/>: a flat key-scale cost per block, a floor under 20 Hz, a
/// fixed modulation index) that is close enough for the engine and the guns but not for these two.
/// The key click (<see cref="SfxTone.MenuClick"/>) is a loud FM pair of about 9.5 and 19 Hz whose
/// hard on and off edges ARE the sound, and the button click (<see cref="SfxTone.Tone09"/>) lost
/// 18 dB to the flat key-scale cost.  <see cref="Opl2Chip"/> reproduces the chip's own envelopes,
/// key scaling and modulation depth, so the register values the driver would write sound as they did
/// on the card.
/// </para>
/// <para>
/// <b>What is read.</b>  Everything comes from the driver module in the data tree at run time: the
/// tone's first state block from its descriptor (<see cref="AdlDriverImage.DescriptorTable"/>), then
/// per block the next-block pointer (<c>+0x0C</c>), key-on length (<c>+0x14</c>), release length
/// (<c>+0x18</c>), frequency (<c>+0x30</c> → F-Number <c>&gt;&gt; 6</c>), octave (<c>+0x34</c>),
/// amplitude (<c>+0x3C</c>, whose <c>^ 0xFFF &gt;&gt; 6</c> is the live TL the driver merges into the
/// carrier) and the 12-byte patch record (<c>+0x48</c>) — the fields <see cref="AdlToneEngine"/> names
/// HNextA, HDur1Base, HDur2Base and SFreqBase… SPatch.
/// </para>
/// <para>
/// <b>Timing</b> is the engine's own (<c>sub_06C8</c>, <c>loc_07C4</c>): a stage keys on, keys off
/// after <c>dur1</c> ticks when it has a release tail (otherwise on the tick that takes the chain),
/// and the next stage keys on <c>dur1 + dur2 + 1</c> ticks after it.  A block's loop counter and
/// <c>next_b</c> arm are not followed: neither click uses them.
/// </para>
/// <para>
/// A new click replaces the one still sounding.  <see cref="Play"/> may be called from any thread:
/// the render thread takes the request at its next sample, so the output is a pure function of
/// (driver, request, sample index).
/// </para>
/// </remarks>
public sealed class UiClickVoice : IAudioSource
{
    private const int NextBlock = 0x0C, KeyOnTicks = 0x14, ReleaseTicks = 0x18;
    private const int FrequencyBase = 0x30, Octave = 0x34, AmplitudeBase = 0x3C, Patch = 0x48;
    private const int MaxStages = 8;

    private readonly byte[] _driver;
    private int _pending = -1;
    private Opl2Chip? _chip;
    private Stage[] _stages = [];
    private int _next;
    private bool _keyedOn;
    private long _start;

    /// <summary>Builds a silent voice over the validated driver module.</summary>
    /// <param name="driver">The <c>adldrive.drv</c> module.</param>
    public UiClickVoice(AdlDriverImage driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        _driver = driver.ToMutableCopy();
    }

    /// <summary>Whether a click is sounding (as of the last rendered sample).</summary>
    public bool Playing => _chip is not null;

    /// <summary>Starts one of the driver's tones, at the next rendered sample.</summary>
    /// <param name="toneId">The tone id, as <c>cmd 0x00</c> takes it.</param>
    public void Play(int toneId) => Interlocked.Exchange(ref _pending, toneId);

    /// <inheritdoc/>
    public double RenderSample(long sample)
    {
        int request = Interlocked.Exchange(ref _pending, -1);
        if (request >= 0)
        {
            Start(request, sample);
        }

        if (_chip is not { } chip)
        {
            return 0;
        }

        long elapsed = sample - _start;
        while (_next < _stages.Length)
        {
            Stage stage = _stages[_next];
            if (!_keyedOn)
            {
                if (elapsed < stage.KeyOnSample)
                {
                    break;
                }

                Program(chip, stage);
                _keyedOn = true;
            }

            if (elapsed < stage.KeyOffSample)
            {
                break;
            }

            chip.Write(0xB0, stage.KeyRegister);
            _keyedOn = false;
            _next++;
        }

        if (_next >= _stages.Length && chip.Silent)
        {
            _chip = null;
            return 0;
        }

        return chip.Render();
    }

    private void Start(int toneId, long sample)
    {
        _chip = null;
        int descriptor = AdlDriverImage.DescriptorTable + (AdlDriverImage.DescriptorStride * toneId);
        if (toneId < 0 || toneId >= AdlDriverImage.DescriptorCount || Word(descriptor) == 0)
        {
            return;
        }

        List<Stage> stages = [];
        HashSet<int> seen = [];
        double tick = AudioFormat.SamplesPerTick;
        long at = 0;
        for (int block = Word(descriptor); block != 0 && stages.Count < MaxStages && seen.Add(block);
            block = Word(block + NextBlock))
        {
            int keyOn = Word(block + KeyOnTicks);
            int release = Word(block + ReleaseTicks);
            int fnum = (Word(block + FrequencyBase) >> 6) & 0x3FF;
            int octave = Word(block + Octave) & 7;
            int liveTl = ((Word(block + AmplitudeBase) ^ 0x0FFF) >> 6) & 0x3F;

            // Keyed off after dur1 ticks when a release tail follows, else on the tick that takes the
            // chain; the next stage starts once dur2 has run down.
            long keyOff = at + (long)Math.Ceiling((release != 0 ? keyOn : keyOn + 1) * tick);
            stages.Add(new Stage(at, keyOff, block + Patch, fnum, (octave << 2) | (fnum >> 8), liveTl));
            at += (long)Math.Ceiling((keyOn + release + 1) * tick);
        }

        if (stages.Count == 0)
        {
            return;
        }

        _stages = [.. stages];
        _next = 0;
        _keyedOn = false;
        _start = sample;
        _chip = new Opl2Chip();
    }

    /// <summary>
    /// Writes one stage's registers on channel 0 (modulator operator at offset 0, carrier at 3) and
    /// keys it on.  The patch record is five modulator registers <c>{20,40,60,80,E0}</c>, five
    /// carrier registers, register C0 and the rhythm merge byte; the driver replaces the carrier's
    /// TL with the live one when the voice is FM.
    /// </summary>
    private void Program(Opl2Chip chip, Stage stage)
    {
        ReadOnlySpan<int> registers = [0x20, 0x40, 0x60, 0x80, 0xE0];
        for (int i = 0; i < registers.Length; i++)
        {
            chip.Write(registers[i], _driver[stage.PatchAt + i]);
            int carrier = _driver[stage.PatchAt + 5 + i];
            if (registers[i] == 0x40)
            {
                carrier = (carrier & 0xC0) | stage.LiveTl;
            }

            chip.Write(registers[i] + 3, carrier);
        }

        chip.Write(0xC0, _driver[stage.PatchAt + 10] & 0x0F);
        chip.Write(0xA0, stage.Fnum & 0xFF);
        chip.Write(0xB0, 0x20 | stage.KeyRegister);
    }

    private int Word(int at) => _driver[at] | (_driver[at + 1] << 8);

    /// <summary>One block of the chain, in samples from the click's start.</summary>
    private readonly record struct Stage(
        long KeyOnSample, long KeyOffSample, int PatchAt, int Fnum, int KeyRegister, int LiveTl);
}
