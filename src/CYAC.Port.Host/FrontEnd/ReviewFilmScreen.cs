using System.Globalization;
using CYAC.Port.Core.Data;
using CYAC.Port.Core.Model.Mission;
using CYAC.Port.Host.Movie;
using CYAC.Port.Host.Sim;
using CYAC.Port.Render.Cockpit;

namespace CYAC.Port.Host.FrontEnd;

/// <summary>
/// REVIEW FILM: the main menu's fifth activity (<c>strings.json</c> 55, activity-dispatch entry 4 at
/// <c>image@0x00A60</c> → <c>ui_film_review_screen @image@0x32868</c>), as the port's RECORDINGS SCREEN.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the original offers</b>: a <c>*.F</c> file picker first (<c>ui_load_file_dialog @image@0x2630F</c>, a
/// LOAD FILE box), then the <c>film.pic</c> player — a bitmap VCR panel whose 20 widgets
/// (<c>[0x49D8]</c>) are play / two speed states / rewind-to-start / −0x500 / −0xC / +0xC / +0x500 / to-end (ids
/// 0–9), zoom in and out, NEXT TARGET, LOAD, SAVE and EXIT (ids 10–15), with F-keys for the eighteen view modes, the
/// arrows for the free camera and P / H for the Box View.  Only ONE film at a time, one file dialog, no list, no
/// delete; and the film is the last few minutes of the ring buffer, not the sortie.
/// </para>
/// <para>
/// <b>What the port keeps, improves and drops</b>: the recordings are the flight recorder's WHOLE sorties,
/// replayed exactly, so the screen is a LIST of <c>&lt;home&gt;/recordings/*.cyaclog</c>, newest first, with date,
/// mission, aeroplane, length and kills (the original's LOAD dialog, improved), and four buttons in the front
/// end's widget style: <b>Watch</b> (the film in the window, every view key and the recorded cameras — the original's
/// player; its transport buttons are not ported, the watch plays at real time and ESC leaves), <b>Render…</b> (the
/// movie renderer on a worker — cameras, span, size, profile; far beyond the original's SAVE), <b>Events</b> (the
/// sortie's event timeline; <i>Render ±5 s</i> on an event — the port's NEXT TARGET, in time rather than space) and <b>Delete</b>
/// (behind a confirmation; the original has none).  Dropped: the bitmap panel, the transport (seek, step, speed), and
/// SAVE (every sortie is already saved).
/// </para>
/// <para>
/// <b>Window-free.</b>  The model is <see cref="ReplayBrowser"/>; this class maps keys and clicks onto it and draws
/// it on the <c>smallv</c> backdrop DEBRIEFING and MISSION DESCRIPTION use, with the same bevelled buttons, fonts and
/// stipple.  The only thing it hands the shell is <see cref="FrontEndCommand.WatchRecording"/>; everything else is
/// done in place.
/// </para>
/// </remarks>
public sealed class ReviewFilmScreen : FrontEndScreen
{
    /// <summary>The backdrop (Yeager beside the big panel), shared with DEBRIEFING.</summary>
    public const string BackdropDocument = "images/smallv.json";

    /// <summary>The column the title is centred on (DEBRIEFING's MISSION STATS title, <c>image@0x25E76</c>).</summary>
    public const int TitleCentre = 130;

    /// <summary>The title's pen row.</summary>
    public const int TitleY = 36;

    /// <summary>The column headers' row (4x6).</summary>
    public const int HeaderY = 50;

    /// <summary>The first list row's pen row.</summary>
    public const int FirstRowY = 58;

    /// <summary>Rows between list pens (the prop font is 8 high; DESCRIPTION's body steps 9).</summary>
    public const int RowStep = 9;

    /// <summary>How many list rows the panel shows.</summary>
    public const int VisibleRows = 10;

    /// <summary>The status line's pen row (4x6), under the list.</summary>
    public const int StatusY = 151;

    /// <summary>The list's left and right columns.</summary>
    public const int LeftX = 14;

    /// <summary>The list's right edge (the right-aligned columns end here).</summary>
    public const int RightX = 246;

    /// <summary>The band a highlighted row is drawn on.</summary>
    public static readonly (int X, int Width) Band = (11, 238);

    /// <summary>The handle of the first visible row (buttons are 0..n−1).</summary>
    public const int FirstRowHandle = 100;

    // The columns of the recordings list.
    private const int WhenX = LeftX;
    private const int MissionX = 64;
    private const int MissionWidth = 96;
    private const int PlaneX = 164;
    private const int LengthRight = 224;

    // Inks: the DESCRIPTION body's teal on the panel; a highlighted row is MISSION SELECTION's selected box.
    private const int RowInk = MissionDescriptionScreen.BodyInk;
    private const int RowEmboss = MissionDescriptionScreen.BodyEmboss;
    private const int BandIndex = FrontEndPainter.SunkenFillIndex;
    private const int BandInk = FrontEndPainter.ListFocusInkIndex;
    private const int BandEmboss = FrontEndPainter.ListFocusEmbossIndex;
    private const int BarTrackIndex = 26;
    private const int BarFillIndex = 179;

    // The button bar, DEBRIEFING's row (y 170, 15 high, x 10..250).
    private const int BarY = 170;
    private const int BarHeight = 15;

    private readonly IndexedImage _backdrop;
    private readonly ReplayBrowser _browser;
    private readonly MissionCatalog _catalog;
    private readonly string _title;
    private ReplayBrowserPage _built = (ReplayBrowserPage)(-1);
    private int _top;

    /// <summary>Builds the screen over the front end's browser (its folder is read now).</summary>
    /// <param name="tree">The data tree (backdrop, mission titles).</param>
    /// <param name="strings">The label catalogue (the title is the menu row's own words).</param>
    /// <param name="browser">The recordings browser the front end keeps.</param>
    public ReviewFilmScreen(DataTree tree, FrontEndStrings strings, ReplayBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(browser);
        _backdrop = tree.ImagePixels(BackdropDocument);
        _catalog = tree.Scenarios;
        _browser = browser;
        _title = strings[FrontEndStrings.ReviewFilm].ToUpperInvariant();
        _browser.Refresh();
        Rebuild();
    }

    /// <inheritdoc/>
    public override string Name => "REVIEW FILM";

    /// <summary>The model.</summary>
    public ReplayBrowser Browser => _browser;

    /// <summary>The recording Watch opens (what <see cref="FrontEnd.PendingWatch"/> takes), or null.</summary>
    public string? WatchPath => _browser.WatchPath;

    /// <summary>The first visible list (or events) line.</summary>
    public int ScrollTop => _top;

    /// <summary>The words a recording's row shows: when, mission, aeroplane, length, kills.</summary>
    /// <param name="entry">The recording.</param>
    public (string When, string Mission, string Plane, string Length, string Kills) RowOf(ReplayEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.Readable)
        {
            return (entry.Recorded.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), "(unreadable)", string.Empty, string.Empty, string.Empty);
        }

        string mission = entry.Kind switch
        {
            "custom" => "Custom mission",
            "test-flight" => "Test flight",
            _ => entry.Mission is { } asset && _catalog.ByModuleAsset(asset) is { } known ? known.Title : entry.Mission ?? "mission",
        };
        return (
            entry.Recorded.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
            mission,
            (entry.Aircraft ?? string.Empty).ToUpperInvariant(),
            ReplayEntry.Clock(entry.Seconds),
            entry.Kills is { } kills ? kills.ToString(CultureInfo.InvariantCulture) : "?");
    }

    /// <summary>The lines the screen shows when the folder has no recording.</summary>
    public IReadOnlyList<string> EmptyHint =>
    [
        "No recordings yet.",
        string.Empty,
        "Every sortie you fly is recorded, whole, to",
        Settings.AtomicJson.Short(_browser.Services.RecordingsDirectory),
        "(Port Settings > Flight > Record sorties; on by default).",
        "Fly one, and it is here to watch, render or delete.",
    ];

    /// <summary>The status line under the list, as the current page shows it.</summary>
    public string StatusLine => _browser.Page switch
    {
        ReplayBrowserPage.Render => "-> " + Settings.AtomicJson.Short(_browser.BuildPlan().ResultPath),
        ReplayBrowserPage.Events => _browser.FoldedHits is { } hits
            ? string.Create(CultureInfo.InvariantCulture, $"{hits} hit(s) on you not listed.  Render +/-5 s films the highlighted event.")
            : "Replaying the sortie to find its events...",
        ReplayBrowserPage.ConfirmDelete => string.Empty,
        _ => _browser.Job is { } job
            ? "Render: " + job.Status
            : _browser.Notice ?? (_browser.Entries.Count == 0 ? string.Empty : Settings.AtomicJson.Short(_browser.Services.RecordingsDirectory)),
    };

    /// <inheritdoc/>
    public override FrontEndCommand Press(FrontEndKey key)
    {
        Sync();
        FrontEndCommand command = PressOnPage(key);
        Sync();
        return command;
    }

    private FrontEndCommand PressOnPage(FrontEndKey key)
    {
        switch (_browser.Page, key)
        {
            case (_, FrontEndKey.Select):
                return Run(Activate(Focus));
            case (_, FrontEndKey.Back):
                return _browser.Back() ? Changed() : Run(FrontEndCommand.Ok);
            case (ReplayBrowserPage.List, FrontEndKey.Up):
                _browser.Move(-1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.List, FrontEndKey.Down):
                _browser.Move(+1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.List, FrontEndKey.PageUp):
                _browser.Move(-VisibleRows);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.List, FrontEndKey.PageDown):
                _browser.Move(+VisibleRows);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.List, FrontEndKey.Home):
                _browser.Select(0);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.List, FrontEndKey.End):
                _browser.Select(_browser.Entries.Count - 1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.Up):
                _browser.MoveRenderRow(-1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.Down):
                _browser.MoveRenderRow(+1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.Left):
                _browser.Change(-1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.Right):
                _browser.Change(+1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.PageUp):
                _browser.Change(-1, 10.0);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.PageDown):
                _browser.Change(+1, 10.0);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.Up):
                _browser.MoveEvent(-1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.Down):
                _browser.MoveEvent(+1);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.PageUp):
                _browser.MoveEvent(-VisibleRows);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.PageDown):
                _browser.MoveEvent(+VisibleRows);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.Home):
                _browser.SelectEvent(0);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Events, FrontEndKey.End):
                _browser.SelectEvent(int.MaxValue);
                return FrontEndCommand.None;
            case (ReplayBrowserPage.Render, FrontEndKey.Next or FrontEndKey.Previous):
            case (not ReplayBrowserPage.Render, FrontEndKey.Next or FrontEndKey.Previous or FrontEndKey.Left or FrontEndKey.Right):
                // The ring (Tab, and the arrows where they do not move a list): the base's step.
                return base.Press(key);
            default:
                return FrontEndCommand.None;
        }
    }

    /// <inheritdoc/>
    public override FrontEndCommand Type(char letter)
    {
        Sync();
        FrontEndCommand command = Run(base.Type(letter));
        Sync();
        return command;
    }

    /// <inheritdoc/>
    public override int HitTest(int x, int y)
    {
        Sync();
        int button = base.HitTest(x, y);
        if (button != NoWidget)
        {
            return button;
        }

        int count = _browser.Page switch
        {
            ReplayBrowserPage.List => _browser.Entries.Count,
            ReplayBrowserPage.Render => ReplayBrowser.RenderRows.Count,
            ReplayBrowserPage.Events => _browser.EventLines.Count,
            _ => 0,
        };
        int first = _browser.Page == ReplayBrowserPage.Render ? 0 : _top;
        int step = _browser.Page == ReplayBrowserPage.Render ? RenderRowStep : RowStep;
        int top = _browser.Page == ReplayBrowserPage.Render ? RenderFirstRowY : FirstRowY;
        for (int i = 0; i < VisibleRows && first + i < count; i++)
        {
            int rowY = top + (i * step) - 1;
            if (x >= Band.X && x < Band.X + Band.Width && y >= rowY && y < rowY + step)
            {
                return FirstRowHandle + i;
            }
        }

        return NoWidget;
    }

    /// <inheritdoc/>
    public override void Hover(int handle)
    {
        if (handle < FirstRowHandle)
        {
            base.Hover(handle);
        }

        // A row is highlighted by a CLICK, not by the pointer passing over it: the list is also the keyboard's, and a
        // pointer resting on the panel must not fight the arrows.
    }

    /// <inheritdoc/>
    public override FrontEndCommand Click(int handle)
    {
        Sync();
        if (handle < FirstRowHandle)
        {
            if (!base.Accepts(handle))
            {
                return FrontEndCommand.None;
            }

            FocusOn(handle);
            return Run(Activate(handle));
        }

        int row = handle - FirstRowHandle;
        switch (_browser.Page)
        {
            case ReplayBrowserPage.List:
                _browser.Select(_top + row);
                break;
            case ReplayBrowserPage.Render:
                if (_browser.RenderRow == row)
                {
                    _browser.Change(+1);                                    // a click on the highlighted row steps it
                }

                _browser.SelectRenderRow(row);
                break;
            case ReplayBrowserPage.Events:
                _browser.SelectEvent(_top + row);
                break;
            default:
                break;
        }

        Sync();
        return FrontEndCommand.None;
    }

    /// <inheritdoc/>
    public override bool Accepts(int handle) => handle >= FirstRowHandle || base.Accepts(handle);

    /// <inheritdoc/>
    public override string LabelOf(int handle) =>
        handle >= FirstRowHandle ? string.Create(CultureInfo.InvariantCulture, $"row {handle - FirstRowHandle + 1}") : base.LabelOf(handle);

    /// <inheritdoc/>
    public override void Render(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        Sync();
        FrontEndPainter.Backdrop(surface, _backdrop);

        string title = _browser.Page switch
        {
            ReplayBrowserPage.Render => "RENDER A MOVIE",
            ReplayBrowserPage.Rendering => "RENDERING",
            ReplayBrowserPage.Events => "EVENTS",
            ReplayBrowserPage.ConfirmDelete => "DELETE RECORDING",
            _ => _title,
        };
        int titleX = TitleCentre - (FrontEndPainter.Measure(fonts.Bold, title) / 2);
        FrontEndPainter.Rule(surface, fonts.Bold, title, titleX, TitleY, FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);

        switch (_browser.Page)
        {
            case ReplayBrowserPage.List:
                RenderList(surface, fonts);
                break;
            case ReplayBrowserPage.Render:
                RenderChoices(surface, fonts);
                break;
            case ReplayBrowserPage.Rendering:
                RenderProgress(surface, fonts);
                break;
            case ReplayBrowserPage.Events:
                RenderEvents(surface, fonts);
                break;
            default:
                RenderConfirm(surface, fonts);
                break;
        }

        string status = Clip(fonts.Small, StatusLine, RightX - LeftX);
        FrontEndPainter.Text(surface, fonts.Small, status, LeftX, StatusY, FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);

        for (int i = 0; i < Buttons.Count; i++)
        {
            Buttons[i].Render(surface, fonts.Bold, i == Focus);
        }
    }

    // ── pages ───────────────────────────────────────────────────────────────────────────────────────────────────

    private const int RenderFirstRowY = 60;
    private const int RenderRowStep = 9;

    private void RenderList(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        IReadOnlyList<ReplayEntry> entries = _browser.Entries;
        if (entries.Count == 0)
        {
            IReadOnlyList<string> hint = EmptyHint;
            for (int i = 0; i < hint.Count; i++)
            {
                string line = Clip(fonts.Prop, hint[i], RightX - LeftX);
                FrontEndPainter.Text(surface, fonts.Prop, line, TitleCentre - (FrontEndPainter.Measure(fonts.Prop, line) / 2), FirstRowY + (i * RowStep), RowInk, RowEmboss);
            }

            return;
        }

        string count = string.Create(CultureInfo.InvariantCulture, $"{_browser.Selected + 1} of {entries.Count}");
        FrontEndPainter.Text(surface, fonts.Small, count, RightX - FrontEndPainter.Measure(fonts.Small, count), TitleY + 2, FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);
        Header(surface, fonts.Small, "WHEN", WhenX, left: true);
        Header(surface, fonts.Small, "MISSION", MissionX, left: true);
        Header(surface, fonts.Small, "PLANE", PlaneX, left: true);
        Header(surface, fonts.Small, "TIME", LengthRight, left: false);
        Header(surface, fonts.Small, "KILLS", RightX, left: false);

        _top = Scroll(_browser.Selected, _top, entries.Count);
        for (int i = 0; i < VisibleRows && _top + i < entries.Count; i++)
        {
            int index = _top + i;
            int y = FirstRowY + (i * RowStep);
            bool on = index == _browser.Selected;
            (int ink, int emboss) = on ? (BandInk, BandEmboss) : (RowInk, RowEmboss);
            if (on)
            {
                surface.Fill(Band.X, y - 1, Band.Width, RowStep, BandIndex);
            }

            (string when, string mission, string plane, string length, string kills) = RowOf(entries[index]);
            FrontEndPainter.Text(surface, fonts.Prop, when, WhenX, y, ink, emboss);
            FrontEndPainter.Text(surface, fonts.Prop, Clip(fonts.Prop, mission, MissionWidth), MissionX, y, ink, emboss);
            FrontEndPainter.Text(surface, fonts.Prop, Clip(fonts.Prop, plane, LengthRight - PlaneX - 22), PlaneX, y, ink, emboss);
            FrontEndPainter.Text(surface, fonts.Prop, length, LengthRight - FrontEndPainter.Measure(fonts.Prop, length), y, ink, emboss);
            FrontEndPainter.Text(surface, fonts.Prop, kills, RightX - FrontEndPainter.Measure(fonts.Prop, kills), y, ink, emboss);
        }
    }

    private void RenderChoices(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        Subtitle(surface, fonts);
        IReadOnlyList<string> values = _browser.RenderValues;
        for (int i = 0; i < ReplayBrowser.RenderRows.Count; i++)
        {
            int y = RenderFirstRowY + (i * RenderRowStep);
            bool on = i == _browser.RenderRow;
            (int ink, int emboss) = on ? (BandInk, BandEmboss) : (RowInk, RowEmboss);
            if (on)
            {
                surface.Fill(Band.X, y - 1, Band.Width, RenderRowStep, BandIndex);
            }

            FrontEndPainter.Text(surface, fonts.Prop, ReplayBrowser.RenderRows[i], LeftX, y, ink, emboss);
            string value = on ? $"< {values[i]} >" : values[i];
            FrontEndPainter.Text(surface, fonts.Prop, value, RightX - FrontEndPainter.Measure(fonts.Prop, value), y, ink, emboss);
        }
    }

    private void RenderProgress(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        Subtitle(surface, fonts);
        ReplayRenderJob? job = _browser.Job;
        string status = job?.Status ?? string.Empty;
        FrontEndPainter.Text(surface, fonts.Prop, Clip(fonts.Prop, status, RightX - LeftX), LeftX, 80, RowInk, RowEmboss);

        // The progress bar: a sunken track the width of the list, filled by the frames written.
        (long done, long total) = job?.FrameProgress ?? (0, 0);
        int width = RightX - LeftX;
        FrontEndPainter.Bevel(surface, LeftX - 2, 96, width + 4, 12, FrontEndPainter.Sunken, BarTrackIndex);
        int filled = total > 0 ? (int)Math.Clamp(done * width / total, 0, width) : 0;
        if (filled > 0)
        {
            surface.Fill(LeftX, 98, filled, 8, BarFillIndex);
        }

        string where = job is null ? string.Empty : Settings.AtomicJson.Short(job.Plan.ResultPath);
        FrontEndPainter.Text(surface, fonts.Small, Clip(fonts.Small, where, RightX - LeftX), LeftX, 116, FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);
        string note = job is { Finished: false }
            ? "Back leaves it rendering; this screen shows it when you return."
            : "Finished.  The take stays where it was written.";
        FrontEndPainter.Text(surface, fonts.Prop, Clip(fonts.Prop, note, RightX - LeftX), LeftX, 130, RowInk, RowEmboss);
    }

    private void RenderEvents(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        Subtitle(surface, fonts);
        IReadOnlyList<string> lines = EventRows();
        _top = Scroll(_browser.EventCursor, _top, lines.Count);
        for (int i = 0; i < VisibleRows && _top + i < lines.Count; i++)
        {
            int index = _top + i;
            int y = FirstRowY + (i * RowStep);
            bool on = index == _browser.EventCursor;
            (int ink, int emboss) = on ? (BandInk, BandEmboss) : (RowInk, RowEmboss);
            if (on)
            {
                surface.Fill(Band.X, y - 1, Band.Width, RowStep, BandIndex);
            }

            FrontEndPainter.Text(surface, fonts.Prop, Clip(fonts.Prop, lines[index], RightX - LeftX), LeftX, y, ink, emboss);
        }
    }

    private void RenderConfirm(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        if (_browser.PendingDelete is not { } doomed)
        {
            return;
        }

        (string when, string mission, string plane, string length, string kills) = RowOf(doomed);
        string[] lines =
        [
            "Delete this recording from the disk?",
            string.Empty,
            $"{when}  {mission}  {plane}  {length}  {kills} kill(s)",
            doomed.FileName,
            string.Empty,
            "It cannot be undone.  Nothing else is removed: a movie",
            "rendered from it stays.  The port itself never deletes",
            "a recording - only you can, here.",
        ];
        for (int i = 0; i < lines.Length; i++)
        {
            CockpitFont font = i == 3 ? fonts.Small : fonts.Prop;
            string line = Clip(font, lines[i], RightX - LeftX);
            FrontEndPainter.Text(surface, font, line, TitleCentre - (FrontEndPainter.Measure(font, line) / 2), 56 + (i * RowStep), RowInk, RowEmboss);
        }
    }

    private void Subtitle(in FrontEndPainter.Surface surface, FrontEndFonts fonts)
    {
        if (_browser.Current is not { } entry)
        {
            return;
        }

        (string when, string mission, string plane, string length, _) = RowOf(entry);
        string line = Clip(fonts.Small, $"{when}  {mission}  {plane}  {length}", RightX - LeftX);
        FrontEndPainter.Text(surface, fonts.Small, line, TitleCentre - (FrontEndPainter.Measure(fonts.Small, line) / 2), HeaderY, FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);
    }

    /// <summary>The Events page's rows: the verdict, then each event as <c>m:ss  text</c>.</summary>
    public IReadOnlyList<string> EventRows()
    {
        IReadOnlyList<string> lines = _browser.EventLines;
        IReadOnlyList<SortieEvent> events = _browser.Events;
        if (events.Count + 1 != lines.Count)
        {
            return lines;                                                    // the scan is still running
        }

        return [lines[0], .. events.Select(e => $"{ReplayEntry.Clock(e.Seconds)}  {e.Text}")];
    }

    // ── buttons ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Rebuilds the ring when the page changed, and refreshes every button's enabled state.</summary>
    private void Sync()
    {
        _browser.PollScan();
        if (_browser.Page != _built)
        {
            Rebuild();
        }

        Enable();
    }

    private FrontEndCommand Changed()
    {
        Sync();
        return FrontEndCommand.None;
    }

    private void Rebuild()
    {
        _built = _browser.Page;
        _top = 0;
        switch (_browser.Page)
        {
            case ReplayBrowserPage.List:
                SetButtons(
                    [
                        // Widths: each bold label + 15 (the ► ◄ marks' room), the bar's 240 columns shared out.
                        Button(FrontEndCommand.WatchRecording, 10, 46, "Watch", 'W'),
                        Button(FrontEndCommand.ReviewRender, 58, 51, "Render", 'R'),
                        Button(FrontEndCommand.ReviewEvents, 111, 50, "Events", 'E'),
                        Button(FrontEndCommand.ReviewDelete, 163, 48, "Delete", 'D'),
                        Button(FrontEndCommand.Ok, 213, 37, "Exit", '\0'),
                    ],
                    focus: 0);
                break;
            case ReplayBrowserPage.Render:
                SetButtons(
                    [
                        Button(FrontEndCommand.ReviewValueDown, 10, 24, "<", '\0'),
                        Button(FrontEndCommand.ReviewValueUp, 37, 24, ">", '\0'),
                        Button(FrontEndCommand.ReviewStartRender, 64, 120, "Start render", 'S'),
                        Button(FrontEndCommand.ReviewBack, 187, 63, "Back", 'B'),
                    ],
                    focus: 2);
                break;
            case ReplayBrowserPage.Rendering:
                SetButtons(
                    [
                        Button(FrontEndCommand.ReviewCancelRender, 10, 118, "Cancel render", 'C'),
                        Button(FrontEndCommand.ReviewBack, 132, 118, "Back", 'B'),
                    ],
                    focus: 1);
                break;
            case ReplayBrowserPage.Events:
                SetButtons(
                    [
                        Button(FrontEndCommand.ReviewRenderEvent, 10, 118, "Render +/-5 s", 'R'),
                        Button(FrontEndCommand.ReviewBack, 132, 118, "Back", 'B'),
                    ],
                    focus: 1);
                break;
            default:
                // Keep is the default and has the ESC; Delete has no letter, so no typed key can delete.
                SetButtons(
                    [
                        Button(FrontEndCommand.ReviewConfirmDelete, 10, 118, "Delete", '\0'),
                        Button(FrontEndCommand.ReviewBack, 132, 118, "Keep", 'K'),
                    ],
                    focus: 1);
                break;
        }

        Enable();
    }

    private void Enable()
    {
        ReplayEntry? current = _browser.Current;
        foreach (FrontEndButton button in Buttons)
        {
            (bool on, string why) = button.Command switch
            {
                FrontEndCommand.WatchRecording => current is { Readable: true }
                    ? (true, string.Empty)
                    : (false, current is null ? "there is no recording yet" : "the recording cannot be read: " + current.Error),
                FrontEndCommand.ReviewRender => !_browser.CanRender
                    ? (false, "this run cannot render")
                    : current is { Readable: true } || _browser.Rendering ? (true, string.Empty) : (false, "there is no readable recording"),
                FrontEndCommand.ReviewEvents => !_browser.CanScanEvents
                    ? (false, "this run cannot replay recordings")
                    : current is { Readable: true } ? (true, string.Empty) : (false, "there is no readable recording"),
                FrontEndCommand.ReviewDelete => current is null ? (false, "there is no recording") : (true, string.Empty),
                FrontEndCommand.ReviewStartRender => _browser.Rendering ? (false, "a render is already running") : (true, string.Empty),
                FrontEndCommand.ReviewCancelRender => _browser.Rendering ? (true, string.Empty) : (false, "the render has finished"),
                FrontEndCommand.ReviewRenderEvent => _browser.HighlightedEvent is not null
                    ? (true, string.Empty)
                    : (false, "highlight an event first (the first line is the replay's verdict)"),
                _ => (true, string.Empty),
            };
            button.Enabled = on;
            button.DisabledReason = why;
        }
    }

    /// <summary>Runs a button's command: everything but Watch and Exit is done here, in place.</summary>
    private FrontEndCommand Run(FrontEndCommand command)
    {
        switch (command)
        {
            case FrontEndCommand.WatchRecording:
                return _browser.WatchPath is null ? FrontEndCommand.None : FrontEndCommand.WatchRecording;
            case FrontEndCommand.Ok:
                _browser.StopScan();
                return FrontEndCommand.Ok;
            case FrontEndCommand.ReviewRender:
                _browser.OpenRender();
                break;
            case FrontEndCommand.ReviewEvents:
                _browser.OpenEvents();
                break;
            case FrontEndCommand.ReviewDelete:
                _browser.RequestDelete();
                break;
            case FrontEndCommand.ReviewConfirmDelete:
                _browser.ConfirmDelete();
                break;
            case FrontEndCommand.ReviewBack:
                _browser.Back();
                break;
            case FrontEndCommand.ReviewValueDown:
                _browser.Change(-1);
                break;
            case FrontEndCommand.ReviewValueUp:
                _browser.Change(+1);
                break;
            case FrontEndCommand.ReviewStartRender:
                _browser.StartRender();
                break;
            case FrontEndCommand.ReviewCancelRender:
                _browser.CancelRender();
                break;
            case FrontEndCommand.ReviewRenderEvent:
                _browser.RenderAroundEvent();
                break;
            default:
                return command;
        }

        return Changed();
    }

    private static FrontEndButton Button(FrontEndCommand command, int x, int width, string label, char letter) =>
        new(command, x, BarY, width, BarHeight, label, FrontEndButtonStyle.Command) { Letter = letter };

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static int Scroll(int cursor, int top, int count)
    {
        int visible = VisibleRows - 1;
        if (cursor < top)
        {
            top = cursor;
        }
        else if (cursor > top + visible)
        {
            top = cursor - visible;
        }

        return Math.Clamp(top, 0, Math.Max(0, count - VisibleRows));
    }

    private static void Header(in FrontEndPainter.Surface surface, CockpitFont font, string text, int x, bool left) =>
        FrontEndPainter.Text(
            surface, font, text, left ? x : x - FrontEndPainter.Measure(font, text), HeaderY,
            FrontEndPainter.TitleInkIndex, FrontEndPainter.TitleEmbossIndex);

    /// <summary>Cuts a line to a width, ending it with "..." when it had to be cut.</summary>
    private static string Clip(CockpitFont font, string text, int width)
    {
        if (FrontEndPainter.Measure(font, text) <= width)
        {
            return text;
        }

        for (int length = text.Length - 1; length > 0; length--)
        {
            string cut = text[..length].TrimEnd() + "...";
            if (FrontEndPainter.Measure(font, cut) <= width)
            {
                return cut;
            }
        }

        return string.Empty;
    }
}
