using CYAC.Port.Render;

namespace CYAC.Port.Host.Input;

/// <summary>
/// The LOOK axes as SNAP VIEWS: a PORT ADDITION.  The original has no look stick; its cockpit views are the F2..F6
/// keys (<c>view_mode_setter @image@0x32690</c>), and this turns a right-stick deflection into those same view
/// requests.
/// </summary>
/// <remarks>
/// <para>
/// Beyond <see cref="SnapThreshold"/> on either axis the dominant axis selects
/// <see cref="ViewMode.CockpitLeft"/> / <see cref="ViewMode.CockpitRight"/> (X) or
/// <see cref="ViewMode.CockpitUp"/> / <see cref="ViewMode.CockpitBack"/> (Y: −1 = stick forward = up, +1 = stick back = behind — the same sign as the flight stick),
/// and the view that was current when the snap BEGAN is remembered.  When both axes are back inside
/// <see cref="ReleaseThreshold"/> (hysteresis: a stick hovering at the edge does not flicker) the
/// remembered view is requested again.  Moving from one snap straight to another keeps the
/// remembered view.
/// </para>
/// <para>
/// It only ever REQUESTS; the rasterizer decides.  While the ESC menu is up it drops the whole input
/// frame (<c>FlightRasterizer.Render</c>, "while it is up NOTHING else reads the frame"), and the
/// front end never reads <c>RequestedView</c>.
/// </para>
/// </remarks>
public sealed class LookSnap
{
    /// <summary>|axis| beyond which a snap begins.</summary>
    public const float SnapThreshold = 0.5f;

    /// <summary>Both |axes| inside this to release it.</summary>
    public const float ReleaseThreshold = 0.35f;

    private ViewMode? _snapped;
    private ViewMode _remembered = ViewMode.CockpitForward;

    /// <summary>The snap view in effect, or null when the look stick is released.</summary>
    public ViewMode? Snapped => _snapped;

    /// <summary>The view the release will restore.</summary>
    public ViewMode Remembered => _remembered;

    /// <summary>Feeds one frame's look axes.</summary>
    /// <param name="x">Look X, −1 left .. +1 right.</param>
    /// <param name="y">Look Y, −1 forward (look up) .. +1 back (look behind).</param>
    /// <param name="current">
    /// The view on screen now, when the caller knows it; null remembers
    /// <see cref="ViewMode.CockpitForward"/> instead.
    /// </param>
    /// <returns>The view to request this frame, or null for none.</returns>
    public ViewMode? Update(float x, float y, ViewMode? current)
    {
        float ax = MathF.Abs(x);
        float ay = MathF.Abs(y);
        ViewMode? target = null;
        if (ax > SnapThreshold || ay > SnapThreshold)
        {
            target = ax >= ay
                ? (x > 0f ? ViewMode.CockpitRight : ViewMode.CockpitLeft)
                : (y < 0f ? ViewMode.CockpitUp : ViewMode.CockpitBack);   // −1 = forward = up
        }

        if (_snapped is null)
        {
            if (target is not { } begin)
            {
                return null;
            }

            _remembered = current ?? ViewMode.CockpitForward;
            _snapped = begin;
            return begin;
        }

        if (ax < ReleaseThreshold && ay < ReleaseThreshold)
        {
            _snapped = null;
            return _remembered;
        }

        if (target is { } next && next != _snapped)
        {
            _snapped = next;
            return next;
        }

        return null;
    }
}
