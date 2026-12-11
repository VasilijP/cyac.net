using CYAC.Port.Audio;
using CYAC.Port.Core.Data;

namespace CYAC.Port.Host.Sound;

/// <summary>
/// Yeager's voice lines: draws one clip from a speech group and gives it to the mixer's PCM voice.
/// </summary>
/// <remarks>
/// <para>
/// A clip is decoded the first time it is wanted and kept: the whole set is a few megabytes at the
/// mixer's rate, and most runs use a handful.  The draw is presentation only — the original takes it
/// from its shared LFSR, the port never lets a sound decision near a simulation stream — so it uses
/// the system generator.
/// </para>
/// </remarks>
public sealed class SpeechPlayer
{
    private readonly DataTree _tree;
    private readonly SpeechGroups _groups;
    private readonly TextWriter _diagnostics;
    private readonly Dictionary<string, float[]?> _clips = [];

    /// <summary>Builds a player over the tree's clips.</summary>
    /// <param name="tree">The data tree (<c>audio/speech/</c>).</param>
    /// <param name="groups">Which clip belongs to which occasion.</param>
    /// <param name="diagnostics">Where a clip that cannot be read is reported, once.</param>
    public SpeechPlayer(DataTree tree, SpeechGroups groups, TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(diagnostics);
        _tree = tree;
        _groups = groups;
        _diagnostics = diagnostics;
    }

    /// <summary>The voice to put on the mixer.</summary>
    public PcmClipVoice Voice { get; } = new();

    /// <summary>Plays one clip drawn at random from <paramref name="group"/>; nothing for an unknown group.</summary>
    /// <param name="group">The group number, as the original passes it.</param>
    public void PlayGroup(int group)
    {
        IReadOnlyList<string> stems = _groups.Clips(group);
        if (stems.Count == 0)
        {
            return;
        }

        if (Load(stems[Random.Shared.Next(stems.Count)]) is { } clip)
        {
            Voice.Play(clip);
        }
    }

    private float[]? Load(string stem)
    {
        if (_clips.TryGetValue(stem, out float[]? known))
        {
            return known;
        }

        float[]? clip = null;
        try
        {
            clip = PcmClipVoice.Decode(_tree.SpeechWav(stem), _tree.SpeechClip(stem).SampleRate);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException
                                          or KeyNotFoundException or UnauthorizedAccessException)
        {
            _diagnostics.WriteLine($"warning: speech clip '{stem}' is off — {error.Message}");
        }

        _clips[stem] = clip;
        return clip;
    }
}
