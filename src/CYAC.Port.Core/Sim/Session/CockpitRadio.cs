using System.Text;
using CYAC.Port.Core.Model.Cockpit;
using CYAC.Port.Core.Sim.Combat;

namespace CYAC.Port.Core.Sim.Session;

/// <summary>
/// The cockpit RADIO: the original's single HUD message slot (<c>hud_message_append @image@0x0CBFC</c>, 70 bytes,
/// newest wins, six-unit expiry) fed by its text sources — the wingmen's
/// calls composed by the three <c>seg 0x31F4</c> text emitters, the AI script's <c>PRINT_STRING</c>, the player's own
/// damage messages and the fire notices.
/// </summary>
/// <remarks>
/// <para>
/// <b>Who talks.</b>  All three emitters open with <c>engagement_enemy_check @image@0x21F67</c>, which passes when
/// the subject's engagement block byte <c>+0x05</c> bit 6 EQUALS the player's (<c>xor / and 0x40 / cmp 1 / sbb / neg</c>
/// @<c>image@0x21F8E..0x21F9A</c>) and the subject's prototype <c>+0x0C</c> has neither of bits 0–1: the radio is
/// YOUR side's net.  A friendly you hit says "Stop shooting at me!", a friendly going down says "Tell ma goodbye…",
/// a friendly who spots the enemy reports "Jerry fighters at 3 o'clock hi".  Enemies are never heard.
/// </para>
/// <para>
/// <b>The cooldown</b> (<c>image@0x21F4F</c>): at most one composed call every two master-clock seconds
/// (<c>[0xB950] + 2 &gt; [0xF0C8]</c> refuses; a pass stamps <c>[0xB950]</c>).  The stamp lives here, not in the
/// register file a replay reproduces, so the composers move no simulation state.
/// </para>
/// <para>
/// <b>The dice</b> are the presentation stream <c>Fx.Indicators</c> — every <c>prng_rand8</c> of the three emitters
/// is mapped there — so the calls never touch the <c>Sim</c> stream a replay reproduces.
/// </para>
/// <para>
/// <b>Sources.</b>  <c>engagement_cockpit_radio_text_emit @image@0x22269</c> (the kill call, phrase tables
/// <c>[0x2906..0x29D2]</c> by prototype type <c>+0x2C</c> and era <c>[0x2A0E]</c>);
/// <c>engagement_cockpit_advisory_text_show @image@0x22161</c> (the hit call, tables <c>[0x28C2..0x28FA]</c>);
/// <c>engagement_intercept_briefing_format_and_show @image@0x220B9</c> (the sighting, nationality tables
/// <c>[0x2892..0x28A2]</c>, bombers/fighters, <c>oclock_bearing_format</c>);
/// <c>engagement_target_label_format @image@0x22041</c> (the <c>name 'callsign': "</c> prefix).  The player's
/// damage texts are HUD-table ids (<c>show_cockpit_text_string</c> with <c>0x453D:id</c>, the table at
/// <c>image@0x353D0</c>), as are <c>combat_event_notify</c>'s FUEL TANK ON FIRE (<c>0x69</c>) and ENGINE ON FIRE
/// (<c>0x5A</c>) behind its severity ratchet <c>[0xBD0A]</c>.
/// </para>
/// </remarks>
public sealed class CockpitRadio
{
    /// <summary>The cooldown, master-clock seconds (<c>inc ax / inc ax</c> @<c>image@0x21F52</c>).</summary>
    public const int CooldownSeconds = 2;

    private readonly CombatRegisters _registers;
    private readonly PoolArena _arena;
    private readonly ICombatStaticData _data;
    private readonly IReadOnlyDictionary<ushort, string> _prototypeNames;
    private readonly IReadOnlyDictionary<int, string> _dgroupStrings;
    private readonly Func<int, string?> _hudText;
    private readonly Func<int> _rand8;
    private readonly Func<int, int> _randBounded;
    private readonly InFlightStrings? _strings;
    private int _lastCallClock = -CooldownSeconds;
    private byte _severity;

    /// <summary>Creates the radio over a session's combat state.</summary>
    /// <param name="registers">The combat register file (the master clock, the player, the era).</param>
    /// <param name="arena">The pool arena (objects, engagement blocks, callsigns).</param>
    /// <param name="data">The constant DGROUP (prototypes, phrase tables).</param>
    /// <param name="prototypeNames">Prototype DGROUP offset → display name ("MiG-15").</param>
    /// <param name="dgroupStrings">DGROUP offset → literal, the extracted string catalogue.</param>
    /// <param name="hudText">HUD-table id → text (<see cref="HudMessageTable.Text"/>).</param>
    /// <param name="rand8"><c>prng_rand8</c> on the presentation stream (0..255).</param>
    /// <param name="randBounded"><c>prng_rand_bounded(n)</c> on the presentation stream (0..n−1).</param>
    /// <param name="strings">The in-flight strings, for the o'clock line; null disables the sighting call.</param>
    public CockpitRadio(
        CombatRegisters registers,
        PoolArena arena,
        ICombatStaticData data,
        IReadOnlyDictionary<ushort, string> prototypeNames,
        IReadOnlyDictionary<int, string> dgroupStrings,
        Func<int, string?> hudText,
        Func<int> rand8,
        Func<int, int> randBounded,
        InFlightStrings? strings)
    {
        _registers = registers ?? throw new ArgumentNullException(nameof(registers));
        _arena = arena ?? throw new ArgumentNullException(nameof(arena));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _prototypeNames = prototypeNames ?? throw new ArgumentNullException(nameof(prototypeNames));
        _dgroupStrings = dgroupStrings ?? throw new ArgumentNullException(nameof(dgroupStrings));
        _hudText = hudText ?? throw new ArgumentNullException(nameof(hudText));
        _rand8 = rand8 ?? throw new ArgumentNullException(nameof(rand8));
        _randBounded = randBounded ?? throw new ArgumentNullException(nameof(randBounded));
        _strings = strings;
    }

    /// <summary>The message in the slot, or null.</summary>
    public string? Message { get; private set; }

    /// <summary>When <see cref="Message"/> leaves the slot, on <c>g_frame_time_accum [0xF0D2]</c>.</summary>
    public uint Expiry { get; private set; }

    /// <summary>How many messages were posted.</summary>
    public int Posted { get; private set; }

    /// <summary>Every message posted, in order (for the replay events and the tests).</summary>
    public List<(long Step, string Text)> Log { get; } = [];

    /// <summary>The session step, stamped on <see cref="Log"/> entries; the host advances it.</summary>
    public long Step { get; set; }

    /// <summary>The message still up at <paramref name="accumulator"/>, or null.</summary>
    /// <param name="accumulator">The current <c>g_frame_time_accum [0xF0D2]</c>.</param>
    public string? MessageAt(uint accumulator) =>
        Message is { } text && unchecked((int)(accumulator - Expiry)) < 0 ? text : null;

    /// <summary>Puts <paramref name="text"/> in the slot with the appender's six-unit expiry (<c>image@0x0CC64</c>).</summary>
    /// <param name="text">The message.</param>
    public void Post(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > HudMessageTable.MaxMessageBytes - 1)
        {
            text = text[..(HudMessageTable.MaxMessageBytes - 1)];   // the 70-byte slot, image@0x0CC3F
        }

        Message = text;
        Expiry = unchecked(FrameTime + (uint)HudMessageTable.MessageTicks);
        Posted++;
        Log.Add((Step, text));
    }

    /// <summary>A HUD-table message by id (the player's damage texts, <c>show_cockpit_text_string(0x453D:id)</c>).</summary>
    /// <param name="messageId">The id — the string's offset from <c>image@0x353D0</c>.</param>
    public void PostHudMessage(int messageId)
    {
        if (_hudText(messageId) is { } text)
        {
            Post(text);
        }
    }

    /// <summary>
    /// <c>combat_event_notify @image@0x0FFCA</c>'s text half: the severity ratchet <c>[0xBD0A]</c> (a code below the
    /// level in force is dropped unless it is the reset 0), then FUEL TANK ON FIRE for 1 and ENGINE ON FIRE for 2.
    /// </summary>
    /// <param name="code">The event code.</param>
    public void CombatEvent(byte code)
    {
        if (code != 0 && code < _severity)                              // image@0x0FFD5..0x0FFDC
        {
            return;
        }

        _severity = code;                                                 // image@0x0FFF4
        switch (code)
        {
            case 1:
                PostHudMessage(0x69);                                     // image@0x0FFFF "FUEL TANK ON FIRE"
                break;
            case 2:
                PostHudMessage(0x5A);                                     // image@0x10007 "ENGINE ON FIRE"
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// <c>engagement_cockpit_radio_text_emit @image@0x22269</c> — a friendly's last words when <paramref name="victimRef"/>
    /// is shot down.
    /// </summary>
    /// <param name="victimRef">The victim's pool object.</param>
    public void KillCall(ushort victimRef)
    {
        if (_rand8() < 0x32)                                              // image@0x22271 — ~80 % say nothing
        {
            return;
        }

        if (!SameSide(victimRef) || !Cooldown())                          // image@0x2227E / 0x22285
        {
            return;
        }

        ushort prototype = PrototypeOf(victimRef);
        byte type = _data.Byte(prototype + 0x2C);                         // image@0x222A4
        bool bomber = (_data.Byte(prototype + 0x0C) & 0x80) != 0;         // image@0x222B9
        byte era = _registers.Byte(CombatColdStart.EraSelector);
        int phrase = 0;
        if (_rand8() < 0x6E)                                              // image@0x222AA
        {
            if (bomber)
            {
                if (type == 0)
                {
                    phrase = era == 2 && _rand8() < 0x14                  // image@0x222C5 / 0x222CC
                        ? 0x2906                                          // the Vietnam-era bomber's line
                        : Table(0x2922, _randBounded(4));                 // image@0x222DF..0x222E8
                }
            }
            else if (type == 0)
            {
                if (era == 0 && _rand8() < 0x1E)                          // image@0x222F5 / 0x222FC
                {
                    phrase = _randBounded(2) != 0 ? 0x292A : 0x2950;      // image@0x22309..0x22317
                }

                if (_rand8() < 0x32)                                      // image@0x2231A
                {
                    phrase = _randBounded(2) != 0 ? 0x2964 : 0x297E;      // image@0x22327..0x22335
                }
            }
            else if (type == 3)
            {
                if (_rand8() < 0x1E)                                      // image@0x22340
                {
                    phrase = 0x2996;                                      // the Vietnamese fighter's line
                }
            }
            else if (type == 1)
            {
                if (_rand8() < 0x1E)                                      // image@0x22355
                {
                    phrase = Table(0x29B6, _randBounded(4));              // image@0x22362..0x2236B
                }
            }
        }

        if (phrase == 0)                                                  // image@0x22376
        {
            phrase = bomber ? 0x29BE : Table(0x29D2, _randBounded(4));    // image@0x2237C / 0x22385..0x2238E
        }

        Post(Label(victimRef) + Literal(phrase) + Literal(0x29E0));       // image@0x22396..0x223A8
    }

    /// <summary>
    /// <c>engagement_cockpit_advisory_text_show @image@0x22161</c> — a friendly's call when
    /// <paramref name="victimRef"/> is hit; the "player is the shooter" table when <paramref name="ownerRef"/> is the
    /// player's own object (<c>cmp [0xC0],ax</c> @<c>image@0x221A5</c>).
    /// </summary>
    /// <param name="ownerRef">The shot's owner (the spawn record's <c>+0x06</c>).</param>
    /// <param name="victimRef">The victim's pool object.</param>
    public void HitCall(ushort ownerRef, ushort victimRef)
    {
        if (_rand8() < 0x32)                                              // image@0x22169
        {
            return;
        }

        if (!SameSide(victimRef) || !Cooldown())                          // image@0x22176 / 0x2217D
        {
            return;
        }

        string label = Label(victimRef);                                  // image@0x2218F
        ushort prototype = PrototypeOf(victimRef);
        byte type = _data.Byte(prototype + 0x2C);                         // image@0x2219C
        bool bomber = (_data.Byte(prototype + 0x0C) & 0x80) != 0;         // image@0x221D4
        int phrase = 0;
        if (ownerRef == _registers.PlayerObjectRef && _rand8() < 0x80)     // image@0x221A5 / 0x221B0
        {
            phrase = Table(0x28C2, _randBounded(3));                      // image@0x221B8..0x221C1 — 0..2 of the four
        }
        else if (_rand8() < 0x64)                                         // image@0x221C8
        {
            if (bomber)
            {
                if (type == 0 && _rand8() < 0x64)                         // image@0x221DA / 0x221E0
                {
                    phrase = Table(0x28C8, _rand8() & 7);                 // image@0x221EA..0x221F6
                }
                else
                {
                    phrase = Table(0x28D8, _rand8() & 3);                 // image@0x221FC..0x22208
                }
            }
            else if (type == 0)
            {
                phrase = Table(0x28E0, _rand8() & 3);                     // image@0x22214..0x22220
            }
        }

        if (phrase == 0)                                                  // image@0x2222B
        {
            phrase = bomber ? 0x28E8 : (_rand8() & 1) != 0 ? 0x28F2 : 0x28FA;   // image@0x22231..0x22244
        }

        Post(label + Literal(phrase) + Literal(0x29E0));                  // image@0x2224C..0x2225E
    }

    /// <summary>
    /// <c>engagement_intercept_briefing_format_and_show @image@0x220B9</c> — a friendly (<paramref name="observerRef"/>,
    /// the node's own object <c>[0xED56]</c>) reports its acquisition target (<paramref name="subjectRef"/>,
    /// <c>[0xED6F]</c>): <c>F-86E 'Lead': "Yankee fighters at 3 o'clock hi"</c>.
    /// </summary>
    /// <param name="observerRef">The reporting aircraft's pool object.</param>
    /// <param name="subjectRef">The sighted aircraft's pool object.</param>
    public void Sighting(ushort observerRef, ushort subjectRef)
    {
        if (_strings is null || subjectRef == 0 || !_arena.Covers(subjectRef, 0x18))
        {
            return;
        }

        if (!SameSide(observerRef) || !Cooldown())                        // image@0x220C4 / 0x220CB
        {
            return;
        }

        StringBuilder text = new StringBuilder(Label(observerRef));        // image@0x220DD
        text.Append(Nationality(observerRef, subjectRef));                 // image@0x220F5
        ushort subjectPrototype = PrototypeOf(subjectRef);
        text.Append(Literal((_data.Byte(subjectPrototype + 0x0C) & 0x80) != 0 ? 0x28A6 : 0x28B4));   // image@0x22102..0x22115
        CombatObjectView observer = new CombatObjectView(_arena, observerRef);
        CombatObjectView subject = new CombatObjectView(_arena, subjectRef);
        text.Append(
            ClockBearing.FormatLower(_strings, observer.Position, observer.Heading, subject.Position));   // image@0x2212C / 0x22136
        text.Append(Literal(0x29E0));                                     // image@0x2214F
        Post(text.ToString());                                            // image@0x22157
    }

    /// <summary>
    /// <c>near @image@0x21F9E</c> — the enemy's nationality as the observer's side names it: "Enemy" one time in
    /// thirteen; else by the two prototypes' type bytes — an American (0) reporting Germans (1) says "Jerry", Vietnamese
    /// (3) "NVAF"/"VC"; a Korean or Vietnamese (2, 3) reporting Americans (0) says "Yankee"/"Imperialist"; any other
    /// pairing, or a roll of 100 or more, the plain nationality of the subject (<c>[0x2892]</c>).
    /// </summary>
    private string Nationality(ushort observerRef, ushort subjectRef)
    {
        if (_rand8() < 0x14)                                              // image@0x21FA8..0x21FB0
        {
            return Literal(0x288C);                                       // the generic word
        }

        byte observerType = _data.Byte(PrototypeOf(observerRef) + 0x2C);  // image@0x21FC2 — [bp-1]
        byte subjectType = _data.Byte(PrototypeOf(subjectRef) + 0x2C);    // image@0x21FD2 — [bp-2]
        if (_rand8() < 0x64)                                              // image@0x21FD8
        {
            int table = 0;
            if (observerType == 0)                                        // image@0x21FE4
            {
                table = subjectType == 1 ? 0x289A : subjectType == 3 ? 0x289E : 0;   // image@0x21FEA..0x21FFB
            }

            if ((observerType == 2 || observerType == 3) && subjectType == 0)   // image@0x21FFE..0x2200E
            {
                table = 0x28A2;
            }

            if (table != 0)                                               // image@0x22013
            {
                return Literal(Table(table, _rand8() & 1));               // image@0x22017..0x22023
            }
        }

        return Literal(Table(0x2892, subjectType));                       // image@0x22027..0x2202E
    }

    /// <summary>
    /// <c>engagement_target_label_format @image@0x22041</c>: the prototype's name, then <c> 'callsign'</c> when the
    /// engagement block's <c>+0x1E</c> names one (a far string in the pool segment), then <c>: "</c>.
    /// </summary>
    private string Label(ushort objectRef)
    {
        ushort prototype = PrototypeOf(objectRef);
        StringBuilder text = new StringBuilder(
            _prototypeNames.TryGetValue(prototype, out string? name) ? name : "?");   // image@0x22054 — proto[+4]
        CombatObjectView view = new CombatObjectView(_arena, objectRef);
        if (view.CarriesEngagement)
        {
            ushort callsign = _arena.Word((ushort)(view.EngagementBlockRef + 0x1E));   // image@0x22070
            if (callsign != 0 && _arena.Covers(callsign, 1))
            {
                text.Append(" '").Append(ArenaString(callsign)).Append(Literal(0x29DA));   // image@0x22078..0x22093
            }
        }

        return text.Append(Literal(0x29DC)).ToString();                   // image@0x2209F — ": \""
    }

    /// <summary>
    /// <c>engagement_enemy_check @image@0x21F67</c>: not a ground/static prototype (bits 0–1 of <c>+0x0C</c>), and on
    /// the PLAYER's side — block byte <c>+0x05</c> bit 6 equal to the player's block's.
    /// </summary>
    private bool SameSide(ushort objectRef)
    {
        if (objectRef == 0 || !_arena.Covers(objectRef, 0x18))
        {
            return false;
        }

        ushort prototype = PrototypeOf(objectRef);
        if (prototype == 0 || (_data.Byte(prototype + 0x0C) & 0x03) != 0)   // image@0x21F71
        {
            return false;
        }

        CombatObjectView view = new CombatObjectView(_arena, objectRef);
        if (!view.CarriesEngagement)
        {
            return false;
        }

        ushort playerBlock = _registers.Word(0xEF1E);                     // image@0x21F8A — les bx,[0xEF1E]
        if (playerBlock == 0 || !_arena.Covers(playerBlock, 6))
        {
            return false;
        }

        byte side = _arena.Byte((ushort)(view.EngagementBlockRef + 0x05));   // image@0x21F86
        byte player = _arena.Byte((ushort)(playerBlock + 0x05));          // image@0x21F8E
        return ((side ^ player) & 0x40) == 0;                              // image@0x21F92..0x21F9A
    }

    /// <summary><c>image@0x21F4F</c> — at most one call every <see cref="CooldownSeconds"/>.</summary>
    private bool Cooldown()
    {
        int clock = _registers.Word(0xF0C8);
        if (_lastCallClock + CooldownSeconds > clock)                     // image@0x21F54 ja
        {
            return false;
        }

        _lastCallClock = clock;                                           // image@0x21F5D
        return true;
    }

    private ushort PrototypeOf(ushort objectRef)
    {
        CombatObjectView view = new CombatObjectView(_arena, objectRef);
        return view.CarriesEngagement ? view.EngagementPrototypeRef : (ushort)0;
    }

    private int Table(int table, int index) => _data.Word(table + (index * 2));

    private string Literal(int dgroup) => dgroup switch
    {
        // The two one-character literals fall below the string catalogue's two-byte minimum, so they are the
        // port's own: the callsign's closing quote [0x29DA] (image@0x2208E) and the line's closing quote [0x29E0]
        // (image@0x220AC).
        0x29DA => "'",
        0x29E0 => "\"",
        _ => _dgroupStrings.TryGetValue(dgroup, out string? text) ? text : string.Empty,
    };

    private string ArenaString(ushort at)
    {
        StringBuilder text = new StringBuilder();
        for (ushort cursor = at; _arena.Covers(cursor, 1) && text.Length < HudMessageTable.MaxMessageBytes; cursor++)
        {
            byte value = _arena.Byte(cursor);
            if (value == 0)
            {
                break;
            }

            text.Append((char)value);
        }

        return text.ToString();
    }

    private uint FrameTime => _registers.Word(0xF0D2) | ((uint)_registers.Word(0xF0D4) << 16);
}
