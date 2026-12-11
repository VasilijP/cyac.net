using System.Buffers.Binary;

namespace CYAC.Formats.Mac;

/// <summary>How a Mac <c>snd </c> sample is stored.</summary>
public enum MacSoundEncoding
{
    /// <summary>Standard header: 8-bit unsigned mono PCM.</summary>
    Standard,

    /// <summary>Extended header: uncompressed PCM with its own channel count and sample size.</summary>
    Extended,

    /// <summary>Compressed header: packets of the codec named by <see cref="MacSound.CompressionId"/>.</summary>
    Compressed,
}

/// <summary>
/// One Mac <c>snd </c> resource (Sound Manager format 1 with a <c>bufferCmd</c>), parsed.
/// Compressed samples are not decoded: <see cref="Data"/> holds their packets.
/// </summary>
/// <param name="Encoding">Which sound header the resource carries.</param>
/// <param name="SampleRate">The sample rate in Hz.</param>
/// <param name="LoopStart">The first looped frame.</param>
/// <param name="LoopEnd">One past the last looped frame; a loop exists when this exceeds <see cref="LoopStart"/> + 1.</param>
/// <param name="BaseNote">The MIDI note the sample sounds at its own rate (60 = middle C).</param>
/// <param name="Channels">The channel count.</param>
/// <param name="SampleBits">Bits per sample (8 for a standard header).</param>
/// <param name="Frames">The frame count the header declares.</param>
/// <param name="CompressionId">0 when uncompressed, else the Sound Manager compression id (3 = MACE 3:1, 4 = MACE 6:1).</param>
/// <param name="Data">The sample bytes: PCM when uncompressed, packets when compressed.</param>
public sealed record MacSound(
    MacSoundEncoding Encoding,
    double SampleRate,
    int LoopStart,
    int LoopEnd,
    int BaseNote,
    int Channels,
    int SampleBits,
    int Frames,
    int CompressionId,
    ReadOnlyMemory<byte> Data)
{
    /// <summary>The resource id of the Mac Intro, the title tune (MACE-compressed).</summary>
    public const int IntroId = 2000;

    private const int SoundCommand = 80;
    private const int BufferCommand = 81;
    private const int DataBit = 0x8000;
    private const int StandardHeaderBytes = 22;
    private const int ExtendedHeaderBytes = 64;

    /// <summary>True when <see cref="Data"/> is compressed packets.</summary>
    public bool IsCompressed => Encoding == MacSoundEncoding.Compressed;

    /// <summary>
    /// The 8-bit unsigned PCM, or an empty span when the sample is compressed, 16-bit or not mono.
    /// </summary>
    public ReadOnlySpan<byte> Pcm8 =>
        !IsCompressed && SampleBits == 8 && Channels == 1 ? Data.Span : default;

    /// <summary>Parses a <c>snd </c> resource body.</summary>
    /// <param name="body">The resource bytes.</param>
    /// <exception cref="InvalidDataException">The body is not a format 1 sound with a sample buffer.</exception>
    public static MacSound Parse(ReadOnlyMemory<byte> body)
    {
        ReadOnlySpan<byte> s = body.Span;
        if (s.Length < 2 || U16(s, 0) != 1)
        {
            throw new InvalidDataException("not a format 1 snd resource");
        }

        int synths = U16(s, 2);
        int at = 4 + (synths * 6);
        if (at + 2 > s.Length)
        {
            throw new InvalidDataException("snd header is truncated");
        }

        int commands = U16(s, at);
        at += 2;
        int header = -1;
        for (int i = 0; i < commands && at + 8 <= s.Length; i++, at += 8)
        {
            int command = U16(s, at);
            if (command == (DataBit | SoundCommand) || command == (DataBit | BufferCommand))
            {
                header = (int)BinaryPrimitives.ReadUInt32BigEndian(s[(at + 4)..]);
                break;
            }
        }

        if (header < 0 || header > s.Length - StandardHeaderBytes)
        {
            throw new InvalidDataException("snd has no sample buffer command");
        }

        double rate = BinaryPrimitives.ReadUInt32BigEndian(s[(header + 8)..]) / 65536.0;
        int loopStart = I32(s, header + 12);
        int loopEnd = I32(s, header + 16);
        byte encode = s[header + 20];
        int baseNote = s[header + 21];
        int length = I32(s, header + 4);

        if (encode == 0)
        {
            int start = header + StandardHeaderBytes;
            int count = Math.Clamp(length, 0, s.Length - start);
            return new MacSound(
                MacSoundEncoding.Standard, rate, loopStart, loopEnd, baseNote, 1, 8, count, 0, body.Slice(start, count));
        }

        if ((encode != 0xFF && encode != 0xFE) || header + ExtendedHeaderBytes > s.Length)
        {
            throw new InvalidDataException($"unknown snd header encoding 0x{encode:X2}");
        }

        int channels = Math.Max(1, length);
        int frames = I32(s, header + 22);
        int sampleBits = U16(s, header + 62);
        int dataStart = header + ExtendedHeaderBytes;
        int available = s.Length - dataStart;
        if (encode == 0xFF)
        {
            int wanted = (int)Math.Min(available, (long)frames * channels * ((sampleBits + 7) / 8));
            return new MacSound(
                MacSoundEncoding.Extended, rate, loopStart, loopEnd, baseNote, channels, sampleBits, frames, 0,
                body.Slice(dataStart, Math.Max(0, wanted)));
        }

        int compression = I16(s, header + 56);
        return new MacSound(
            MacSoundEncoding.Compressed, rate, loopStart, loopEnd, baseNote, channels, sampleBits, frames, compression,
            body[dataStart..]);
    }

    private static int U16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt16BigEndian(s[at..]);

    private static int I16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt16BigEndian(s[at..]);

    private static int I32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt32BigEndian(s[at..]);
}
