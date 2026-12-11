using System.Buffers.Binary;
using CYAC.Formats.Mac;
using CYAC.Port.Audio;
using CYAC.Port.Core.Data;

namespace CYAC.Port.Host.Sound;

/// <summary>Loads the Mac sound resources <see cref="MacSfxMap"/> uses from the data tree.</summary>
public static class MacSoundBank
{
    /// <summary>The edition word for the DOS sounds.</summary>
    public const string Dos = "dos";

    /// <summary>The edition word for the Mac sounds.</summary>
    public const string Mac = "mac";

    /// <summary>Whether an edition word names the Mac edition (trimmed, case-insensitive).</summary>
    /// <param name="word">The word.</param>
    public static bool IsMac(string? word) => string.Equals(word?.Trim(), Mac, StringComparison.OrdinalIgnoreCase);

    private const string NotMonoPcm = "music: the Mac title tune (intro.wav) is not 16-bit mono PCM; using dos.";

    /// <summary>Reads every mapped sound the tree carries; uncompressed 8-bit mono only.</summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="diagnostics">Where an unusable resource is reported.</param>
    /// <returns>Sound id to sound; empty when the tree has no Mac sounds.</returns>
    public static Dictionary<int, SampleSound> Load(DataTree tree, TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(diagnostics);
        Dictionary<int, SampleSound> bank = [];
        HashSet<int> have = [.. tree.MacSoundIds];
        foreach (int id in MacSfxMap.SoundIds.Where(have.Contains))
        {
            try
            {
                MacSound sound = MacSound.Parse(tree.MacSound(id));
                ReadOnlySpan<byte> pcm = sound.Pcm8;
                if (pcm.IsEmpty || sound.SampleRate <= 0)
                {
                    diagnostics.WriteLine($"sound: Mac sound {id} is not 8-bit mono PCM; its tones stay on the FM generator.");
                    continue;
                }

                float[] samples = new float[pcm.Length];
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = (pcm[i] - 128) / 128f;
                }

                bank[id] = new SampleSound(samples, sound.SampleRate, sound.LoopStart, sound.LoopEnd);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or DataTreeNotFoundException)
            {
                diagnostics.WriteLine($"sound: Mac sound {id} not usable ({error.Message}); its tones stay on the FM generator.");
            }
        }

        return bank;
    }

    /// <summary>Reads the Mac title tune: <c>mac/sounds/intro.wav</c>, which the transform writes when ffmpeg was on PATH.</summary>
    /// <param name="tree">The data tree.</param>
    /// <param name="diagnostics">Where the reason is reported when the tune is unavailable.</param>
    /// <returns>The tune, or null (with one line printed) when the tree lacks it or it is not 16-bit mono PCM.</returns>
    public static SampleSound? LoadTitleMusic(DataTree tree, TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(diagnostics);
        try
        {
            (float[] Samples, double Rate)? wav = ReadWav(tree.MacIntroWav());
            if (wav is not { Samples.Length: > 0 } decoded)
            {
                diagnostics.WriteLine(NotMonoPcm);
                return null;
            }

            int loopStart = 0;
            int loopEnd = 0;
            if (tree.MacSoundIds.Contains(MacSound.IntroId))
            {
                MacSound header = MacSound.Parse(tree.MacSound(MacSound.IntroId));
                loopStart = header.LoopStart;
                loopEnd = header.LoopEnd;
            }

            return new SampleSound(decoded.Samples, decoded.Rate, loopStart, loopEnd);
        }
        catch (DataTreeNotFoundException)
        {
            diagnostics.WriteLine(
                "music: title-music mac needs mac/sounds/intro.wav, which the transform writes only when ffmpeg is on PATH "
                + "at convert time; install ffmpeg and start again. Using dos.");
            return null;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException)
        {
            diagnostics.WriteLine($"music: the Mac title tune is not usable ({error.Message}); using dos.");
            return null;
        }
    }

    private static (float[] Samples, double Rate)? ReadWav(byte[] file)
    {
        ReadOnlySpan<byte> s = file;
        if (s.Length < 12 || !s[..4].SequenceEqual("RIFF"u8) || !s.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("not a RIFF/WAVE file");
        }

        int at = 12;
        double rate = 0;
        bool format = false;
        while (at + 8 <= s.Length)
        {
            ReadOnlySpan<byte> id = s.Slice(at, 4);
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 4)..]), (uint)(s.Length - at - 8));
            ReadOnlySpan<byte> body = s.Slice(at + 8, size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(body) == 1
                         && BinaryPrimitives.ReadUInt16LittleEndian(body[2..]) == 1
                         && BinaryPrimitives.ReadUInt16LittleEndian(body[14..]) == 16;
                rate = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!format || rate <= 0)
                {
                    return null;
                }

                float[] samples = new float[size / 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(i * 2)..]) / 32768f;
                }

                return (samples, rate);
            }

            at += 8 + size + (size & 1);
        }

        return null;
    }

    /// <summary>Applies an edition word to a runtime: loads the bank on first use and falls back to DOS with one line.</summary>
    /// <param name="runtime">The runtime.</param>
    /// <param name="tree">The data tree.</param>
    /// <param name="edition">The requested edition (<see cref="Dos"/> or <see cref="Mac"/>).</param>
    /// <param name="diagnostics">Where the fallback line goes.</param>
    /// <returns>The edition now in effect.</returns>
    public static string Apply(AudioRuntime runtime, DataTree tree, string? edition, TextWriter diagnostics)
    {
        if (!IsMac(edition))
        {
            runtime.MacEdition = false;
            return Dos;
        }

        runtime.MacBank ??= Load(tree, diagnostics);
        if (runtime.MacBank.Count == 0)
        {
            diagnostics.WriteLine("sound: sound-edition mac needs the Mac edition's sounds in the data tree; using dos.");
            runtime.MacEdition = false;
            return Dos;
        }

        runtime.MacEdition = true;
        return Mac;
    }
}
