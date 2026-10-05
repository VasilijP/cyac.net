using CYAC.Port.Render;

namespace CYAC.Port.Host;

/// <summary>
/// What a frame's camera source (<see cref="FlightRasterizer.CameraSource"/>, the movie's camera track) is handed:
/// the frame's PRESENTED subjects, so a track aims at what is actually drawn.
/// </summary>
/// <param name="Player">The player's drawn pose (the float sample, or raw — <c>FlightRasterizer.PresentPlayer</c>).</param>
/// <param name="Target">The locked target <c>g_lockon_target [0x00BC]</c>'s pose, or null.</param>
/// <param name="Missile">The newest live projectile's pose, or null.</param>
/// <param name="Seconds">
/// The presented simulated seconds: the circling view's clock (<c>ViewCamera.Build</c>), carried through
/// the step only when the player is drawn ahead.
/// </param>
/// <param name="ObjectPose">Resolves a pool object reference to its presented pose (null when not live).</param>
public readonly record struct CameraSourceFrame(
    CameraSubject Player,
    CameraSubject? Target,
    CameraSubject? Missile,
    double Seconds,
    Func<ushort, CameraSubject?> ObjectPose);
