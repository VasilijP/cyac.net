using System.Text;
using CYAC.Port.Core.Data;

namespace CYAC.Port.Host.Sound;

/// <summary>
/// The original's speech GROUPS: Yeager's voice lines, bundled by occasion, read from the program
/// image so that no clip name is written in the port's source.
/// </summary>
/// <remarks>
/// <para>
/// <b>The original.</b> <c>speech_group_play @image@0x25493</c> takes a group number in <c>AX</c>,
/// skips that many zero-terminated runs of near string pointers from the table at DGROUP+0x35AA,
/// counts the run it lands on, draws one entry at random (<c>prng_rand_bounded</c>) and plays that
/// clip (<c>image@0x2539E</c>).  The pointers name the <c>.SND</c> clips of <c>4a.lib</c> by stem.
/// </para>
/// <para>
/// <b>Who asks.</b> Three callers, each on the FIRST pass of its screen's event loop:
/// the main menu with group 0 (<c>image@0x257FE</c>, once per launch behind a flag that starts set);
/// MISSION DESCRIPTION with the mission's own rating, 1..3 (<c>image@0x25B5D</c>, byte
/// <c>+0x05</c> of the scenario record, <see cref="Core.Model.Mission.MissionEntry.DifficultyRating"/>);
/// and the debrief with 4, 5 or 6 (<c>image@0x2622F</c>).
/// </para>
/// </remarks>
public sealed class SpeechGroups
{
    /// <summary>The main menu's greeting.</summary>
    public const int Menu = 0;

    /// <summary>
    /// A CUSTOM sortie's group at the debrief when it was <b>won</b> (<c>image@0x2623D</c>): the
    /// same number a historic accomplished mission carries.
    /// </summary>
    public const int Accomplished = 4;

    /// <summary>The group when the sortie ended without a win (<c>image@0x26242</c>).</summary>
    public const int NotAccomplished = 5;

    /// <summary>The group when the player was destroyed (<c>image@0x2622C</c>).</summary>
    public const int Dead = 6;

    /// <summary>DGROUP offset of the pointer table (<c>mov si,0x35AA</c> @<c>image@0x2549A</c>).</summary>
    private const int TableOffset = 0x35AA;

    private const int MaxGroups = 32;

    private readonly string[][] _groups;

    private SpeechGroups(string[][] groups) => _groups = groups;

    /// <summary>How many groups the table holds.</summary>
    public int Count => _groups.Length;

    /// <summary>The clip stems of one group, in the table's order; empty when there is no such group.</summary>
    /// <param name="group">The group number, as the original passes it.</param>
    public IReadOnlyList<string> Clips(int group) =>
        group >= 0 && group < _groups.Length ? _groups[group] : [];

    /// <summary>Reads the table out of the unpacked program image.</summary>
    /// <param name="image">The layer-1 image (<c>exe/image.l1.bin</c>).</param>
    /// <exception cref="InvalidDataException">The image has no table where the original keeps it.</exception>
    public static SpeechGroups FromProgramImage(ReadOnlySpan<byte> image)
    {
        List<string[]> groups = [];
        List<string> run = [];
        int at = DgroupConstants.DgroupImageBase + TableOffset;
        while (groups.Count < MaxGroups && at + 2 <= image.Length)
        {
            int pointer = image[at] | (image[at + 1] << 8);
            at += 2;
            if (pointer == 0)
            {
                groups.Add([.. run]);
                run.Clear();
                continue;
            }

            // A pointer into the string pool lies below the table; anything else is the data after it.
            if (pointer >= TableOffset || StemAt(image, pointer) is not { } stem)
            {
                break;
            }

            run.Add(stem);
        }

        if (groups.Count <= Dead || groups.Take(Dead + 1).Any(g => g.Length == 0))
        {
            throw new InvalidDataException(
                $"the program image holds {groups.Count} speech group(s) at DGROUP+0x{TableOffset:X}; "
                + $"the debrief needs at least {Dead + 1}");
        }

        return new SpeechGroups([.. groups]);
    }

    private static string? StemAt(ReadOnlySpan<byte> image, int dgroupOffset)
    {
        int start = DgroupConstants.DgroupImageBase + dgroupOffset;
        if (start >= image.Length)
        {
            return null;
        }

        int length = image[start..].IndexOf((byte)0);
        if (length is <= 0 or > 16)
        {
            return null;
        }

        ReadOnlySpan<byte> text = image.Slice(start, length);
        foreach (byte b in text)
        {
            if (!(b is >= (byte)'a' and <= (byte)'z' || b is >= (byte)'0' and <= (byte)'9'))
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(text);
    }
}
