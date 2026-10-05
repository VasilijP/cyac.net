using CYAC.Port.Core.Sim.Flight;

namespace CYAC.Port.Host.Sim;

/// <summary>
/// The host's <see cref="IKernelWorld"/> — where the flight kernel's three outward notifications go.
/// </summary>
/// <remarks>
/// <para>
/// <c>hud_warning_post</c> and <c>flight_advisor_dispatch</c> are counted and their message ids kept,
/// so the readout can show that the kernel IS talking.
/// </para>
/// <para>
/// <see cref="IsWithinLandingZone"/> is the one INPUT of the three.  The cold start loads the theater,
/// and its type-2 / type-6 sites ARE that table, so <see cref="Zones"/> answers the query through
/// <see cref="LandingZoneTable"/> (a constant false would make every ground contact fatal, even on an
/// airstrip).  <see cref="LandingZoneAnswer"/> overrides it, which is how the trace replay feeds the
/// genuine machine's own verdict.
/// </para>
/// </remarks>
public sealed class HostWorld : IKernelWorld
{
    /// <summary>How many HUD warnings the kernel posted.</summary>
    public long HudPosts { get; private set; }

    /// <summary>How many flight-advisor dispatches the kernel made.</summary>
    public long Advisories { get; private set; }

    /// <summary>How many times the landing-zone seam was consulted.</summary>
    public long LandingZoneQueries { get; private set; }

    /// <summary>The most recent HUD message id, or -1.</summary>
    public int LastHudMessageId { get; private set; } = -1;

    /// <summary>The most recent advisory class, or -1.</summary>
    public int LastAdvisoryClass { get; private set; } = -1;

    /// <summary>
    /// Where the flight kernel's advisories go.
    /// </summary>
    /// <remarks>
    /// <c>image@0x2B44C</c> is an <c>lcall</c> to <c>ai_advisor_repeated_dispatch @image@0x0F35B</c>,
    /// not to the message dispatcher itself, so the three classes the control-integration stage
    /// raises (15 from the pull-up arm, 16 the overspeed advisory and 17 the low-speed advisory, the
    /// kernel's <c>PullUp</c>/<c>Overspeed</c>/<c>LowSpeedAdvisoryClass</c>) come through the
    /// RATE-LIMITED door.  Presentation-only: the queue never writes back, so the recorded replays
    /// do not see it.  Null in every headless run that does not draw.
    /// </remarks>
    public AdvisorDispatch? Advisor { get; set; }

    /// <summary>
    /// Forces <see cref="IsWithinLandingZone"/>'s answer, overriding <see cref="Zones"/>.  The trace
    /// replay sets it per frame from the genuine machine's own S7 record.
    /// </summary>
    public bool? LandingZoneAnswer { get; set; }

    /// <summary>The theater's landing-zone table, or null when the host did not load one.</summary>
    public LandingZoneTable? Zones { get; set; }

    /// <summary>Where the query reads the player from — set once by the session.</summary>
    public FlightKernelState? State { get; set; }

    /// <inheritdoc/>
    public void PostHudWarning(int messageId, int messageTable)
    {
        HudPosts++;
        LastHudMessageId = messageId;
    }

    /// <inheritdoc/>
    public void DispatchFlightAdvisor(byte advisoryClass)
    {
        Advisories++;
        LastAdvisoryClass = advisoryClass;
        Advisor?.Raise(advisoryClass, AdvisorDispatchKind.RateLimited);   // image@0x2B44C
    }

    /// <inheritdoc/>
    public bool IsWithinLandingZone()
    {
        LandingZoneQueries++;
        if (LandingZoneAnswer is bool forced)
        {
            return forced;
        }

        return Zones is not null
            && State is not null
            && Zones.Contains(State.Player.X, State.Player.Z);
    }
}
