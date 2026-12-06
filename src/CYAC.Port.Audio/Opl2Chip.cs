namespace CYAC.Port.Audio;

/// <summary>
/// A register-level OPL2 (YM3812) model for the MUSIC voice: nine two-operator channels, rhythm
/// mode with its five drums, the chip-wide tremolo and vibrato, key scaling, and the chip's own
/// envelope timing — fed the very register writes <see cref="AdlSngSequencer"/> transcribes.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not <see cref="FmVoice"/>.</b>  The SFX voice is driven by the generator engine's
/// continuous per-tick ramps and carries an envelope curve tuned by ear for effects; it has no
/// tremolo/vibrato, no rhythm-mode drums and no register file.  The music driver programs the chip
/// as a chip, so the music needs one.  What the two share is the FM itself: the MULT table, the
/// phase-modulation scale, the feedback scale and the per-voice output trim are
/// <see cref="FmVoice"/>'s, so an FM patch sounds the same through either and music and effects sit
/// at the same level, as they did on one chip.
/// </para>
/// <para>
/// <b>Provenance.</b>  Register semantics, envelope times, key-scale attenuation, LFO rates/depths
/// and the rhythm generators' phase rules are the chip's behaviour as the YM3812 application manual
/// and public hardware analysis establish it (the key-scale row, the rhythm phase rules and the LFO
/// lengths are measured facts, not manual tables), re-expressed here in floating point at 48 kHz.
/// No emulator source is used.
/// Envelopes run in decibels as the chip's do: attack is exponential in dB, decay and release are
/// linear in dB (≈ 96 dB over the manual's decay time), sustain level is 3 dB a step with SL 15 at
/// 93 dB, and the effective rate is <c>4·R + key-scale offset</c>.  Key-on restarts the phase and
/// the attack from wherever the envelope is.
/// </para>
/// <para>
/// <b>Deterministic:</b> the LFOs and the noise generator are clocked by the chip's own sample
/// counter, so a render is a pure function of the write stream and the sample count.
/// </para>
/// </remarks>
public sealed class Opl2Chip
{
    /// <summary>The chip's sample clock: 3.579545 MHz / 72.</summary>
    public const double ClockHz = 3_579_545.0 / 72.0;

    /// <summary>Full-scale envelope attenuation, dB (9 bits of 0.1875 dB).</summary>
    private const double MaxAttenuation = 96.0;

    /// <summary>One envelope step, dB — the attack's linear tail near 0 dB.</summary>
    private const double EnvelopeStep = 0.1875;

    /// <summary>
    /// The chip's key-scale-level ROM: dB of attenuation at block 7 by the F-Number's top four bits
    /// (6 dB less per block below 7, never below zero); KSL 3 takes it whole, 1 halves it, 2 quarters it.
    /// </summary>
    private static readonly double[] KeyScaleDb =
        [0.0, 9.0, 12.0, 13.875, 15.0, 16.125, 16.875, 17.625, 18.0, 18.75, 19.125, 19.5, 19.875, 20.25, 20.625, 21.0];

    private static readonly int[] KeyScaleShift = [-1, 1, 2, 0];

    /// <summary>
    /// The key-scale-level attenuation, in dB, of an operator whose register <c>0x40</c> top two
    /// bits are <paramref name="code"/>, at a given F-Number and block.
    /// </summary>
    /// <param name="code">Register <c>0x40</c> bits 6..7: 0 none, 1 half, 2 a quarter, 3 the whole ROM value.</param>
    /// <param name="fnum">The F-Number; only its top four of ten bits matter.</param>
    /// <param name="block">The block (octave), 0..7.</param>
    /// <returns>Zero or more dB of attenuation.</returns>
    internal static double KeyScaleAttenuationDb(int code, int fnum, int block)
    {
        int shift = KeyScaleShift[code & 3];
        if (shift < 0)
        {
            return 0;
        }

        double ksl = KeyScaleDb[(fnum >> 6) & 0xF] - (6.0 * (7 - block));
        return ksl > 0 ? ksl / (1 << shift) : 0;
    }

    private readonly byte[] _reg = new byte[256];
    private readonly Operator[] _op = new Operator[0x16];
    private long _clock;          // output samples rendered (the LFO time base)
    private double _noiseClock;
    private uint _noise = 1;

    /// <summary>Builds a silent chip with every register zero.</summary>
    public Opl2Chip()
    {
        for (int i = 0; i < _op.Length; i++)
        {
            _op[i] = new Operator();
        }
    }

    /// <summary>Whether every operator is silent (nothing keyed and every release over).</summary>
    public bool Silent
    {
        get
        {
            foreach (Operator o in _op)
            {
                if (o.Stage != Stage.Off)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>How many register writes the chip has taken.</summary>
    public long Writes { get; private set; }

    /// <summary>One register write, as the driver's <c>out 0x388 / out 0x389</c> pair makes it.</summary>
    /// <param name="register">The register, 0x00..0xFF.</param>
    /// <param name="value">The value, 0..0xFF.</param>
    public void Write(int register, int value)
    {
        register &= 0xFF;
        value &= 0xFF;
        Writes++;
        int before = _reg[register];
        _reg[register] = (byte)value;
        if (register is >= 0xB0 and <= 0xB8 && ((before ^ value) & 0x20) != 0)
        {
            UpdateChannelKeys(register - 0xB0);
        }
        else if (register == 0xBD && ((before ^ value) & 0x3F) != 0)
        {
            for (int c = 6; c <= 8; c++)
            {
                UpdateChannelKeys(c);
            }
        }
    }

    /// <summary>Renders one 48 kHz sample.</summary>
    /// <returns>The chip's output, at the SFX voices' scale (one full-scale channel ≈ <see cref="FmVoice.VoiceTrim"/>).</returns>
    public double Render()
    {
        double t = _clock / (double)AudioFormat.SampleRate;
        _clock++;
        _noiseClock += ClockHz / AudioFormat.SampleRate;
        while (_noiseClock >= 1)
        {
            _noiseClock -= 1;
            uint bit = ((_noise >> 22) ^ (_noise >> 17)) & 1;   // a 23-bit maximal LFSR
            _noise = ((_noise << 1) | bit) & 0x7FFFFF;
        }

        int bd = _reg[0xBD];

        // Tremolo: a triangle of 210 × 64 chip samples (≈ 3.7 Hz), 1 dB or 4.8 dB deep.
        // Vibrato: 8 × 1024 chip samples (≈ 6.1 Hz), ±7 or ±14 cents.
        double amDb = Triangle(t * ClockHz / (210.0 * 64.0)) * ((bd & 0x80) != 0 ? 4.8 : 1.0);
        double vibCents = ((2 * Triangle(t * ClockHz / 8192.0)) - 1) * ((bd & 0x40) != 0 ? 14.0 : 7.0);
        Frame frame = new Frame(amDb, Math.Pow(2, vibCents / 1200.0), (_reg[0x01] & 0x20) != 0);

        bool rhythm = (bd & 0x20) != 0;
        double sum = 0;
        for (int c = 0; c < (rhythm ? 6 : 9); c++)
        {
            sum += TwoOperator(c, frame, rhythm: false);
        }

        if (rhythm)
        {
            sum += 2 * TwoOperator(6, frame, rhythm: true);
            sum += 2 * Drums(frame);
        }

        return sum * FmVoice.VoiceTrim;
    }

    // ------------------------------------------------------------------------------ channels

    private static int Modulator(int channel) => ((channel / 3) * 8) + (channel % 3);

    private int Fnum(int channel) => _reg[0xA0 + channel] | ((_reg[0xB0 + channel] & 3) << 8);

    private int Block(int channel) => (_reg[0xB0 + channel] >> 2) & 7;

    /// <summary>A melodic channel, or the bass drum (which ignores the additive connection).</summary>
    private double TwoOperator(int channel, in Frame frame, bool rhythm)
    {
        Operator mod = _op[Modulator(channel)];
        Operator car = _op[Modulator(channel) + 3];
        if (mod.Stage == Stage.Off && car.Stage == Stage.Off)
        {
            return 0;
        }

        int fnum = Fnum(channel), block = Block(channel), c0 = _reg[0xC0 + channel];
        int modOff = Modulator(channel), carOff = modOff + 3;
        Advance(mod, modOff, fnum, block, frame);
        Advance(car, carOff, fnum, block, frame);

        int feedback = (c0 >> 1) & 7;
        double feedbackPhase = feedback == 0 ? 0 : (mod.Previous0 + mod.Previous1) / 2 * FmVoice.FeedbackScale[feedback];
        double m = Wave(modOff, mod.Phase + feedbackPhase, frame) * Amplitude(mod, modOff, fnum, block, frame);
        mod.Previous1 = mod.Previous0;
        mod.Previous0 = m;

        bool additive = (c0 & 1) != 0;
        if (additive)
        {
            double carrierAlone = Wave(carOff, car.Phase, frame) * Amplitude(car, carOff, fnum, block, frame);
            return rhythm ? carrierAlone : m + carrierAlone;
        }

        return Wave(carOff, car.Phase + (m * FmVoice.ModulationIndex), frame) * Amplitude(car, carOff, fnum, block, frame);
    }

    /// <summary>
    /// The four single-operator drums of rhythm mode: hi-hat (ch 7 modulator), snare (ch 7 carrier),
    /// tom (ch 8 modulator) and cymbal (ch 8 carrier).
    /// </summary>
    /// <remarks>
    /// The tom is an ordinary operator.  The other three replace their phase with a few BITS of the
    /// hi-hat and cymbal operators' phases, mixed with the noise generator: the snare takes the
    /// hi-hat's phase bit 8 (a square an octave above it) gated by noise; the hi-hat and cymbal take
    /// a ring-modulation-like XOR/OR of hi-hat bits 2/3/7 and cymbal bits 3/5, the hi-hat at a low
    /// level flipped by noise, the cymbal at full level.  Each drum keeps its own envelope, TL,
    /// waveform and key bit.
    /// </remarks>
    private double Drums(in Frame frame)
    {
        const int Hh = 0x11, Sd = 0x14, Tom = 0x12, Cym = 0x15;
        Operator hh = _op[Hh], sd = _op[Sd], tom = _op[Tom], cym = _op[Cym];
        int f7 = Fnum(7), b7 = Block(7), f8 = Fnum(8), b8 = Block(8);
        Advance(hh, Hh, f7, b7, frame);
        Advance(sd, Sd, f7, b7, frame);
        Advance(tom, Tom, f8, b8, frame);
        Advance(cym, Cym, f8, b8, frame);
        if (hh.Stage == Stage.Off && sd.Stage == Stage.Off && tom.Stage == Stage.Off && cym.Stage == Stage.Off)
        {
            return 0;
        }

        int hp = (int)(hh.Phase * 1024) & 0x3FF;
        int cp = (int)(cym.Phase * 1024) & 0x3FF;
        bool noise = (_noise & 1) != 0;
        bool ring = ((((hp >> 2) ^ (hp >> 7)) | (hp >> 3)) & 1) != 0 || (((cp >> 3) ^ (cp >> 5)) & 1) != 0;

        double sum = 0;
        if (hh.Stage != Stage.Off)
        {
            int p = ring ? (noise ? 0x2D0 : 0x234) : (noise ? 0x034 : 0x0D0);
            sum += Wave(Hh, p / 1024.0, frame) * Amplitude(hh, Hh, f7, b7, frame);
        }

        if (sd.Stage != Stage.Off)
        {
            int p = ((hp >> 8) & 1) != 0 ? 0x200 : 0x100;
            p ^= noise ? 0x100 : 0;
            sum += Wave(Sd, p / 1024.0, frame) * Amplitude(sd, Sd, f7, b7, frame);
        }

        if (tom.Stage != Stage.Off)
        {
            sum += Wave(Tom, tom.Phase, frame) * Amplitude(tom, Tom, f8, b8, frame);
        }

        if (cym.Stage != Stage.Off)
        {
            sum += Wave(Cym, (ring ? 0x300 : 0x100) / 1024.0, frame) * Amplitude(cym, Cym, f8, b8, frame);
        }

        return sum;
    }

    // ---------------------------------------------------------------------------- key handling

    private void UpdateChannelKeys(int channel)
    {
        bool key = (_reg[0xB0 + channel] & 0x20) != 0;
        int bd = _reg[0xBD];
        bool rhythm = (bd & 0x20) != 0;
        int mod = Modulator(channel), car = mod + 3;
        bool modKey = key, carKey = key;
        if (rhythm)
        {
            switch (channel)
            {
                case 6:
                    modKey |= (bd & 0x10) != 0;          // BD keys both operators
                    carKey |= (bd & 0x10) != 0;
                    break;
                case 7:
                    modKey |= (bd & 0x01) != 0;          // HH
                    carKey |= (bd & 0x08) != 0;          // SD
                    break;
                case 8:
                    modKey |= (bd & 0x04) != 0;          // TOM
                    carKey |= (bd & 0x02) != 0;          // CYM
                    break;
                default:
                    break;
            }
        }

        SetKey(_op[mod], modKey);
        SetKey(_op[car], carKey);
    }

    private static void SetKey(Operator o, bool on)
    {
        if (on && !o.Key)
        {
            o.Phase = 0;                          // key-on restarts the phase generator
            o.Stage = Stage.Attack;
        }
        else if (!on && o.Key && o.Stage != Stage.Off)
        {
            o.Stage = Stage.Release;
        }

        o.Key = on;
    }

    // ------------------------------------------------------------------------------ operators

    /// <summary>Advances one operator's phase and envelope by one 48 kHz sample.</summary>
    private void Advance(Operator o, int off, int fnum, int block, in Frame frame)
    {
        int r20 = _reg[0x20 + off];
        double hz = fnum * (double)(1 << block) * ClockHz / (1 << 20) * FmVoice.MultiplierTable[r20 & 0x0F];
        if ((r20 & 0x40) != 0)
        {
            hz *= frame.Vibrato;
        }

        o.Phase += hz / AudioFormat.SampleRate;
        o.Phase -= Math.Floor(o.Phase);

        if (o.Stage == Stage.Off)
        {
            return;
        }

        // The rate's key-scale offset: block·2 plus the F-Number's note-select bit, all four bits
        // with KSR set, the top two without.
        int nts = (_reg[0x08] & 0x40) != 0 ? (fnum >> 8) & 1 : (fnum >> 9) & 1;
        int offset = (block << 1) | nts;
        if ((r20 & 0x10) == 0)
        {
            offset >>= 2;
        }

        int r60 = _reg[0x60 + off], r80 = _reg[0x80 + off];
        const double Dt = 1.0 / AudioFormat.SampleRate;
        switch (o.Stage)
        {
            case Stage.Attack:
            {
                double seconds = AttackSeconds(EffectiveRate(r60 >> 4, offset));
                if (double.IsPositiveInfinity(seconds))
                {
                    break;
                }

                o.Envelope = seconds <= 0
                    ? 0
                    : o.Envelope - ((o.Envelope + EnvelopeStep) * AttackConstant / seconds * Dt);
                if (o.Envelope <= 0)
                {
                    o.Envelope = 0;
                    o.Stage = Stage.Decay;
                }

                break;
            }

            case Stage.Decay:
            {
                double sustain = (r80 >> 4) == 15 ? 93.0 : (r80 >> 4) * 3.0;
                if (o.Envelope >= sustain)
                {
                    o.Stage = Stage.Sustain;
                    break;
                }

                o.Envelope += Slope(EffectiveRate(r60 & 0x0F, offset)) * Dt;
                if (o.Envelope >= sustain)
                {
                    o.Envelope = sustain;
                    o.Stage = Stage.Sustain;
                }

                break;
            }

            case Stage.Sustain:
                if ((r20 & 0x20) == 0)
                {
                    // EG-TYP clear: a percussive patch keeps falling at the release rate while held.
                    Fall(o, Slope(EffectiveRate(r80 & 0x0F, offset)) * Dt);
                }

                break;
            case Stage.Release:
                Fall(o, Slope(EffectiveRate(r80 & 0x0F, offset)) * Dt);
                break;
            default:
                break;
        }
    }

    private static void Fall(Operator o, double step)
    {
        o.Envelope += step;
        if (o.Envelope >= MaxAttenuation)
        {
            o.Envelope = MaxAttenuation;
            o.Stage = Stage.Off;
        }
    }

    /// <summary>The operator's amplitude now: envelope + TL + key scaling + tremolo, in dB.</summary>
    private double Amplitude(Operator o, int off, int fnum, int block, in Frame frame)
    {
        if (o.Stage == Stage.Off)
        {
            return 0;
        }

        int r20 = _reg[0x20 + off], r40 = _reg[0x40 + off];
        double db = o.Envelope + ((r40 & 0x3F) * 0.75);
        db += KeyScaleAttenuationDb(r40 >> 6, fnum, block);

        if ((r20 & 0x80) != 0)
        {
            db += frame.TremoloDb;
        }

        return db >= MaxAttenuation ? 0 : Math.Exp(db * DbToNeper);
    }

    /// <summary>The four OPL2 waveforms (waveform select needs register 1 bit 5).</summary>
    private double Wave(int off, double phase, in Frame frame)
    {
        phase -= Math.Floor(phase);
        int select = frame.WaveSelect ? _reg[0xE0 + off] & 3 : 0;
        double s = Math.Sin(phase * 2 * Math.PI);
        return select switch
        {
            0 => s,
            1 => phase < 0.5 ? s : 0,                               // half sine
            2 => Math.Abs(s),                                       // rectified sine
            _ => (phase % 0.5) < 0.25 ? Math.Abs(s) : 0,            // the rising quarter, twice
        };
    }

    private static double Triangle(double cycles)
    {
        double f = cycles - Math.Floor(cycles);
        return f < 0.5 ? 2 * f : 2 - (2 * f);
    }

    /// <summary><c>4·R + offset</c>, capped at 63; R = 0 is "never".</summary>
    private static int EffectiveRate(int rate, int offset) => rate == 0 ? 0 : Math.Min(63, (4 * rate) + offset);

    /// <summary>The manual's attack time (0 → full level) for an effective rate.</summary>
    /// <remarks>2826.24 ms at rate 4 (R = 1), halving every four steps; each step within a group is a quarter faster.</remarks>
    private static double AttackSeconds(int rate) =>
        rate < 4 ? double.PositiveInfinity
        : rate >= 60 ? 0
        : 2.82624 / Math.Pow(2, (rate >> 2) - 1) / (1 + ((rate & 3) / 4.0));

    /// <summary>The decay/release slope in dB/s: 96 dB over the manual's decay time for the rate.</summary>
    /// <remarks>39280.64 ms at rate 4, halving every four steps; 2.40 ms from 60 on.</remarks>
    private static double Slope(int rate)
    {
        if (rate < 4)
        {
            return 0;
        }

        double seconds = rate >= 60 ? 0.00240 : 39.28064 / Math.Pow(2, (rate >> 2) - 1) / (1 + ((rate & 3) / 4.0));
        return MaxAttenuation / seconds;
    }

    /// <summary>The attack's exponent: <c>ln(96 / 0.1875 + 1)</c> time constants reach 0 dB in the attack time.</summary>
    private static readonly double AttackConstant = Math.Log((MaxAttenuation / EnvelopeStep) + 1);

    private static readonly double DbToNeper = -Math.Log(10) / 20;

    private enum Stage
    {
        Off,
        Attack,
        Decay,
        Sustain,
        Release,
    }

    private readonly record struct Frame(double TremoloDb, double Vibrato, bool WaveSelect);

    private sealed class Operator
    {
        public double Phase;
        public double Envelope = MaxAttenuation;
        public Stage Stage = Stage.Off;
        public bool Key;
        public double Previous0;
        public double Previous1;
    }
}
