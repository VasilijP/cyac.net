namespace CYAC.Port.Audio;

/// <summary>
/// Where <c>adldrive.drv</c> keeps the facts its <c>.SNG</c> sequencer makes sound from — the FM
/// patch bank, the F-Number table, the note base, the rhythm pitches and the chip's rhythm-mode
/// set-up — each DECODED from the instruction that uses it, never typed into the port.
/// </summary>
/// <remarks>
/// <para>
/// Every address here is drv-space (<see cref="AdlDriverImage"/>: <c>adldrive.code.bin[X]</c> is
/// <c>drv:X</c>, and <c>asset:1b/adldrive.drv@X+0x10</c>).  Each value is read out of the immediate
/// operand of the instruction cited beside it, after checking that the opcode byte(s) in front of
/// the operand are the ones the disassembly shows, so a different driver build is a loud
/// <see cref="InvalidDataException"/> rather than a wrong-sounding song.
/// </para>
/// <para>
/// <b>The bank.</b>  The note-on handler forms the patch address as <c>bank + 12 × program</c>
/// (<c>add ax,ax</c> ×3 into <c>bx</c> = ×4 + ×8, drv <c>@0x1399..0x13A1</c>) and hands
/// <c>bank − 0x48</c> to the patch programmer <c>sub_043E</c>, which reads the record at
/// <c>[bx+di+0x48]</c> — the same <c>+0x48</c> the SFX segments embed their patch at, so ONE
/// programmer serves both.  The bank runs from <see cref="BankAddress"/> up to the sequencer's own
/// first instruction (drv <c>0x12D4</c>), 79 records.
/// </para>
/// </remarks>
public sealed class AdlMusicLayout
{
    /// <summary>Bytes per patch record: 5 modulator registers, 5 carrier, reg 0xC0, the 0xBD merge.</summary>
    public const int PatchBytes = 12;

    /// <summary>drv-space address of the sequencer's event handler (<c>cmd 0x1A</c>'s routine).</summary>
    /// <remarks>The bank ends where this begins.</remarks>
    public const int EventHandler = 0x12D4;

    private AdlMusicLayout()
    {
    }

    /// <summary>drv address of the 12-byte patch bank.</summary>
    /// <remarks><c>mov bx,imm16</c> @drv <c>0x1394</c> (and <c>0x13BF / 0x1484 / 0x14A0</c>).</remarks>
    public int BankAddress { get; private init; }

    /// <summary>How many whole records fit between the bank and the handler.</summary>
    public int BankRecords => (EventHandler - BankAddress) / PatchBytes;

    /// <summary>drv address of the 12-word F-Number table, one octave from <see cref="NoteBase"/>.</summary>
    /// <remarks><c>mov ax,[si+imm16]</c> @drv <c>0x1341</c> (and <c>mov ax,[bx+imm16]</c> @<c>0x1430</c>).</remarks>
    public int FnumTable { get; private init; }

    /// <summary>The note byte the table starts at; lower notes are consumed and not played.</summary>
    /// <remarks><c>sub al,imm8</c> @drv <c>0x132D</c> (and <c>0x141E</c>).</remarks>
    public int NoteBase { get; private init; }

    /// <summary>Semitones per OPL block (the octave loop's <c>sub al,imm8</c> @drv <c>0x1335</c>).</summary>
    public int NotesPerBlock { get; private init; }

    /// <summary>
    /// The first status-byte channel the handler treats as a RHYTHM slot (<c>cmp bx,imm8</c> @drv
    /// <c>0x1317</c>); a rhythm slot's voice index is <c>channel − <see cref="RhythmChannelToVoice"/></c>.
    /// </summary>
    public int FirstRhythmChannel { get; private init; }

    /// <summary>The <c>sub si,imm8</c> @drv <c>0x1441</c> that maps a rhythm channel to its voice 6..10.</summary>
    public int RhythmChannelToVoice { get; private init; }

    /// <summary>The highest MELODIC voice the allocator scans (<c>mov si,imm16</c> @drv <c>0x1358</c>).</summary>
    /// <remarks>
    /// Five: voices 0..5, six melodic channels, because the chip runs in RHYTHM MODE and channels
    /// 6..8 belong to the five drums.
    /// </remarks>
    public int TopMelodicVoice { get; private init; }

    /// <summary>The F-Number the rhythm handler programs for voices 6 and 7 (BD, SD/HH).</summary>
    /// <remarks><c>mov word [0xB65],imm16</c> @drv <c>0x1465</c>.</remarks>
    public int RhythmFnum { get; private init; }

    /// <summary>The F-Number it programs for voice 8 (TOM/CYM).</summary>
    /// <remarks><c>mov word [0xB65],imm16</c> @drv <c>0x1470</c>, behind <c>cmp si,8</c> @<c>0x146B</c>.</remarks>
    public int TomFnum { get; private init; }

    /// <summary>The block (octave) every rhythm voice is programmed at.</summary>
    /// <remarks><c>mov word [0xB67],imm16</c> @drv <c>0x145F</c>.</remarks>
    public int RhythmBlock { get; private init; }

    /// <summary>The value the device init writes to register 0xBD (rhythm mode on, both depths deep).</summary>
    /// <remarks><c>mov bl,0xBD / mov bh,imm8</c> @drv <c>0x08C2</c>.</remarks>
    public int InitialRhythmRegister { get; private init; }

    /// <summary>drv address of the 11 × 2-byte voice → operator-offset table.</summary>
    /// <remarks>
    /// <c>add cx,imm16</c> @drv <c>0x046F</c>.  A <c>0xFF</c> second byte marks a single-operator
    /// rhythm voice.
    /// </remarks>
    public int OperatorTable { get; private init; }

    /// <summary>drv address of the 5-byte rhythm voice → register-0xBD bit table.</summary>
    /// <remarks><c>add bx,imm16</c> @drv <c>0x0627</c> (key on) and <c>0x060A</c> (key off).</remarks>
    public int RhythmBitTable { get; private init; }

    /// <summary>drv address of the 10-byte operator register-base table the programmer walks.</summary>
    /// <remarks><c>mov bx,imm16</c> @drv <c>0x04DD</c>.</remarks>
    public int RegisterBaseTable { get; private init; }

    /// <summary>drv address of the 18-byte operator map the device init sweeps.</summary>
    /// <remarks><c>mov bx,imm16</c> @drv <c>0x094B</c> (<c>xlatb</c> at <c>0x094F</c>).</remarks>
    public int OperatorMap { get; private init; }

    /// <summary>The PIT divisor of the driver's OWN timer hook (<c>mov ax,imm16</c> @drv <c>0x0072</c>).</summary>
    /// <remarks>
    /// <c>cmd 0x0E</c> installs it; CYAC never sends that command (it ticks the driver from its own
    /// 256 Hz PIT), so this is the rate the library ran its songs at standalone, kept for comparison.
    /// </remarks>
    public int StandaloneTimerDivisor { get; private init; }

    /// <summary>The library's standalone tick rate, <c>1,193,182 / divisor</c> Hz (≈ 236.7).</summary>
    public double StandaloneTickRate => 1_193_182.0 / StandaloneTimerDivisor;

    /// <summary>Decodes the layout from driver-space bytes.</summary>
    /// <param name="d">The module, index 0 == <c>drv:0</c>.</param>
    /// <exception cref="InvalidDataException">An instruction is not the one the layout is read from.</exception>
    public static AdlMusicLayout Decode(byte[] d)
    {
        ArgumentNullException.ThrowIfNull(d);
        int bank = Imm16(d, 0x1394, 0xBB);                // mov bx,imm16
        Require(Imm16(d, 0x13BF, 0xBE) == bank, 0x13BF, "the second bank reference disagrees");
        int fnum = Imm16(d, 0x1341, 0x8B, 0x84);          // mov ax,[si+imm16]
        Require(Imm16(d, 0x1430, 0x8B, 0x87) == fnum, 0x1430, "the note-off pitch table disagrees");
        int noteBase = Imm8(d, 0x132D, 0x2C);             // sub al,imm8
        Require(Imm8(d, 0x141E, 0x2C) == noteBase, 0x141E, "the note-off note base disagrees");

        AdlMusicLayout layout = new AdlMusicLayout
        {
            BankAddress = bank,
            FnumTable = fnum,
            NoteBase = noteBase,
            NotesPerBlock = Imm8(d, 0x1335, 0x2C),
            FirstRhythmChannel = Imm8(d, 0x1317, 0x83, 0xFB),   // cmp bx,imm8
            RhythmChannelToVoice = Imm8(d, 0x1441, 0x83, 0xEE), // sub si,imm8
            TopMelodicVoice = Imm16(d, 0x1358, 0xBE),           // mov si,imm16
            RhythmBlock = Imm16(d, 0x145F, 0xC7, 0x06, 0x67, 0x0B),
            RhythmFnum = Imm16(d, 0x1465, 0xC7, 0x06, 0x65, 0x0B),
            TomFnum = Imm16(d, 0x1470, 0xC7, 0x06, 0x65, 0x0B),
            InitialRhythmRegister = Imm8(d, 0x08C4, 0xB7),      // after mov bl,0xBD
            OperatorTable = Imm16(d, 0x046F, 0x81, 0xC1),       // add cx,imm16
            RhythmBitTable = Imm16(d, 0x0627, 0x81, 0xC3),      // add bx,imm16
            RegisterBaseTable = Imm16(d, 0x04DD, 0xBB),
            OperatorMap = Imm16(d, 0x094B, 0xBB),
            StandaloneTimerDivisor = Imm16(d, 0x0072, 0xB8),
        };

        Require(d[0x08C2] == 0xB3 && d[0x08C3] == 0xBD, 0x08C2, "the device init does not program register 0xBD");
        Require(Imm16(d, 0x060A, 0x81, 0xC3) == layout.RhythmBitTable, 0x060A, "the rhythm key-off table disagrees");
        Require(layout.NotesPerBlock is > 0 and <= 12, 0x1335, "a block is not an octave of semitones");
        Require(bank > 0 && bank < EventHandler && layout.BankRecords > 0, 0x1394, "the bank is not below the handler");
        Require(fnum + (2 * layout.NotesPerBlock) <= bank, 0x1341, "the pitch table overlaps the bank");
        Require(layout.StandaloneTimerDivisor > 0, 0x0072, "the timer divisor is zero");
        int[] tables = [layout.OperatorTable + 22, layout.RhythmBitTable + 5, layout.RegisterBaseTable + 10, layout.OperatorMap + 18];
        foreach (int end in tables)
        {
            Require(end <= d.Length, 0x046F, "a register table runs past the module");
        }

        return layout;
    }

    /// <summary>The F-Number of semitone <paramref name="semitone"/> (0..11) of the table.</summary>
    /// <param name="d">Driver-space bytes.</param>
    /// <param name="semitone">The index.</param>
    internal int Fnum(byte[] d, int semitone) =>
        d[FnumTable + (2 * semitone)] | (d[FnumTable + (2 * semitone) + 1] << 8);

    private static int Imm16(byte[] d, int at, params byte[] opcode)
    {
        Expect(d, at, opcode);
        int operand = at + opcode.Length;
        return d[operand] | (d[operand + 1] << 8);
    }

    private static int Imm8(byte[] d, int at, params byte[] opcode)
    {
        Expect(d, at, opcode);
        return d[at + opcode.Length];
    }

    private static void Expect(byte[] d, int at, byte[] opcode)
    {
        if (at + opcode.Length + 2 > d.Length)
        {
            throw new InvalidDataException($"adldrive.drv is too short to hold the instruction at drv 0x{at:X4}");
        }

        for (int i = 0; i < opcode.Length; i++)
        {
            if (d[at + i] != opcode[i])
            {
                throw new InvalidDataException(
                    $"adldrive.drv: the music engine's instruction at drv 0x{at:X4} is not the one its "
                        + $"layout is decoded from (byte {i} is 0x{d[at + i]:X2}, expected 0x{opcode[i]:X2}) — "
                        + "a different driver build?");
            }
        }
    }

    private static void Require(bool condition, int at, string what)
    {
        if (!condition)
        {
            throw new InvalidDataException($"adldrive.drv: {what} (drv 0x{at:X4})");
        }
    }
}
