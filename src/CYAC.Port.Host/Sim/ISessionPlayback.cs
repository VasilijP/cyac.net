namespace CYAC.Port.Host.Sim;

/// <summary>
/// What drives a PLAYED-BACK session, whichever kind it is: a port session log (<see cref="SessionReplayer"/>) or an
/// emulator recording pinned step by step (<see cref="LeashedReplay"/>).  The movie loop, the headless replay and the
/// watched window only need this much of either.
/// </summary>
public interface ISessionPlayback
{
    /// <summary>How many steps the playback covers.</summary>
    uint StepCount { get; }

    /// <summary>
    /// Paced by an EXTERNAL output clock (the offline movie loop): <see cref="FlightSession.Advance"/> then runs no
    /// step and the host positions the session with <see cref="FlightSession.SeekReplay"/>.
    /// </summary>
    bool ExternalClock { get; set; }

    /// <summary>True once the last step has run.</summary>
    bool Finished { get; }

    /// <summary>True when the playback FAILED (a divergence, or a pin that could not be made).</summary>
    bool Failed { get; }

    /// <summary>A one-line verdict.</summary>
    string Verdict();
}
