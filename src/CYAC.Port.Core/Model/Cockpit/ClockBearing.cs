using CYAC.Port.Core.Primitives;
using CYAC.Port.Core.Sim.Combat;

namespace CYAC.Port.Core.Model.Cockpit;

/// <summary>
/// <c>oclock_bearing_format @image@0x0AAA4</c> — the "<c>N O'CLOCK</c>" line with its HI/LO suffix.  It lives in the
/// model because the wingmen's sighting call (<c>Sim.Session.CockpitRadio</c>) composes the same line on the
/// simulation side; <c>Render.Cockpit.TargetPanel.ClockBearing</c> delegates here.
/// </summary>
/// <remarks>
/// The bearing is <c>bearing2d(observer → subject) − heading</c>, mirrored (<c>0xB40 − r</c>) and scaled to twelve
/// hours with <c>0 → 12</c> (<c>image@0x0AAD0..0x0AB0F</c>); the suffix compares the two <c>[+0x0B]</c> altitude words in
/// feet against ±2,000 (<c>image@0x0AB22..0x0AB41</c>).  The three literals are DGROUP <c>[0x1000]</c>, <c>[0x100C]</c>
/// and <c>[0x1010]</c>, from the tree.
/// </remarks>
public static class ClockBearing
{
    /// <summary>The 2,880-unit circle.</summary>
    public const int FullTurnUnits = 0x0B40;

    /// <summary>The ±2,000 ft band inside which no HI/LO suffix is printed.</summary>
    public const int AltitudeSuffixFeet = 0x07D0;

    /// <summary>Formats the line, e.g. <c>3 O'CLOCK HI</c>.</summary>
    /// <param name="strings">The in-flight strings (the format and the two suffixes).</param>
    /// <param name="observer">The observer's position.</param>
    /// <param name="observerHeadingUnits">The observer's heading, BAM units.</param>
    /// <param name="subject">The subject's position.</param>
    public static string Format(
        InFlightStrings strings, CombatPosition observer, int observerHeadingUnits, CombatPosition subject)
    {
        ArgumentNullException.ThrowIfNull(strings);
        int world = CombatGeometry.Bearing2d(observer, subject);          // image@0x0AAD0
        int relative = ((world - observerHeadingUnits) % FullTurnUnits + FullTurnUnits)
            % FullTurnUnits;                                              // image@0x0AAD8/0x0AADC
        int mirrored = relative == 0 ? 0 : FullTurnUnits - relative;      // image@0x0AAE3..0x0AAFA
        int clock = (mirrored * 12) / FullTurnUnits;                      // image@0x0AB04
        if (clock == 0)
        {
            clock = 12;                                                   // image@0x0AB0F
        }

        // [+0x0B] is a WORD read at an ODD offset inside the Y i32 — the altitude in feet.
        short observerFeet = unchecked((short)(observer.Y >> 8));         // image@0x0AB22
        short subjectFeet = unchecked((short)(subject.Y >> 8));
        int delta = observerFeet - subjectFeet;                           // image@0x0AB2C
        string suffix = delta > AltitudeSuffixFeet
            ? strings.LowSuffix                                           // image@0x0AB36
            : delta < -AltitudeSuffixFeet ? strings.HighSuffix : string.Empty;  // image@0x0AB41

        return PrintfFormat.Format(strings.ClockFormat, clock) + suffix;
    }

    /// <summary>
    /// <see cref="Format"/> through <c>strlwr @image@0x00520</c> (A–Z only, <c>image@0x0052A</c>), as the sighting
    /// call appends it: <c>3 o'clock hi</c>.
    /// </summary>
    /// <param name="strings">The in-flight strings.</param>
    /// <param name="observer">The observer's position.</param>
    /// <param name="observerHeadingUnits">The observer's heading, BAM units.</param>
    /// <param name="subject">The subject's position.</param>
    public static string FormatLower(
        InFlightStrings strings, CombatPosition observer, int observerHeadingUnits, CombatPosition subject)
    {
        char[] text = Format(strings, observer, observerHeadingUnits, subject).ToCharArray();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is >= 'A' and <= 'Z')
            {
                text[i] = (char)(text[i] - 'A' + 'a');
            }
        }

        return new string(text);
    }
}
