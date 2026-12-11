using CYAC.Port.Core.Data;

namespace CYAC.Port.Audio;

/// <summary>What one <c>.SNG</c> step asks the AdLib sequencer to do.</summary>
public enum SngStepKind
{
    /// <summary><c>0xFn lo</c> — wait <c>(n&lt;&lt;8)|lo</c> ticks; zero STOPS the song.</summary>
    Delay,

    /// <summary><c>0xEn</c> — rewind to the start of the stream.</summary>
    Loop,

    /// <summary><c>0xCn p</c> — the channel's program.</summary>
    Program,

    /// <summary><c>0xBn v</c> — the channel's volume.</summary>
    Volume,

    /// <summary><c>0x9n [note]</c> — note on (no note byte on a rhythm channel).</summary>
    NoteOn,

    /// <summary><c>0x8n [note]</c> — note off.</summary>
    NoteOff,

    /// <summary>A status the handler consumes and ignores.</summary>
    Ignored,
}

/// <summary>One decoded step of a <c>.SNG</c> stream.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Channel">The status byte's low nibble.</param>
/// <param name="Operand">Ticks, program, volume byte or note byte; 0 when the status takes none.</param>
public readonly record struct SngStep(SngStepKind Kind, int Channel, int Operand)
{
    /// <summary>The steps of a data-tree music document, in stream order.</summary>
    /// <param name="song">The <c>audio/music/&lt;name&gt;.json</c> document.</param>
    /// <exception cref="InvalidDataException">The document is not in the AdLib dialect, or an event is unknown.</exception>
    public static IReadOnlyList<SngStep> FromDocument(MusicStreamDto song)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (!string.Equals(song.Dialect, "adl", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"{song.Source}: the {song.Dialect} dialect is not the AdLib sequencer's; only an adl stream plays here");
        }

        List<SngStep> steps = new List<SngStep>(song.Events?.Count ?? 0);
        foreach (MusicEventDto e in song.Events ?? [])
        {
            int channel = e.Channel ?? 0;
            steps.Add(e.Event switch
            {
                "delay" => new SngStep(SngStepKind.Delay, 0, e.Ticks ?? 0),
                "loop" => new SngStep(SngStepKind.Loop, channel, 0),
                "program" => new SngStep(SngStepKind.Program, channel, e.Program ?? 0),
                "volume" => new SngStep(SngStepKind.Volume, channel, e.ControllerValue ?? 0),
                "note_on" => new SngStep(SngStepKind.NoteOn, channel, e.Note ?? 0),
                "note_off" => new SngStep(SngStepKind.NoteOff, channel, e.Note ?? 0),
                "ignored" => new SngStep(SngStepKind.Ignored, channel, 0),
                _ => throw new InvalidDataException($"{song.Source}: \"{e.Event}\" is not a .SNG event"),
            });
        }

        return steps;
    }
}

/// <summary>
/// <c>adldrive.drv</c>'s <c>.SNG</c> sequencer, transcribed: the music half of <c>cmd 0x06</c>, the
/// event handler, the voice allocator and the patch / volume / key routines it shares with the SFX
/// engine, writing OPL2 registers exactly where the driver's <c>out</c> helper would.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tick</b> (<c>cmd06 @drv 0x02D5</c>).  <c>[0xEC9]</c> is BOTH the "song loaded" flag and the
/// delay counter: non-zero sends the tick to the sequencer instead of the SFX generators, which is
/// why a loaded song freezes them.  Each tick decrements it; on reaching zero the handler runs
/// events until the next delay, which reloads it with <c>(n&lt;&lt;8)|lo</c>.  So a delay of N
/// is N ticks, events at time 0 run on the first tick after <c>cmd 0x16</c> (which sets the flag
/// to 1), and a delay of ZERO stops the song outright.  <c>0xEn</c> rewinds the read pointer to
/// <c>[0xECD]</c> (the start <c>cmd 0x16</c> was given) and keeps reading in the same tick.
/// Channel volumes, programs and the voice table all carry over the loop.  The driver has no
/// tempo of its own: one event tick is one <c>cmd 0x06</c>, i.e. one tick of whatever calls it.
/// </para>
/// <para>
/// <b>Events</b> (handler <c>@drv 0x12D4</c>, status in <c>al</c>, channel in <c>bx</c>).
/// <c>0xBn v</c> stores <c>(0x7F − v) &gt;&gt; 1</c> into <c>[0xED1+n]</c>: an OPL attenuation
/// 0..63 in 0.75 dB steps that later REPLACES the carrier's TL bits.  <c>0xCn p</c> stores
/// <c>p</c> into <c>[0xEE1+n]</c>; nothing is programmed until a note needs it.  <c>0xAn</c>,
/// <c>0xDn</c> and anything below <c>0x80</c> are consumed and ignored.
/// </para>
/// <para>
/// <b>Melodic note on</b> (<c>@drv 0x131F</c>).  Notes below the table base are dropped.  The pitch
/// is <c>fnum[(note−base) mod 12]</c> at block <c>(note−base) / 12</c>.  The SIX melodic voices
/// (0..5 — the chip is in rhythm mode) are SHARED by all eleven melodic channels: the allocator
/// scans voices 5 → 0 for a free one (<c>[0xEF1+v] == 0xFF</c>) and takes the first free voice that
/// already holds the channel's program — then only the carrier TL is rewritten (<c>sub_0535</c>)
/// and the voice keyed (<c>sub_0578</c>) — else the LOWEST free voice, which is fully reprogrammed
/// (<c>sub_043E</c>).  With no free voice the note is DROPPED.  The voice remembers the note in
/// <c>[0xEF1]</c> and the program in <c>[0xEFC]</c>.
/// </para>
/// <para>
/// <b>Melodic note off</b> (<c>@drv 0x13EA</c>) finds the voice by (note, the channel's CURRENT
/// program), scanning 5 → 0, frees it and rewrites <c>B0</c> without the key bit: the OPL release.
/// It is not matched by channel — two channels on one program and note share the voice.
/// </para>
/// <para>
/// <b>Rhythm</b> (channels 0xB..0xF → voices 6..10 = BD, SD, TOM, CYM, HH; <c>@drv 0x143F</c> on,
/// <c>@0x14C3</c> off).  No note byte: the voice's pitch is fixed (<see cref="AdlMusicLayout.RhythmFnum"/>
/// / <see cref="AdlMusicLayout.TomFnum"/> at <see cref="AdlMusicLayout.RhythmBlock"/>), written to
/// <c>A6..A8/B6..B8</c> without a key bit when the patch is programmed; the drum is keyed by OR-ing
/// its bit into register 0xBD and released by clearing it.  A single-operator drum gets only the
/// MODULATOR half of the record (5 bytes) through its one operator slot, and no 0xC0 write.
/// </para>
/// <para>
/// <b>Patch programming</b> (<c>sub_043E @drv 0x043E</c>, shared with the SFX engine).  The channel
/// volume is MERGED INTO THE BANK RECORD ITSELF before the write — <c>rec[6] = (rec[6] &amp; 0xC0) |
/// vol</c> (and <c>rec[1]</c> too for an additive patch or a single-operator drum) — so the
/// carrier's TL is the channel volume, never the patch's own, and the bank in driver memory is
/// mutated as it plays.  Then register 0xC0 gets <c>rec[10]</c> (feedback/connection),
/// register 0xBD gets <c>(bd &amp; 0x3F) | rec[11]</c> — the record's top two bits set the chip-wide
/// tremolo and vibrato DEPTH (every shipped record carries 0, so after the first patch both are
/// shallow: 1 dB and 7 cents), and the ten operator bytes go to <c>0x20/0x40/0x60/0x80/0xE0</c> of
/// modulator then carrier.  It ends in <c>sub_0578</c>.
/// </para>
/// <para>
/// <b>Key</b> (<c>sub_0578 @drv 0x0578</c>).  <c>A0+v</c> = F-Number low; <c>B0+v</c> = block and
/// F-Number high, written with the key bit for mode 1 (note on), without it for mode 0 (note off),
/// and both (off, then on — a retrigger) for mode 2, which the sequencer never uses.  Voices 9 and
/// 10 have no frequency of their own and return at once.
/// </para>
/// </remarks>
public sealed class AdlSngSequencer
{
    // Driver-space state, at the driver's own addresses (drv; asset offset = drv + 0x10).
    private const int ChannelVolume = 0xED1;    // 16 bytes, `mov [bx+0xed1],cl` @drv 0x1302
    private const int ChannelProgram = 0xEE1;   // 16 bytes, `mov [bx+0xee1],al` @drv 0x1312
    private const int VoiceNote = 0xEF1;        // 11 bytes, 0xFF = free (`cmp [si+0xef1],0xff` @0x135F)
    private const int VoiceProgram = 0xEFC;     // 11 bytes, the program the voice holds (@0x1366)
    private const int VoiceCount = 11;          // cmd16 clears 0..10 (@drv 0x14FB)
    private const int ChannelCount = 16;        // cmd16 clears 0..15 (@drv 0x14E8)

    private readonly byte[] _d;
    private readonly AdlMusicLayout _layout;
    private readonly IReadOnlyList<SngStep> _steps;
    private readonly Action<int, int> _write;

    private int _delay;          // [0xEC9] — the music flag AND the delay counter
    private int _cursor;         // [0xECB] — the read pointer ([0xECD], the loop start, is 0)
    private int _rhythmValue;    // high byte of [0xB5F] — register 0xBD's value
    private int _fnum;           // [0xB65]
    private int _block;          // [0xB67]
    private int _volume;         // [0xB69]
    private int _voice;          // [0xB22] — the voice being programmed
    private int _keyVoice;       // [0xB24] — the voice sub_0578 keys
    private int _keyMode;        // [0xB36] — 0 off, 1 on, 2 retrigger

    /// <summary>Builds a sequencer over its own mutable copy of the driver.</summary>
    /// <param name="driver">The validated module (its bank is copied, then mutated as the song plays).</param>
    /// <param name="steps">The song.</param>
    /// <param name="write">Where a register write goes: <c>(register, value)</c>, the driver's <c>sub_086A</c>.</param>
    public AdlSngSequencer(AdlDriverImage driver, IReadOnlyList<SngStep> steps, Action<int, int> write)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(write);
        _d = driver.ToMutableCopy();
        _layout = AdlMusicLayout.Decode(_d);
        _steps = steps;
        _write = write;
    }

    /// <summary>The decoded layout.</summary>
    public AdlMusicLayout Layout => _layout;

    /// <summary>Whether a song is loaded and running (<c>[0xEC9] != 0</c>).</summary>
    public bool Playing => _delay != 0;

    /// <summary>How many times the stream has looped.</summary>
    public int Loops { get; private set; }

    /// <summary>Melodic and rhythm notes keyed.</summary>
    public long NotesPlayed { get; private set; }

    /// <summary>Melodic notes dropped because all six voices were busy.</summary>
    public long NotesDropped { get; private set; }

    /// <summary>The most melodic voices ever sounding at once.</summary>
    public int PeakVoices { get; private set; }

    /// <summary>The lowest and highest (block, F-Number) keyed, as a frequency in Hz at MULT 1.</summary>
    public (double Low, double High) PitchRange { get; private set; } = (double.MaxValue, 0);

    /// <summary><c>cmd 0x16 @drv 0x14CA</c> — start the song from its first byte.</summary>
    public void Play()
    {
        _delay = 0;
        _cursor = 0;
        InitDevice();
        for (int c = 0; c < ChannelCount; c++)
        {
            _d[ChannelVolume + c] = 0;
            _d[ChannelProgram + c] = 0;
        }

        for (int v = 0; v < VoiceCount; v++)
        {
            _d[VoiceNote + v] = 0xFF;
            _d[VoiceProgram + v] = 0xFF;
        }

        _delay = 1;
    }

    /// <summary>
    /// <c>cmd 0x18</c> = <c>cmd 0x08 @drv 0x01F7</c> — unload the song: the flag drops, every
    /// operator goes to TL 0x3F (<c>sub_0912</c>) and <c>sub_0927</c> clears the drum bits and sweeps
    /// <c>B0+x</c> to zero.
    /// </summary>
    /// <remarks>
    /// The sweep walks the 18-entry OPERATOR map, not the nine channels — a shipped bug: it writes
    /// <c>B0..B5, B8..BD, C0..C5</c>, so register 0xBD itself is zeroed (rhythm mode and both depths
    /// off) and <c>B6/B7</c> are never touched.  Transcribed as shipped; the audible effect is the
    /// same abrupt cut either way.
    /// </remarks>
    public void Unload()
    {
        _delay = 0;
        MuteAllOperators();
        _rhythmValue &= 0xE0;
        _write(0xBD, _rhythmValue);
        for (int i = 0; i < 18; i++)
        {
            _write(0xB0 + _d[_layout.OperatorMap + i], 0);
        }
    }

    /// <summary>The music half of <c>cmd 0x06 @drv 0x02D5</c>: one sequencer tick.</summary>
    public void Tick()
    {
        if (_delay == 0)
        {
            return;                              // je 0x322 — no song: the tick is the SFX engine's
        }

        _delay = (_delay - 1) & 0xFFFF;
        if (_delay != 0)
        {
            return;
        }

        // A stream with no delay in it would spin here for ever in the original; one pass over the
        // stream is the most any well-formed tick can need, so the port stops the song instead.
        for (int guard = 0; guard <= _steps.Count + 1; guard++)
        {
            if (_cursor >= _steps.Count)
            {
                return;                          // ran off the end without a loop: the song is over
            }

            SngStep step = _steps[_cursor++];
            switch (step.Kind)
            {
                case SngStepKind.Delay:
                    _delay = step.Operand & 0xFFF;   // mov [0xEC9],ax — 0 stops the song
                    return;
                case SngStepKind.Loop:
                    _cursor = 0;                     // mov ax,[0xECD] / mov [0xECB],ax
                    Loops++;
                    break;
                default:
                    Dispatch(step);
                    break;
            }
        }

        _delay = 0;
    }

    // ------------------------------------------------------------------ the event handler

    private void Dispatch(SngStep step)
    {
        int ch = step.Channel & 0x0F;
        switch (step.Kind)
        {
            case SngStepKind.Volume:
                // mov cx,0x7f / sub cx,ax / shr cx,1 / mov [bx+0xed1],cl (@drv 0x12FB)
                _d[ChannelVolume + ch] = (byte)(((0x7F - (step.Operand & 0xFF)) & 0xFFFF) >> 1);
                break;
            case SngStepKind.Program:
                _d[ChannelProgram + ch] = (byte)step.Operand;
                break;
            case SngStepKind.NoteOn when ch >= _layout.FirstRhythmChannel:
                RhythmOn(ch);
                break;
            case SngStepKind.NoteOn:
                MelodicOn(ch, step.Operand & 0xFF);
                break;
            case SngStepKind.NoteOff when ch >= _layout.FirstRhythmChannel:
                RhythmKey(ch - _layout.RhythmChannelToVoice, on: false);   // @drv 0x14C3
                break;
            case SngStepKind.NoteOff:
                MelodicOff(ch, step.Operand & 0xFF);
                break;
            default:
                break;
        }
    }

    /// <summary>@drv 0x131F — melodic note on.</summary>
    private void MelodicOn(int ch, int note)
    {
        if (note < _layout.NoteBase)
        {
            return;                                                    // jb 0x12EF — consumed, silent
        }

        SetPitch(note);
        _volume = _d[ChannelVolume + ch];
        int program = _d[ChannelProgram + ch];

        int fresh = -1;
        for (int v = _layout.TopMelodicVoice; v >= 0; v--)
        {
            if (_d[VoiceNote + v] != 0xFF)
            {
                continue;
            }

            if (_d[VoiceProgram + v] == program)
            {
                // @drv 0x13AA — a free voice already holding the patch: TL and key only.
                _keyVoice = v;
                _keyMode = 1;
                _d[VoiceNote + v] = (byte)note;
                _voice = v;
                WriteVolume(Record(program), _volume);
                KeyFrequency();
                Count();
                return;
            }

            fresh = v;                                                  // mov cx,si — the LOWEST free
        }

        if (fresh < 0)
        {
            NotesDropped++;                                             // all six busy: dropped
            return;
        }

        _voice = fresh;
        _keyMode = 1;
        _d[VoiceNote + fresh] = (byte)note;
        _d[VoiceProgram + fresh] = (byte)program;
        ProgramPatch(Record(program));
        Count();
    }

    /// <summary>@drv 0x13EA — melodic note off.</summary>
    private void MelodicOff(int ch, int note)
    {
        int program = _d[ChannelProgram + ch];
        for (int v = _layout.TopMelodicVoice; v >= 0; v--)
        {
            if (_d[VoiceProgram + v] != program || _d[VoiceNote + v] != note)
            {
                continue;
            }

            _d[VoiceNote + v] = 0xFF;
            _keyVoice = v;
            _keyMode = 0;
            SetPitch(note);
            KeyFrequency();
            return;
        }
    }

    /// <summary>@drv 0x143F — a rhythm slot's note on.</summary>
    private void RhythmOn(int ch)
    {
        int v = ch - _layout.RhythmChannelToVoice;
        _voice = v;
        _keyVoice = v;
        int program = _d[ChannelProgram + ch];
        if (_d[VoiceProgram + v] == program)
        {
            WriteVolume(Record(program), _d[ChannelVolume + ch]);       // @drv 0x149C
        }
        else
        {
            _volume = _d[ChannelVolume + ch];
            _block = _layout.RhythmBlock;
            _fnum = v == 8 ? _layout.TomFnum : _layout.RhythmFnum;
            _keyMode = 1;
            _d[VoiceProgram + v] = (byte)program;
            ProgramPatch(Record(program));
        }

        RhythmKey(_voice, on: true);                                   // sub_0622
        NotesPlayed++;
    }

    /// <summary><c>sub_0622</c> / <c>sub_0605</c> — set or clear the drum's bit in register 0xBD.</summary>
    private void RhythmKey(int voice, bool on)
    {
        int index = voice - 6;
        int bit = (uint)index < 5 ? _d[_layout.RhythmBitTable + index] : 0;
        _rhythmValue = on ? _rhythmValue | bit : _rhythmValue & ~bit & 0xFF;
        _write(0xBD, _rhythmValue);
    }

    private void SetPitch(int note)
    {
        int a = (note - _layout.NoteBase) & 0xFF;                       // sub al,base — byte arithmetic
        _block = a / _layout.NotesPerBlock;
        _fnum = _layout.Fnum(_d, a % _layout.NotesPerBlock);
    }

    private int Record(int program) => _layout.BankAddress + (AdlMusicLayout.PatchBytes * program);

    // ------------------------------------------------------- the routines shared with the SFX engine

    /// <summary><c>sub_043E</c> — program a voice from the 12-byte record at <paramref name="rec"/>.</summary>
    private void ProgramPatch(int rec)
    {
        int op = _layout.OperatorTable + (2 * _voice);
        bool single = _voice >= 7;
        if (single)
        {
            Merge(rec + 1, _volume);
        }
        else
        {
            if ((Byte(rec + 10) & 1) != 0)
            {
                Merge(rec + 1, _volume);                                // additive: both TLs
            }

            Merge(rec + 6, _volume);
            _write(0xC0 + _voice, Byte(rec + 10));
        }

        _rhythmValue = (_rhythmValue & 0x3F) | Byte(rec + 11);         // and [0xB5F],0x3FFF / or ah
        _write(0xBD, _rhythmValue & 0xFF);

        for (int di = 0; di < 10;)
        {
            _write(_d[_layout.RegisterBaseTable + di] + _d[op], Byte(rec + di));
            di++;
            if (di == 5)
            {
                if (single)
                {
                    break;                                              // one operator: 5 bytes
                }

                op++;
            }
        }

        _keyVoice = _voice;
        KeyFrequency();
    }

    /// <summary><c>sub_0535</c> — re-merge the volume into the TL byte and write only that register.</summary>
    private void WriteVolume(int rec, int volume)
    {
        bool single = _voice >= 7;
        int di = single ? 1 : 6;
        Merge(rec + di, volume);
        int op = _d[_layout.OperatorTable + (2 * _voice) + (single ? 0 : 1)];
        _write(0x40 + op, Byte(rec + di));
    }

    /// <summary><c>sub_0578</c> — frequency and key for <c>[0xB24]</c>.</summary>
    private void KeyFrequency()
    {
        int v = _keyVoice;
        if (v >= 9)
        {
            return;
        }

        _write(0xA0 + v, _fnum & 0xFF);
        int b0 = ((_block << 2) | (_fnum >> 8)) & 0xFF;
        if (v >= 6)
        {
            _write(0xB0 + v, b0);                                       // rhythm channel: never keyed here
            if (_keyMode == 2)
            {
                RhythmKey(v, on: true);
            }
        }
        else if (_keyMode == 0)
        {
            _write(0xB0 + v, b0);
        }
        else if (_keyMode == 1)
        {
            _write(0xB0 + v, b0 | 0x20);
        }
        else
        {
            _write(0xB0 + v, b0);
            _write(0xB0 + v, b0 | 0x20);
        }

        _keyMode = 0;
    }

    /// <summary><c>sub_0893</c> — the device init <c>cmd 0x16</c> runs before the first tick.</summary>
    private void InitDevice()
    {
        _write(0x01, 0x20);              // waveform select on
        _write(0x02, 0x00);
        _write(0x03, 0x00);
        _write(0x04, 0xE0);              // timers masked and reset
        _write(0x08, 0x00);              // CSM off, note-select 0
        _rhythmValue = _layout.InitialRhythmRegister;
        _write(0xBD, _rhythmValue);
        MuteAllOperators();
        for (int i = 17; i >= 0; i--)
        {
            int op = _d[_layout.OperatorMap + i];
            _write(0x20 + op, 0);
            _write(0x60 + op, 0);
            _write(0x80 + op, 0);
            _write(0xE0 + op, 0);
        }

        for (int c = 8; c >= 0; c--)
        {
            _write(0xB0 + c, 0);
        }
    }

    /// <summary><c>sub_0912</c> — TL 0x3F (−47 dB) on all eighteen operators.</summary>
    private void MuteAllOperators()
    {
        for (int i = 17; i >= 0; i--)
        {
            _write(0x40 + _d[_layout.OperatorMap + i], 0x3F);
        }
    }

    /// <summary><c>sub_0515</c> — <c>rec[x] = (rec[x] &amp; 0xC0) | vol</c>, in the bank itself.</summary>
    private void Merge(int at, int volume)
    {
        if ((uint)at < (uint)_d.Length)
        {
            _d[at] = (byte)((_d[at] & 0xC0) | volume);
        }
    }

    private int Byte(int at) => (uint)at < (uint)_d.Length ? _d[at] : 0;

    private void Count()
    {
        NotesPlayed++;
        int busy = 0;
        for (int v = 0; v <= _layout.TopMelodicVoice; v++)
        {
            busy += _d[VoiceNote + v] != 0xFF ? 1 : 0;
        }

        PeakVoices = Math.Max(PeakVoices, busy);
        double hz = _fnum * Math.Pow(2, _block) * Opl2Chip.ClockHz / (1 << 20);
        PitchRange = (Math.Min(PitchRange.Low, hz), Math.Max(PitchRange.High, hz));
    }
}
