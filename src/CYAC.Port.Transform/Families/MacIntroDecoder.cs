using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using CYAC.Formats.Mac;

namespace CYAC.Port.Transform.Families;

/// <summary>
/// Decodes the Mac Intro (<c>snd </c> 2000, MACE-compressed) to WAV by handing an AIFF-C wrapper of its packets to
/// an <c>ffmpeg</c> found on PATH.  No decoder code or tables are part of this repository.
/// </summary>
public static class MacIntroDecoder
{
    /// <summary>Tree path of the decoded Intro.</summary>
    public const string OutputName = "intro.wav";

    private const string FfmpegName = "ffmpeg";
    private const string MaxOutputBytes = "268435456";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    /// <summary>Decodes the Intro's MACE sound with ffmpeg.</summary>
    /// <param name="body">The <c>snd </c> resource body.</param>
    /// <param name="skipped">Why nothing was produced, when the result is null and a reason applies (null when the sound is simply not MACE mono).</param>
    /// <returns>The WAV bytes, or null.</returns>
    internal static byte[]? TryDecode(ReadOnlyMemory<byte> body, out string? skipped)
    {
        skipped = null;
        MacSound sound;
        try
        {
            sound = MacSound.Parse(body);
        }
        catch (InvalidDataException ex)
        {
            skipped = $"snd {MacSound.IntroId} is not parseable ({ex.Message})";
            return null;
        }

        if (!sound.IsCompressed || sound.CompressionId is not (3 or 4) || sound.Channels != 1 || sound.SampleBits != 8)
        {
            return null;
        }

        if (sound.SampleRate <= 0 || !double.IsFinite(sound.SampleRate))
        {
            skipped = "the sound declares no usable sample rate";
            return null;
        }

        string work = Path.Combine(Path.GetTempPath(), "cyac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string input = Path.Combine(work, "in.aifc");
            string output = Path.Combine(work, "out.wav");
            File.WriteAllBytes(input, Wrap(sound));
            if (FindFfmpeg() is not { } ffmpeg)
            {
                skipped = "ffmpeg is not on PATH";
                return null;
            }

            ProcessStartInfo start = new(ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
            foreach (string arg in new[]
                     {
                         "-nostdin", "-y", "-v", "error", "-i", input, "-map_metadata", "-1", "-fs", MaxOutputBytes, "-f", "wav", output,
                     })
            {
                start.ArgumentList.Add(arg);
            }

            try
            {
                using Process? process = Process.Start(start);
                if (process is null)
                {
                    skipped = "ffmpeg did not start";
                    return null;
                }

                Task<string> error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(Timeout))
                {
                    process.Kill(true);
                    skipped = "ffmpeg timed out";
                    return null;
                }

                string message = error.Wait(Timeout) ? error.Result.Trim() : string.Empty;
                if (process.ExitCode != 0 || !File.Exists(output))
                {
                    skipped = $"ffmpeg could not decode it ({message})";
                    return null;
                }
            }
            catch (Win32Exception)
            {
                skipped = "ffmpeg could not be started";
                return null;
            }

            return File.ReadAllBytes(output);
        }
        finally
        {
            try
            {
                Directory.Delete(work, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The <c>ffmpeg</c> the decode would run: the first in an absolute PATH folder, or null.</summary>
    public static string? FindFfmpeg()
    {
        string[] names = OperatingSystem.IsWindows() ? [FfmpegName + ".exe"] : [FfmpegName];
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (!Path.IsPathRooted(directory))
            {
                continue;
            }

            foreach (string name in names)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static byte[] Wrap(MacSound sound)
    {
        ReadOnlySpan<byte> data = sound.Data.Span;
        int ssnd = 8 + data.Length;
        int pad = ssnd & 1;
        byte[] file = new byte[12 + 12 + 8 + 24 + 8 + ssnd + pad];
        Span<byte> w = file;
        "FORM"u8.CopyTo(w);
        BinaryPrimitives.WriteInt32BigEndian(w[4..], file.Length - 8);
        "AIFC"u8.CopyTo(w[8..]);
        "FVER"u8.CopyTo(w[12..]);
        BinaryPrimitives.WriteInt32BigEndian(w[16..], 4);
        BinaryPrimitives.WriteUInt32BigEndian(w[20..], 0xA2805140);
        "COMM"u8.CopyTo(w[24..]);
        BinaryPrimitives.WriteInt32BigEndian(w[28..], 24);
        BinaryPrimitives.WriteInt16BigEndian(w[32..], 1);
        BinaryPrimitives.WriteInt32BigEndian(w[34..], sound.Frames);
        BinaryPrimitives.WriteInt16BigEndian(w[38..], 8);
        WriteIeee80Extended(sound.SampleRate, w[40..50]);
        (sound.CompressionId == 3 ? "MAC3"u8 : "MAC6"u8).CopyTo(w[50..]);
        w[54] = 0;
        w[55] = 0;
        "SSND"u8.CopyTo(w[56..]);
        BinaryPrimitives.WriteInt32BigEndian(w[60..], ssnd);
        data.CopyTo(w[72..]);
        return file;
    }

    private static void WriteIeee80Extended(double value, Span<byte> destination)
    {
        int exponent = (int)Math.Floor(Math.Log2(value));
        ulong mantissa = (ulong)(value / Math.Pow(2, exponent) * Math.Pow(2, 63));
        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(exponent + 16383));
        BinaryPrimitives.WriteUInt64BigEndian(destination[2..], mantissa);
    }
}
