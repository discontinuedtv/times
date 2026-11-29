using System.Globalization;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Times;

/// <summary>
/// The interactive main screen. Each iteration clears the screen, draws the full-terminal layout
/// (quicklist panel and day view on top, the hint rows (up to 3, wrapped), a 3-line input box at the bottom), reads one line and dispatches it through the
/// <see cref="CommandRegistry"/>. All output goes through <see cref="IAnsiConsole"/> and all clock
/// reads through <see cref="TimeProvider"/>, so both can be faked in tests. Day files live in the
/// injected <see cref="DayStore"/>, so tests use a temp folder.
/// </summary>
internal sealed class App
{
    private const int InputHeight = 3;

    /// <summary>The most rows a hint wraps onto; a longer hint ends its last row in a grey <c>…</c>.</summary>
    private const int MaxHintRows = 3;

    // While a hint takes more than one row, the top area keeps at least this many rows.
    private const int MinTopRowsForWrap = 4;
    private const string Prompt = "> ";

    /// <summary>The narrowest terminal the layout is drawn for; below it only <see cref="TooSmallText"/> shows.</summary>
    public const int MinWidth = 20;

    /// <summary>The shortest terminal the layout is drawn for; below it only <see cref="TooSmallText"/> shows.</summary>
    public const int MinHeight = 8;

    /// <summary>The one grey line a window below <see cref="MinWidth"/> × <see cref="MinHeight"/> shows, cut to the width.</summary>
    public const string TooSmallText = "Window too small";
    private const string Placeholder = "Type help for commands";
    private const string RetypeHiddenCharacters = "Retype it without the hidden characters.";

    private static readonly string PasteCutHint =
        $"[red]Paste cut to {LineEditor.MaxPasteLength.ToString(CultureInfo.InvariantCulture)} characters; " +
        "the rest was dropped.[/]";

    /// <summary>What to do when <c>projects.json</c> cannot be read, shown in the quicklist panel and in every command hint about it.</summary>
    public const string UnreadableProjectsNextStep = "Fix or delete projects.json in the data folder (help shows where).";

    private readonly IAnsiConsole console;
    private readonly TimeProvider time;
    private readonly CommandRegistry registry;
    private readonly DayView dayView;
    private readonly bool folderFromEnvironment;
    private readonly ProjectStore projectStore;
    private readonly MouseReporting? mouse;
    private readonly SettingsRegistry settings;
    private readonly SettingsStore settingsStore;
    private readonly UpdateService? updates;
    private readonly ITokenStore tokenStore;
    private readonly ILicenceStore licenceStore;
    private readonly Pro pro;
    private readonly LicenceActivationFile? activationFile;
    private readonly Func<string, Stream> exportStream;
    private readonly Func<DevOpsCredential, IDevOpsClient>? devOpsClient;
    private readonly IBackgroundEvents? events;
    private readonly bool liveClock;
    private readonly bool watchResize;
    private readonly InstanceLock instanceLock;
    private readonly IContextCli? contextCli;
    private readonly Func<ITeamsSocket>? teamsSocket;
    private readonly TeamsPairing teamsPairing;

    // The Teams tracker while it runs (started by Run or teams connect, stopped by teams disconnect and on exit), and
    // the Call it booked last, so the end of that meeting can book the checkpoint that was open before.
    private TeamsTracker? teamsTracker;
    private TeamsCall? teamsCall;

    // True while RunLocked runs the loop, so teams connect may start the tracker.
    private bool sessionRunning;

    // The balance's day records, kept across redraws and read again only when a day file changes.
    private readonly DayRecordCache dayRecords;

    // While the settings panel is open: what it shows, so a resize can draw it again (null otherwise).
    private SettingsView? shownSettings;

    // The day the last redraw showed and the stamp of its file then (null: it could not be read). A command
    // that writes the shown day refuses when the file's stamp is no longer this one.
    private DateOnly? shownDay;
    private DayStamp? shownStamp;

    // Which end-of-day alerts were already given today; checked on every live clock tick.
    private readonly EndOfDayAlerts alerts = new EndOfDayAlerts();

    // What the last full redraw showed above the day view's hint rows, so a background event can
    // rebuild the same top area in place (the hint itself stays in frameHint).
    private IRenderable? shownMessage;
    private bool shownHideQuicklist;

    // Set by devops connect to the validated organisation; the loop then asks for the token.
    private string? connectOrganization;

    // Set by import when imported days differ from existing ones; the loop then asks about each of them.
    private ImportRun? pendingImport;

    // Set by eod in the session without --plan; the loop then asks for the plan for tomorrow.
    private EndOfDayRun? pendingPlan;

    // Set by timesheet when the sheet's file already exists; the loop then asks whether to replace it.
    private TimesheetRun? pendingTimesheet;

    // Set by meetings in the session when it offers meetings; the loop then asks which of them to book.
    private MeetingsRun? pendingMeetings;

    // The start-up update check (started once in Run), whether its hint was shown, and whether its
    // staged package was taken over. The package staged for quit, from that check or from update.
    private Task<UpdateOutcome>? startupCheck;
    private bool startupHintShown;
    private bool startupStagedTaken;
    private StagedUpdate? staged;

    // Set by the settings command; the loop then runs the settings panel until Esc.
    private bool openSettings;

    // True while RunOneShot runs a line from the shell, so report can answer with raw JSON.
    private bool oneShot;
    private string framePlaceholder = Placeholder;

    // The last drawn frame, one entry per screen row, so rows the command popup covered can be restored.
    // A scroll replaces it, so the popup restores the scrolled rows.
    private List<SegmentLine> frame = [];

    // The top area's rendered content lines (before fitting), and the line the window starts at.
    // The offset goes back to 0 on every full redraw.
    private List<SegmentLine> topLines = [];
    private int offset;
    private IRenderable frameHint = Text.Empty;

    // The hint rows last laid out, and for which hint and terminal size, so they are rendered once per hint.
    private IRenderable? hintRowsFor;
    private int hintRowsWidth = -1;
    private int hintRowsHeight = -1;
    private List<SegmentLine> hintRows = [];

    /// <summary>Lines one mouse-wheel notch moves the top area.</summary>
    public const int WheelLines = 3;

    /// <param name="folderFromEnvironment">True if the store's folder came from <see cref="DataFolder.VariableName"/>.</param>
    /// <param name="mouse">Turned on while the loop runs and off on every way out of it, or <c>null</c> for none.</param>
    /// <param name="settings">The settings the <c>settings</c> panel lists, or <c>null</c> for <see cref="SettingsRegistry.CreateDefault"/>.</param>
    /// <param name="updates">Checks for and installs updates, or <c>null</c> for none (no network at all).</param>
    /// <param name="tokenStore">Holds the Azure DevOps token, or <c>null</c> for <see cref="UnsupportedTokenStore"/> (no OS store at all).</param>
    /// <param name="devOpsClient">Makes the Azure DevOps client for a credential, or <c>null</c> for none (sync cannot send).</param>
    /// <param name="events">Background events applied between keys at the prompt, or <c>null</c> for none.</param>
    /// <param name="liveClock">True to run a <see cref="LiveClock"/> while the loop runs (only with <paramref name="events"/>).</param>
    /// <param name="instanceLock">Keeps a second Times off the data folder while the loop runs, or <c>null</c> for one on the store's folder.</param>
    /// <param name="watchResize">
    /// True to poll the terminal size while waiting for a key where no background events are applied (the
    /// settings panel and the value prompts), so a resize redraws there without a key press.
    /// </param>
    /// <param name="licenceStore">Holds the Suite Pro licence key, or <c>null</c> for <see cref="UnsupportedLicenceStore"/>.</param>
    /// <param name="pro">The Pro gate, or <c>null</c> for <see cref="Pro.ForBuild"/> on <paramref name="licenceStore"/>.</param>
    /// <param name="contextCli">Runs the optional Context command line for <c>eod</c>, or <c>null</c> for none (not installed).</param>
    /// <param name="activationFolder">
    /// Where <c>activation.json</c> goes (<see cref="LicenceActivationFile"/>); required with a
    /// <paramref name="licenceStore"/>, so a test never writes the real application data.
    /// </param>
    /// <param name="exportStream">
    /// Creates the <c>export</c> CSV file or the <c>backup</c> zip at a path, or throws without
    /// creating it; <c>null</c> for <see cref="OpenExportFile"/>. Tests use it to fail a write halfway.
    /// </param>
    /// <param name="teamsSocket">
    /// Makes a fresh connection to Teams' local API for the <see cref="TeamsTracker"/>, or <c>null</c> for none (the
    /// tracker never starts; <c>teams</c> still turns tracking on and off).
    /// </param>
    public App(IAnsiConsole console, TimeProvider time, DayStore store, CommandRegistry? registry = null,
        bool folderFromEnvironment = false, MouseReporting? mouse = null, SettingsRegistry? settings = null,
        UpdateService? updates = null, ITokenStore? tokenStore = null, Func<DevOpsCredential, IDevOpsClient>? devOpsClient = null,
        IBackgroundEvents? events = null, bool liveClock = false, InstanceLock? instanceLock = null, bool watchResize = false,
        ILicenceStore? licenceStore = null, Pro? pro = null, string? activationFolder = null, IContextCli? contextCli = null,
        Func<string, Stream>? exportStream = null, Func<ITeamsSocket>? teamsSocket = null)
    {
        if (licenceStore is not null && activationFolder is null)
        {
            throw new ArgumentException("A licence store needs an activation folder.", nameof(activationFolder));
        }

        this.contextCli = contextCli;
        this.teamsSocket = teamsSocket;
        teamsPairing = new TeamsPairing(store.Folder);
        this.exportStream = exportStream ?? OpenExportFile;
        this.licenceStore = licenceStore ?? new UnsupportedLicenceStore();
        this.pro = pro ?? Pro.ForBuild(this.licenceStore);
        activationFile = activationFolder is null ? null : new LicenceActivationFile(activationFolder);
        this.watchResize = watchResize;
        this.instanceLock = instanceLock ?? new InstanceLock(store.Folder);
        this.events = events;
        this.liveClock = liveClock;
        this.tokenStore = tokenStore ?? new UnsupportedTokenStore();
        this.devOpsClient = devOpsClient;
        this.updates = updates;
        this.settings = settings ?? SettingsRegistry.CreateDefault();
        settingsStore = new SettingsStore(store.Folder);
        this.mouse = mouse;
        this.console = console;
        this.time = time;
        this.folderFromEnvironment = folderFromEnvironment;
        Store = store;
        dayRecords = new DayRecordCache(store);
        projectStore = new ProjectStore(store.Folder);
        dayView = new DayView(time);
        this.registry = registry ?? CommandRegistry.CreateDefault();
        RegisterNavigation();
        RegisterBookings();
        RegisterProjects();
        this.registry.Register("settings", "se", "Change your settings", NoArguments("settings", () =>
        {
            openSettings = true;
            return CommandResult.None;
        }));
        this.registry.Register("update", "up", "Check for a newer Times now and install it when you quit", NoArguments("update", Update));
        RegisterDevOps();
        RegisterPro();
        this.registry.Register("teams", "tc", "Book Teams calls as checkpoints: [connect | disconnect]", Teams);
    }

    // Runs the check and download now, with the settings as they are, and stages the result for quit
    // in every mode. All its hints are grey (or steelblue): an update problem is never an input error.
    private CommandResult Update()
    {
        if (updates is null)
        {
            return new CommandResult(hint: new Markup("[grey]Update check skipped: this build cannot update itself.[/]"));
        }

        TakeStartupStaged();
        UpdateOutcome outcome = updates
            .CheckAsync(UpdateMode(), UpdateChannel(), Store.Folder, command: true, CancellationToken.None)
            .GetAwaiter().GetResult();
        if (outcome.Staged is not null)
        {
            if (staged is not null && staged.Folder != outcome.Staged.Folder)
            {
                UpdateDownloader.DeleteFolder(staged.Folder);
            }

            staged = outcome.Staged;
            // A package the start-up check stages later is not taken over: this one is newer or the same.
            startupStagedTaken = true;
        }

        return outcome.Hint is null ? CommandResult.None : new CommandResult(hint: new Markup(outcome.Hint));
    }

    // The update-mode setting, or notify only when it is missing, unreadable or not registered.
    private string UpdateMode() =>
        ChoiceSetting(SettingsRegistry.UpdateModeName, SettingsRegistry.UpdateNotifyOnly);

    // The update-channel setting, or stable when it is missing, unreadable or not registered.
    private string UpdateChannel() =>
        ChoiceSetting(SettingsRegistry.UpdateChannelName, UpdateChecker.Stable);

    private string ChoiceSetting(string name, string fallback)
    {
        if (settings.TryGet(name, out Setting setting) && setting.Kind == SettingKind.Choice
            && LoadSettings(out SettingValues values) is null)
        {
            return values.Choice(name);
        }

        return fallback;
    }

    // Takes over the package the start-up check staged, once it is done (never waits for it).
    private void TakeStartupStaged()
    {
        if (startupStagedTaken || startupCheck is not { IsCompletedSuccessfully: true })
        {
            return;
        }

        startupStagedTaken = true;
        if (startupCheck.Result.Staged is { } fromStartup)
        {
            staged ??= fromStartup;
        }
    }

    // The start-up check's hint, once it is done, at the first full redraw that has no other hint.
    private IRenderable? StartupHint(IRenderable? hint)
    {
        if (hint is not null || startupHintShown || startupCheck is not { IsCompletedSuccessfully: true })
        {
            return hint;
        }

        startupHintShown = true;
        return startupCheck.Result.Hint is { } markup ? new Markup(markup) : null;
    }

    // At quit with a staged package: write the pending file, start the helper once and return. Only
    // install and restart prints a line, after the screen was cleared.
    private void InstallStaged()
    {
        TakeStartupStaged();
        if (updates?.Install is null || staged is null)
        {
            return;
        }

        string? failed = updates.Applier.Apply(staged, updates.Install, Store.Folder, Environment.ProcessId, time.GetUtcNow());
        string version = Markup.Escape(staged.Version.ToString());
        if (failed is not null)
        {
            console.MarkupLine($"[red]Update to {version} could not start: {Markup.Escape(failed)}[/]");
            return;
        }

        if (UpdateMode() == SettingsRegistry.UpdateInstallAndRestart)
        {
            console.MarkupLine($"[grey]Times {version} is installing. Start tm again in a few seconds.[/]");
        }
    }

    /// <summary>Where the day files live. Booking features read and write through it.</summary>
    public DayStore Store { get; }

    /// <summary>Writes <c>Times &lt;version&gt;</c> as plain text, so the version is never parsed as markup.</summary>
    internal static void WriteVersion(IAnsiConsole console, string version)
    {
        console.WriteLine($"Times {version}");
    }

    private void RegisterNavigation()
    {
        registry.Register("prev", "p", "Go to the previous day", NoArguments("prev", () =>
            dayView.Previous() ? CommandResult.None : Hint("There is no day before this one.")));
        registry.Register("next", "n", "Go to the next day", NoArguments("next", () =>
            dayView.Next() ? CommandResult.None : Hint("There is no day after this one.")));
        registry.Register("today", "t", "Go back to today", NoArguments("today", () =>
        {
            dayView.Today();
            return CommandResult.None;
        }));
    }

    private void RegisterBookings()
    {
        registry.Register("arrive", "a", $"Book your arrival now, or at {TimeInput.Format}, -10m or +5m", argument =>
            Book("arrive", argument, EntryKind.Arrival));
        registry.Register("leave", "l", $"Book your leaving now, or at {TimeInput.Format}, -10m or +5m", argument =>
            Book("leave", argument, EntryKind.Leaving));
        registry.Register("break", "b", $"Book the start of a break now, or at {TimeInput.Format}, -10m or +5m", argument =>
            Book("break", argument, EntryKind.BreakStart));
        registry.Register("breakend", "be", $"Book the end of a break now, or at {TimeInput.Format}, -10m or +5m", argument =>
            Book("breakend", argument, EntryKind.BreakEnd));
        registry.Register("checkpoint", "cp", $"Book a checkpoint: [{TimeInput.ShortForms}] [#project] <name>", Checkpoint);
        registry.Register("remove", "r", "Remove an entry from this day by its number", Remove);
        registry.Register("change", "c", $"Change the time of an entry on this day: <number> <{TimeInput.ShortForms}>", Change);
        registry.Register("booked", "bk", "Mark a checkpoint on this day as booked in Azure DevOps by its number", argument =>
            SetBooked("booked", argument, true));
        registry.Register("unbooked", "ub", "Mark a checkpoint on this day as not yet booked by its number", argument =>
            SetBooked("unbooked", argument, false));
        registry.Register("summary", "s", "Show the time taken per work item from this day's checkpoints", NoArguments("summary", Summary));
        registry.Register("absence", "ab", "Mark this day as vacation, sick or holiday, or clear it", Absence);
        registry.Register("workplace", "wp", "Mark this day as home office or office, or clear it", WorkplaceMark);
        registry.Register("correction", "co", "Correct the balance on this day: +H:mm|-H:mm <reason>, or remove <number>", Correction);
        registry.Register("report", "rp", "Show the hours per project over a date range: <from> <to>", Report);
        registry.Register("export", "ex", "Save the project report for a date range as CSV: <from> <to> <folder>", Export);
        registry.Register("timesheet", "ts", "Save a printable HTML timesheet for a month: <yyyy-MM> <folder>", Timesheet);
        registry.Register("find", "f", "Find days whose checkpoints or projects match: <text>", Find);
        registry.Register("statistics", "st", "Show average arrival, leaving and work time per weekday: <from> <to>", Statistics);
        registry.Register("backup", "bu", "Zip your day files and projects into a folder: <folder>", Backup);
        registry.Register("import", "im", "Import day files from the old tool: <folder>", Import);
        registry.Register("vacation", "va", "Show vacation days taken and left this year", NoArguments("vacation", Vacation));
        registry.Register("eod", "ed", "End the day: book the leaving, see today's hours, todos and a stand-up: [time] [--plan <text>]", EndOfDay);
        registry.Register("meetings", "mt", "Book today's calendar meetings from Context as checkpoints", NoArguments("meetings", Meetings));
    }

    // Marks the day being viewed as an absence (vacation, sick, holiday) or clears it. Nothing is written
    // if the argument is not one of the four words, the day's file cannot be read, the day has entries,
    // or (for clear) the day has no absence.
    private CommandResult Absence(string argument)
    {
        const string Name = "absence";
        const string Usage = "Use [bold]absence vacation|sick|holiday|clear[/].";
        string word = argument.Trim();
        if (word.Length == 0)
        {
            return Hint($"{Name}: say which absence. {Usage}");
        }

        // ASCII only, so no culture or Unicode case folding (such as a long s) can turn a word into one of ours.
        string key = word.All(char.IsAscii) ? word.ToLowerInvariant() : string.Empty;
        AbsenceKind? wanted;
        bool clear = false;
        switch (key)
        {
            case "vacation":
                wanted = AbsenceKind.Vacation;
                break;
            case "sick":
                wanted = AbsenceKind.Sick;
                break;
            case "holiday":
                wanted = AbsenceKind.PublicHoliday;
                break;
            case "clear":
                wanted = null;
                clear = true;
                break;
            default:
                return Hint($"{Name}: [bold]{EchoText.Markup(word)}[/] is not an absence. {Usage}");
        }

        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: {Markup.Escape(ex.Message)} Nothing was changed.");
        }

        if (clear && current.Absence is null)
        {
            return Hint($"{Name}: This day has no absence.");
        }

        if (!clear && current.Entries.Count > 0)
        {
            return Hint($"{Name}: this day has entries. Remove them first with [bold]remove <number>[/].");
        }

        if (!clear && current.Workplace is { } workplace)
        {
            return Hint($"{Name}: this day is marked as {DayView.WorkplaceLabel(workplace)}. " +
                "Use [bold]workplace clear[/] first. Nothing was changed.");
        }

        try
        {
            Store.Save(day, current.WithAbsence(wanted), stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Marks the day being viewed as home office or office, or clears the mark. Nothing is written if the argument
    // is not one of the three words, the day's file cannot be read or changed on disk since it was shown, the day
    // is an absence day, or (for clear) the day has no mark.
    private CommandResult WorkplaceMark(string argument)
    {
        const string Name = "workplace";
        const string Usage = "Use [bold]workplace home|office|clear[/].";
        string word = argument.Trim();
        if (word.Length == 0)
        {
            return Hint($"{Name}: say where you work. {Usage}");
        }

        // ASCII only, so no culture or Unicode case folding can turn a word into one of ours.
        string key = word.All(char.IsAscii) ? word.ToLowerInvariant() : string.Empty;
        Workplace? wanted;
        bool clear = false;
        switch (key)
        {
            case "home":
                wanted = Workplace.Home;
                break;
            case "office":
                wanted = Workplace.Office;
                break;
            case "clear":
                wanted = null;
                clear = true;
                break;
            default:
                return Hint($"{Name}: [bold]{EchoText.Markup(word)}[/] is not a workplace. {Usage}");
        }

        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: {Markup.Escape(ex.Message)} Nothing was changed.");
        }

        if (current.Absence is { } absence)
        {
            return Hint($"{Name}: this day is marked as absence ({DayView.AbsenceLabel(absence)}). " +
                "Use [bold]absence clear[/] first. Nothing was changed.");
        }

        if (clear && current.Workplace is null)
        {
            return Hint($"{Name}: this day has no workplace mark.");
        }

        try
        {
            Store.Save(day, current.WithWorkplace(wanted), stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    private const string CorrectionUsage = "Use [bold]correction +H:mm|-H:mm <reason>[/] or [bold]correction remove <number>[/].";

    // Books a balance correction on the day being viewed (+H:mm|-H:mm <reason>), or removes one (remove <number>).
    // Works on any day, also one with entries or an absence. Nothing is written if any part is invalid, the day's
    // file cannot be read, or it changed on disk since it was shown.
    private CommandResult Correction(string argument)
    {
        const string Name = "correction";
        (string first, string rest) = SplitToken(argument);
        if (first.Length == 0)
        {
            return Hint($"{Name}: say the amount and the reason. {CorrectionUsage}");
        }

        if (string.Equals(first, "remove", StringComparison.Ordinal))
        {
            return RemoveCorrection(rest.Trim());
        }

        if (!BalanceCorrection.TryParseAmount(first, out int minutes))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(first)}[/] is not an amount. {CorrectionUsage}");
        }

        string reason = rest.Trim();
        if (reason.Length == 0)
        {
            return Hint($"{Name}: say the reason. {CorrectionUsage}");
        }

        if (reason.Length > ProjectList.MaxTitleLength)
        {
            return Hint($"{Name}: the reason is longer than {ProjectList.MaxTitleLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (ProjectList.HasControlCharacters(reason))
        {
            return Hint($"{Name}: the reason must not contain control characters. {RetypeHiddenCharacters}");
        }

        if (ProjectList.HasInvisibleOrBrokenCharacters(reason))
        {
            return Hint($"{Name}: the reason must not contain invisible formatting or broken characters. {RetypeHiddenCharacters}");
        }

        BalanceCorrection correction = new BalanceCorrection(minutes, reason);
        return ChangeCorrections(Name, "Nothing was booked.", current => (current.AddCorrection(correction), null));
    }

    // Removes correction <number> from the day being viewed; entries are never touched.
    private CommandResult RemoveCorrection(string text)
    {
        const string Name = "correction";
        if (text.Length == 0)
        {
            return Hint($"{Name}: say which correction to remove. {CorrectionUsage}");
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(text)}[/] is not a correction number. {CorrectionUsage}");
        }

        return ChangeCorrections(Name, "Nothing was removed.", current =>
            number < 1 || number > current.Corrections.Count
                ? (null, Hint($"{Name}: there is no correction [bold]{number.ToString(CultureInfo.InvariantCulture)}[/]."))
                : (current.RemoveCorrection(number), null));
    }

    // Loads the shown day for writing, applies change (which gives the new record, or a hint to show instead) and
    // saves it with the stamp it was loaded with.
    private CommandResult ChangeCorrections(
        string name, string nothingDone, Func<DayRecord, (DayRecord? Updated, CommandResult? Refused)> change)
    {
        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: {Markup.Escape(ex.Message)} {nothingDone}");
        }

        (DayRecord? updated, CommandResult? refused) = change(current);
        if (updated is null)
        {
            return refused ?? CommandResult.None;
        }

        try
        {
            Store.Save(day, updated, stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Shows the time taken per work item (and per name without one) on the day being viewed, as a
    // table, or a grey note if the day has no checkpoints. Read-only: never calls Store.Save.
    private CommandResult Summary()
    {
        DateOnly day = dayView.Current;
        DayRecord record;
        try
        {
            record = Store.Load(day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"summary: {Markup.Escape(ex.Message)}");
        }

        // "Today" is read from the clock each time the command runs.
        bool isToday = day == DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        IReadOnlyList<CheckpointGroup> groups = CheckpointSummary.Calculate(record, isToday, Now());
        if (groups.Count == 0)
        {
            return new CommandResult(new Markup("[grey]No checkpoints on this day.[/]"));
        }

        return new CommandResult(SummaryView(day, groups));
    }

    /// <summary>
    /// The summary table for <paramref name="groups"/> (at least one), captioned with the day heading,
    /// and, if any group is open, one grey footnote below it explaining <c>open</c>.
    /// </summary>
    internal static IRenderable SummaryView(DateOnly day, IReadOnlyList<CheckpointGroup> groups)
    {
        Table table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn("[grey]Work item[/]")
            .AddColumn("[grey]Name[/]")
            .AddColumn("[grey]Time[/]")
            .Caption(Markup.Escape(DayView.Heading(day)), new Style(Color.Grey));

        foreach (CheckpointGroup group in groups)
        {
            string workItem = group.WorkItem is { } w ? "#" + w.ToString(CultureInfo.InvariantCulture) : string.Empty;
            string names = string.Join(", ", group.Names.Select(Markup.Escape));
            string open = group.Open ? " [grey]open[/]" : string.Empty;
            table.AddRow(
                new Text(workItem),
                new Markup(names),
                new Markup($"[steelblue1]{DayView.FormatTimeLeft(group.Total)}[/]{open}"));
        }

        if (groups.Any(g => g.Open))
        {
            return new Rows(table, new Markup($"[grey]{OpenFootnote}[/]"));
        }

        return table;
    }

    // Explains the "open" marker below the summary table; a fixed literal, so no escaping is needed.
    internal const string OpenFootnote = "open: this checkpoint has no end on this day and counts no time.";

    // Shows the checkpoint time per work item (and per name without one) over an inclusive date range,
    // as one table with a total row, or a grey note if the range holds no checkpoints. Read-only.
    // With --from/--to (any order) the same; with --json, from the shell only, the hours as raw JSON (HoursJson).
    private CommandResult Report(string argument)
    {
        const string Name = "report";
        const string Usage = "Use [bold]report <from> <to>[/] with dates as [bold]yyyy-MM-dd[/].";
        const string FlagUsage = "Use [bold]report --from <from> --to <to> [[--json]][/] with dates as [bold]yyyy-MM-dd[/].";
        string[] parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (!oneShot && parts.Contains(JsonFlag, StringComparer.Ordinal))
        {
            return Hint($"{Name}: [bold]{JsonFlag}[/] works only from the shell ([bold]times report …[/]). Nothing was written.");
        }

        string first;
        string last;
        bool json = false;
        string usage = Usage;
        if (parts.Any(p => p.StartsWith("--", StringComparison.Ordinal)))
        {
            usage = FlagUsage;
            if (ParseReportFlags(parts, out string? fromText, out string? toText, out json) is { } problem)
            {
                return Hint($"{Name}: {problem} {usage}");
            }

            first = fromText!;
            last = toText!;
        }
        else if (parts.Length == 2)
        {
            first = parts[0];
            last = parts[1];
        }
        else
        {
            return Hint($"{Name}: say the first and the last day. {Usage}");
        }

        if (ParseRange(Name, usage, first, last, out DateOnly from, out DateOnly to) is { } hint)
        {
            return hint;
        }

        int step = ReportRounding();
        if (json)
        {
            try
            {
                string text = HoursJson.Build(Store, from, to, DateOnly.FromDateTime(time.GetLocalNow().DateTime), Now(), step,
                    LoadProjectsOrNull());
                return new CommandResult(raw: text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Hint($"{Name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
            }
        }

        if (CalculateReport(Name, from, to, step, out ProjectReport report) is { } failed)
        {
            return failed;
        }

        int homeOffice;
        try
        {
            homeOffice = HomeOfficeCount.Calculate(Store, from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }

        return new CommandResult(ReportView(from, to, report, LoadProjectsOrNull(), step, homeOffice), hideQuicklist: true);
    }

    private const string JsonFlag = "--json";

    // Reads report's flags: --from <d> and --to <d> exactly once each, --json at most once, in any order,
    // and nothing else. Returns the problem as escaped markup, or null.
    private static string? ParseReportFlags(string[] parts, out string? from, out string? to, out bool json)
    {
        from = null;
        to = null;
        json = false;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part == JsonFlag)
            {
                if (json)
                {
                    return $"[bold]{JsonFlag}[/] is given twice.";
                }

                json = true;
            }
            else if (part is "--from" or "--to")
            {
                if ((part == "--from" ? from : to) is not null)
                {
                    return $"[bold]{part}[/] is given twice.";
                }

                if (i + 1 >= parts.Length || parts[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return $"[bold]{part}[/] needs a date.";
                }

                i++;
                if (part == "--from")
                {
                    from = parts[i];
                }
                else
                {
                    to = parts[i];
                }
            }
            else if (part.StartsWith("--", StringComparison.Ordinal))
            {
                return $"[bold]{EchoText.Markup(part)}[/] is not a report option.";
            }
            else
            {
                return $"use either two dates or [bold]--from[/] and [bold]--to[/], not both ([bold]{EchoText.Markup(part)}[/]).";
            }
        }

        if (from is null)
        {
            return "[bold]--from[/] is missing.";
        }

        if (to is null)
        {
            return "[bold]--to[/] is missing.";
        }

        return null;
    }

    // Parses the two report dates; a red hint (prefixed with name) if either is not a date or from is after to.
    private static CommandResult? ParseRange(string name, string usage, string first, string last, out DateOnly from, out DateOnly to)
    {
        string[] parts = [first, last];
        DateOnly[] dates = new DateOnly[2];
        for (int i = 0; i < 2; i++)
        {
            if (!DateOnly.TryParseExact(parts[i], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dates[i]))
            {
                from = default;
                to = default;
                return Hint($"{name}: [bold]{EchoText.Markup(parts[i])}[/] is not a date. {usage}");
            }
        }

        from = dates[0];
        to = dates[1];
        if (from > to)
        {
            return Hint($"{name}: the first day {ReportDate(from)} is after the last day {ReportDate(to)}. {usage}");
        }

        return null;
    }

    // Calculates the report over the range; a red hint (prefixed with name) if the data folder cannot be listed.
    private CommandResult? CalculateReport(string name, DateOnly from, DateOnly to, int step, out ProjectReport report)
    {
        try
        {
            report = ProjectReport.Calculate(Store, from, to, DateOnly.FromDateTime(time.GetLocalNow().DateTime), Now(), step);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report = new ProjectReport([], 0);
            return Hint($"{name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }
    }

    // The report-rounding step in minutes, read from settings.json at each call. A missing or broken
    // file, a value that is not one of the options, or a registry without the setting gives 0 (off).
    // Reading never writes the file.
    private int ReportRounding() =>
        SettingsRegistry.ReportRoundingMinutes(ChoiceSetting(SettingsRegistry.ReportRoundingName, SettingsRegistry.ReportRoundingOff));

    // The suffix that says the times are rounded, or nothing for exact times. Fixed text, no escaping needed.
    internal static string RoundingSuffix(int step) =>
        step > 0 ? " · rounded to " + step.ToString(CultureInfo.InvariantCulture) + " min" : string.Empty;

    // Titles are optional: without a readable quicklist every row falls back to its names.
    private ProjectList? LoadProjectsOrNull()
    {
        try
        {
            return projectStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the <c>export</c> CSV file at <paramref name="path"/> for writing. <c>CreateNew</c> is
    /// <c>O_CREAT | O_EXCL</c>: it never overwrites a file or follows a link at the name. On Unix the file
    /// is created owner-only (0600) within that same open; Windows keeps its default ACLs.
    /// </summary>
    internal static Stream OpenExportFile(string path)
    {
        FileStreamOptions options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    // Writes the report over an inclusive date range as a CSV file into an existing folder the user
    // names. Never overwrites: the file is created exclusively, and a failed write leaves no file.
    // Reads the data folder only, and creates nothing but the one file in the target folder.
    private CommandResult Export(string argument)
    {
        const string Name = "export";
        const string Usage = "Use [bold]export <from> <to> <folder>[/] with dates as [bold]yyyy-MM-dd[/].";
        if (!SplitExportArgument(argument, out string first, out string last, out string typedFolder))
        {
            return Hint($"{Name}: say the first day, the last day and the folder. {Usage}");
        }

        if (ParseRange(Name, Usage, first, last, out DateOnly from, out DateOnly to) is { } hint)
        {
            return hint;
        }

        string folder = ExpandFolder(typedFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string shownFolder = Shown(folder);
        if (!Path.IsPathFullyQualified(folder))
        {
            return Hint($"{Name}: [bold]{shownFolder}[/] is not an absolute path.");
        }

        if (!Directory.Exists(folder))
        {
            return File.Exists(folder)
                ? Hint($"{Name}: [bold]{shownFolder}[/] is a file, not a folder.")
                : Hint($"{Name}: the folder [bold]{shownFolder}[/] does not exist. Nothing was created.");
        }

        int step = ReportRounding();
        if (CalculateReport(Name, from, to, step, out ProjectReport report) is { } failed)
        {
            return failed;
        }

        if (report.Rows.Count == 0)
        {
            List<IRenderable> empty = [new Markup($"[grey]No checkpoints between {ReportDate(from)} and {ReportDate(to)}. Nothing was exported.[/]")];
            AddSkipped(empty, report);
            return new CommandResult(empty.Count == 1 ? empty[0] : new Rows(empty));
        }

        string path = Path.GetFullPath(Path.Combine(folder, ReportCsv.FileName(from, to)));
        string shownPath = Shown(path);
        if (TargetExists(path))
        {
            return Hint($"{Name}: [bold]{shownPath}[/] already exists. Move or delete it first.");
        }

        byte[] bytes = ReportCsv.ToBytes(ReportCsv.Format(report, LoadProjectsOrNull()));
        bool created = false;
        try
        {
            using (Stream stream = exportStream(path))
            {
                created = true;
                stream.Write(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!created)
            {
                if (TargetExists(path))
                {
                    return Hint($"{Name}: [bold]{shownPath}[/] already exists. Move or delete it first.");
                }

                return Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}");
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception deleteFailed) when (deleteFailed is IOException or UnauthorizedAccessException)
            {
                return Hint($"{Name}: could not write [bold]{shownPath}[/] and could not remove the partial file. {Shown(ex.Message)}");
            }

            return Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}");
        }

        string rows = report.Rows.Count == 1 ? "row" : "rows";
        List<IRenderable> parts =
        [
            new Markup($"Exported [steelblue1]{report.Rows.Count.ToString(CultureInfo.InvariantCulture)}[/] {rows} to [steelblue1]{shownPath}[/]{RoundingSuffix(step)}"),
        ];
        if (report.Rows.Any(r => r.Open))
        {
            parts.Add(new Markup($"[grey]{ExportOpenNote}[/]"));
        }

        AddSkipped(parts, report);
        return new CommandResult(parts.Count == 1 ? parts[0] : new Rows(parts));
    }

    /// <summary>The placeholder in the input box while timesheet asks whether to replace an existing sheet.</summary>
    internal const string TimesheetPlaceholder = "yes replaces · anything else keeps";

    private const string TimesheetName = "timesheet";
    private const string TimesheetUsage = "Use [bold]timesheet <yyyy-MM> <folder>[/].";

    // Writes a month's printable HTML timesheet into an existing folder the user names. Reads the data folder
    // only. A new file is created exclusively; an existing regular file is replaced only after the session asks
    // (AskReplaceTimesheet), through a temp file and a move. A link, directory or other entry at the name is refused.
    private CommandResult Timesheet(string argument)
    {
        const string Name = TimesheetName;
        string rest = argument.Trim();
        int split = rest.IndexOfAny([' ', '\t']);
        if (split < 0)
        {
            return Hint($"{Name}: say the month and the folder. {TimesheetUsage}");
        }

        string typedMonth = rest[..split];
        string typedFolder = rest[split..].Trim();
        if (!TryParseMonth(typedMonth, out int year, out int month))
        {
            return Hint($"{Name}: [bold]{Shown(typedMonth)}[/] is not a month as [bold]yyyy-MM[/]. {TimesheetUsage}");
        }

        string folder = ExpandFolder(typedFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string shownFolder = Shown(folder);
        if (!Path.IsPathFullyQualified(folder))
        {
            return Hint($"{Name}: [bold]{shownFolder}[/] is not an absolute path.");
        }

        if (!Directory.Exists(folder))
        {
            return File.Exists(folder)
                ? Hint($"{Name}: [bold]{shownFolder}[/] is a file, not a folder.")
                : Hint($"{Name}: the folder [bold]{shownFolder}[/] does not exist. Nothing was created.");
        }

        string path = Path.GetFullPath(Path.Combine(folder, TimesheetHtml.FileName(year, month)));
        string shownPath = Shown(path);
        FileKindResult kind = FileKind.OfEntry(path);
        if (kind == FileKindResult.Other)
        {
            return Hint($"{Name}: [bold]{shownPath}[/] is a link, a folder or another special file. Nothing was written.");
        }

        if (kind == FileKindResult.Regular && oneShot)
        {
            return Hint($"{Name}: [bold]{shownPath}[/] already exists. Run [bold]timesheet[/] in the session to replace it. Nothing was written.");
        }

        SettingValues? loaded = LoadSettings(out SettingValues values) is null ? values : null;
        TimeSpan target = DailyTarget(loaded);
        string country = HolidaySetting(loaded, SettingsRegistry.HolidayCountryName);
        string state = HolidaySetting(loaded, SettingsRegistry.HolidayStateName);
        Timesheet sheet;
        try
        {
            sheet = Times.Timesheet.Calculate(Store, year, month, target, day => PublicHolidays.NameOf(day, country, state));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Shown(ex.Message)}");
        }

        byte[] bytes = TimesheetHtml.ToBytes(TimesheetHtml.Format(sheet, time.GetLocalNow().DateTime));
        TimesheetRun run = new TimesheetRun(path, bytes, TimesheetHtml.MonthName(year, month), sheet.SkippedFiles);
        if (kind == FileKindResult.Regular)
        {
            pendingTimesheet = run;
            return CommandResult.None;
        }

        return WriteNewTimesheet(run);
    }

    /// <summary>True if <paramref name="text"/> is exactly <c>yyyy-MM</c> in ASCII digits, year 0001-9999 and month 01-12.</summary>
    internal static bool TryParseMonth(string text, out int year, out int month)
    {
        year = 0;
        month = 0;
        if (text.Length != 7 || text[4] != '-')
        {
            return false;
        }

        for (int i = 0; i < 7; i++)
        {
            if (i != 4 && !char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }

        int parsedYear = int.Parse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture);
        int parsedMonth = int.Parse(text.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        if (parsedYear < 1 || parsedMonth < 1 || parsedMonth > 12)
        {
            return false;
        }

        year = parsedYear;
        month = parsedMonth;
        return true;
    }

    // Creates the sheet's file exclusively (never over a file or through a link). A failed write deletes it.
    private CommandResult WriteNewTimesheet(TimesheetRun run)
    {
        const string Name = TimesheetName;
        string shownPath = Shown(run.Path);
        bool created = false;
        try
        {
            // CreateNew is O_CREAT | O_EXCL: it never overwrites a file or follows a link at the name.
            using (FileStream stream = new FileStream(run.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(run.Bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!created)
            {
                return FileKind.OfEntry(run.Path) == FileKindResult.Missing
                    ? Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}")
                    : Hint($"{Name}: [bold]{shownPath}[/] appeared meanwhile. Nothing was written.");
            }

            return DeleteFailedTimesheet(run.Path, shownPath, ex);
        }

        return TimesheetSaved(run);
    }

    // Asks in the input box whether to replace the existing sheet. Only yes or y replaces it; anything else or
    // Esc keeps it. Returns null if the input ended.
    private CommandResult? AskReplaceTimesheet(LineEditor editor, TimesheetRun run)
    {
        framePlaceholder = TimesheetPlaceholder;
        try
        {
            string shownPath = Shown(run.Path);
            Draw(null, new Markup($"[grey]{shownPath} already exists. Replace it? Type yes to replace.[/]"), false);
            PlaceCursor();
            int width = console.Profile.Width;
            string? typed = editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out bool cancelled,
                ShowPasteCut, resized: Resize, hidden: TooSmall);
            if (typed is null)
            {
                return null;
            }

            string answer = typed.Trim();
            bool yes = !cancelled && (string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase));
            if (!yes)
            {
                return new CommandResult(new Markup($"[grey]Kept {shownPath}. Nothing was written.[/]"));
            }

            return ReplaceTimesheet(run);
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    // Writes the sheet to a new temp file in the same folder, then moves it over the target. rename(2) replaces
    // the entry at the name itself and never follows a link there. A failure deletes the temp file.
    private CommandResult ReplaceTimesheet(TimesheetRun run)
    {
        const string Name = TimesheetName;
        string shownPath = Shown(run.Path);
        // Advisory only: the entry can still change before the move, which is harmless because rename(2) replaces
        // the name itself (never writing through a link), and a directory there makes the move fail.
        if (FileKind.OfEntry(run.Path) != FileKindResult.Regular)
        {
            return Hint($"{Name}: [bold]{shownPath}[/] changed meanwhile. Nothing was written.");
        }

        string folder = Path.GetDirectoryName(run.Path)!;
        string temp = Path.Combine(folder, "." + Path.GetFileName(run.Path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(run.Bytes);
            }

            File.Move(temp, run.Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!created)
            {
                return Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}");
            }

            return DeleteFailedTimesheet(temp, shownPath, ex);
        }

        return TimesheetSaved(run);
    }

    // Removes a partial or temp file after a failed write and gives the red hint.
    private static CommandResult DeleteFailedTimesheet(string written, string shownPath, Exception failure)
    {
        try
        {
            File.Delete(written);
        }
        catch (Exception deleteFailed) when (deleteFailed is IOException or UnauthorizedAccessException)
        {
            return Hint($"{TimesheetName}: could not write [bold]{shownPath}[/] and could not remove the partial file. {Shown(failure.Message)}");
        }

        return Hint($"{TimesheetName}: could not write [bold]{shownPath}[/]. {Shown(failure.Message)}");
    }

    private static CommandResult TimesheetSaved(TimesheetRun run)
    {
        List<IRenderable> parts =
        [
            new Markup($"Saved the timesheet for [steelblue1]{Markup.Escape(run.MonthName)}[/] to [steelblue1]{Shown(run.Path)}[/]"),
        ];
        AddSkippedFiles(parts, run.SkippedFiles);
        return new CommandResult(parts.Count == 1 ? parts[0] : new Rows(parts));
    }

    // What timesheet keeps while the loop asks whether to replace the existing file.
    private sealed class TimesheetRun
    {
        public TimesheetRun(string path, byte[] bytes, string monthName, int skippedFiles)
        {
            Path = path;
            Bytes = bytes;
            MonthName = monthName;
            SkippedFiles = skippedFiles;
        }

        public string Path { get; }

        public byte[] Bytes { get; }

        public string MonthName { get; }

        public int SkippedFiles { get; }
    }

    // Zips every day file and projects.json into a new file in an existing folder outside the data
    // folder. Never overwrites: the file is created exclusively, and a failed write leaves no file.
    // Reads the data folder only, and creates nothing but the one file in the target folder.
    private CommandResult Backup(string argument)
    {
        const string Name = "backup";
        string typedFolder = argument.Trim();
        if (typedFolder.Length == 0)
        {
            return Hint($"{Name}: say the folder. Use [bold]backup <folder>[/].");
        }

        string folder = ExpandFolder(typedFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string shownFolder = Shown(folder);
        if (!Path.IsPathFullyQualified(folder))
        {
            return Hint($"{Name}: [bold]{shownFolder}[/] is not an absolute path.");
        }

        if (!Directory.Exists(folder))
        {
            return File.Exists(folder)
                ? Hint($"{Name}: [bold]{shownFolder}[/] is a file, not a folder.")
                : Hint($"{Name}: the folder [bold]{shownFolder}[/] does not exist. Nothing was created.");
        }

        if (DataBackup.IsInside(folder, Store.Folder))
        {
            return Hint($"{Name}: choose a folder outside the data folder.");
        }

        // The zip is built in memory first, so nothing is created when there is nothing to back up.
        BackupCounts counts;
        byte[] bytes;
        try
        {
            using MemoryStream buffer = new MemoryStream();
            counts = DataBackup.Write(Store, buffer);
            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Shown(ex.Message)}");
        }

        if (counts.Written == 0)
        {
            List<IRenderable> empty = [new Markup("[grey]Nothing to back up. No file was written.[/]")];
            AddSkippedFiles(empty, counts.Skipped);
            return new CommandResult(empty.Count == 1 ? empty[0] : new Rows(empty));
        }

        // Not GetFullPath: the OS resolves a ".." the same way IsInside did.
        string path = Path.Combine(folder, DataBackup.FileName(time.GetLocalNow().DateTime));
        string shownPath = Shown(path);
        if (TargetExists(path))
        {
            return Hint($"{Name}: [bold]{shownPath}[/] already exists. Move or delete it first.");
        }

        bool created = false;
        try
        {
            // OpenExportFile uses CreateNew (O_CREAT | O_EXCL): it never overwrites a file or follows a
            // link at the name, and on Unix it creates the zip owner-only (0600).
            using (Stream stream = exportStream(path))
            {
                created = true;
                stream.Write(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!created)
            {
                if (TargetExists(path))
                {
                    return Hint($"{Name}: [bold]{shownPath}[/] already exists. Move or delete it first.");
                }

                return Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}");
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception deleteFailed) when (deleteFailed is IOException or UnauthorizedAccessException)
            {
                return Hint($"{Name}: could not write [bold]{shownPath}[/] and could not remove the partial file. {Shown(ex.Message)}");
            }

            return Hint($"{Name}: could not write [bold]{shownPath}[/]. {Shown(ex.Message)}");
        }

        string dayFiles = counts.DayFiles == 1 ? "day file" : "day files";
        string projects = counts.Projects ? " and projects.json" : string.Empty;
        List<IRenderable> parts =
        [
            new Markup($"Backed up [steelblue1]{counts.DayFiles.ToString(CultureInfo.InvariantCulture)}[/] {dayFiles}{projects} to [steelblue1]{shownPath}[/]"),
        ];
        AddSkippedFiles(parts, counts.Skipped);
        return new CommandResult(parts.Count == 1 ? parts[0] : new Rows(parts));
    }

    // Adds the yellow line when the backup left files out (day files or projects.json).
    private static void AddSkippedFiles(List<IRenderable> parts, int skipped)
    {
        if (skipped > 0)
        {
            string files = skipped == 1 ? "file" : "files";
            parts.Add(new Markup($"[yellow]! {skipped.ToString(CultureInfo.InvariantCulture)} {files} skipped[/]"));
        }
    }

    /// <summary>The placeholder in the input box while import asks whether to replace a day.</summary>
    internal const string ImportPlaceholder = "yes replaces · anything else keeps · Esc keeps the rest";

    /// <summary>The most skipped names import lists before <c>… and N more</c>.</summary>
    internal const int MaxSkippedNames = OldDataImport.MaxSkippedNames;

    /// <summary>
    /// The most yellow problem and warning lines import shows (problems first, then warnings) before <c>… and N more</c>.
    /// </summary>
    internal const int MaxImportLines = 20;

    // Reads every old-format day file at the top of a folder outside the data folder and writes each day
    // that has no file yet. A day already there with the same entries is left alone; one that differs is
    // asked about in the loop (AskImportConflicts). The source folder is only listed and read.
    private CommandResult Import(string argument)
    {
        const string Name = "import";
        string typedFolder = argument.Trim();
        if (typedFolder.Length == 0)
        {
            return Hint($"{Name}: say the folder. Use [bold]import <folder>[/].");
        }

        string folder = ExpandFolder(typedFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string shownFolder = Shown(folder);
        if (!Path.IsPathFullyQualified(folder))
        {
            return Hint($"{Name}: [bold]{shownFolder}[/] is not an absolute path.");
        }

        if (!Directory.Exists(folder))
        {
            return File.Exists(folder)
                ? Hint($"{Name}: [bold]{shownFolder}[/] is a file, not a folder.")
                : Hint($"{Name}: the folder [bold]{shownFolder}[/] does not exist.");
        }

        if (DataBackup.IsInside(folder, Store.Folder))
        {
            return Hint($"{Name}: choose a folder outside the data folder.");
        }

        ImportScan scan;
        try
        {
            scan = OldDataImport.Scan(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the folder [bold]{shownFolder}[/] cannot be listed: {Shown(ex.Message)}");
        }

        ImportRun run = new ImportRun(shownFolder, scan);
        foreach (ImportCandidate candidate in scan.Candidates)
        {
            ImportRead read = OldDataImport.Read(candidate.Path);
            ImportParse? parsed = read.Bytes is { } bytes ? OldDataImport.Parse(candidate.Day, bytes) : null;
            string? error = read.Error ?? parsed?.Error;
            if (error is not null || parsed?.Record is not { } record)
            {
                run.Problems.Add($"! {Shown(candidate.Name)}: {Markup.Escape(error ?? "cannot be read")}");
                continue;
            }

            run.Warnings.AddRange(parsed.Warnings.Select(ImportWarningLine));
            PlaceImported(run, candidate.Day, record);
        }

        if (run.Conflicts.Count > 0)
        {
            pendingImport = run;
            return CommandResult.None;
        }

        return ImportResult(run);
    }

    // Writes a day that has no file, counts one that is already there, and queues one that differs. A replaced day
    // keeps the existing day's balance corrections (in their order): the old tool's files never hold any.
    private void PlaceImported(ImportRun run, DateOnly day, DayRecord imported)
    {
        DayRecord existing;
        DayStamp stamp;
        try
        {
            (existing, stamp) = Store.LoadWithStamp(day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            run.Kept++;
            run.Problems.Add($"! {ReportDate(day)}: existing day file cannot be read, kept");
            return;
        }

        if (stamp.IsMissing)
        {
            SaveImported(run, day, imported, stamp, "a day file appeared meanwhile, not written");
            return;
        }

        DayRecord record = new DayRecord(imported.Entries, imported.Absence, existing.Corrections, imported.Workplace);

        if (existing.Equals(record))
        {
            run.AlreadyThere++;
            return;
        }

        run.Conflicts.Add(new ImportConflict(day, record, stamp));
    }

    // Saves over exactly the file the stamp was taken from (or none); a change on disk writes nothing.
    private void SaveImported(ImportRun run, DateOnly day, DayRecord record, DayStamp stamp, string changed)
    {
        try
        {
            Store.Save(day, record, stamp);
            run.Imported++;
        }
        catch (DayFileChangedException)
        {
            run.Problems.Add($"! {ReportDate(day)}: {changed}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            run.Problems.Add($"! {ReportDate(day)}: could not be written: {Shown(ex.Message)}");
        }
    }

    // Asks about each differing day in date order, in the input box. Only yes or y replaces; Esc keeps this
    // day and every later one. Returns null if the input ended.
    private CommandResult? AskImportConflicts(LineEditor editor, ImportRun run)
    {
        framePlaceholder = ImportPlaceholder;
        try
        {
            for (int i = 0; i < run.Conflicts.Count; i++)
            {
                ImportConflict conflict = run.Conflicts[i];
                string date = ReportDate(conflict.Day);
                Draw(null, new Markup($"[grey]{date} already has a different day. Replace it with the imported one?{KeptCorrections(conflict.Record.Corrections.Count)} Type yes to replace.[/]"), false);
                PlaceCursor();
                int width = console.Profile.Width;
                string? typed = editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out bool cancelled,
                    ShowPasteCut, resized: Resize, hidden: TooSmall);
                if (typed is null)
                {
                    return null;
                }

                if (cancelled)
                {
                    run.Kept += run.Conflicts.Count - i;
                    break;
                }

                string answer = typed.Trim();
                if (string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase))
                {
                    SaveImported(run, conflict.Day, conflict.Record, conflict.Stamp, "the day file changed on disk, not written");
                }
                else
                {
                    run.Kept++;
                }
            }

            return ImportResult(run);
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    // The sentence the replace question adds for the corrections a replaced day keeps; empty when there are none.
    private static string KeptCorrections(int count) => count switch
    {
        0 => "",
        1 => " Its 1 balance correction is kept.",
        _ => $" Its {count.ToString(CultureInfo.InvariantCulture)} balance corrections are kept.",
    };

    // The summary: the imported count, the grey counts, the yellow problems and warnings, then the skipped names.
    private static CommandResult ImportResult(ImportRun run)
    {
        List<IRenderable> parts = [];
        if (run.Scan.Candidates.Count == 0)
        {
            parts.Add(new Markup($"[grey]No day files to import in {run.ShownFolder}. Nothing was written.[/]"));
        }
        else
        {
            string days = run.Imported == 1 ? "day" : "days";
            parts.Add(new Markup($"Imported [steelblue1]{run.Imported.ToString(CultureInfo.InvariantCulture)}[/] {days} from {run.ShownFolder}"));
            parts.Add(new Markup($"[grey]{run.AlreadyThere.ToString(CultureInfo.InvariantCulture)} already there · " +
                $"{run.Kept.ToString(CultureInfo.InvariantCulture)} kept[/]"));
        }

        int lineCount = run.Problems.Count + run.Warnings.Count;
        foreach (string line in run.Problems.Concat(run.Warnings).Take(MaxImportLines))
        {
            parts.Add(new Markup($"[yellow]{line}[/]"));
        }

        if (lineCount > MaxImportLines)
        {
            parts.Add(new Markup($"[grey]… and {(lineCount - MaxImportLines).ToString(CultureInfo.InvariantCulture)} more[/]"));
        }

        IReadOnlyList<string> skipped = run.Scan.Skipped;
        int skippedCount = run.Scan.SkippedCount;
        if (skippedCount > 0)
        {
            string names = string.Join(", ", skipped.Take(MaxSkippedNames).Select(Shown));
            parts.Add(new Markup($"[grey]Skipped (not a day file): {names}[/]"));
            int shown = Math.Min(skipped.Count, MaxSkippedNames);
            if (skippedCount > shown)
            {
                parts.Add(new Markup($"[grey]… and {(skippedCount - shown).ToString(CultureInfo.InvariantCulture)} more[/]"));
            }
        }

        return new CommandResult(new Rows(parts), hideQuicklist: true);
    }

    // ! <date> <HH:mm> <title>: UsedTime <h:mm> but the entries give <h:mm> (or: is not a time).
    private static string ImportWarningLine(ImportWarning warning)
    {
        string at = $"! {ReportDate(warning.Day)} {warning.Time.ToString("HH:mm", CultureInfo.InvariantCulture)} {Shown(warning.Title)}";
        return warning.Stated is { } stated
            ? $"{at}: UsedTime {OldDataImport.Duration(stated)} but the entries give {OldDataImport.Duration(warning.Actual)}"
            : $"{at}: UsedTime is not a time";
    }

    // One import's state between the command and the questions in the loop. Lines are markup, already escaped.
    private sealed class ImportRun
    {
        public ImportRun(string shownFolder, ImportScan scan)
        {
            ShownFolder = shownFolder;
            Scan = scan;
        }

        public string ShownFolder { get; }

        public ImportScan Scan { get; }

        public int Imported { get; set; }

        public int AlreadyThere { get; set; }

        public int Kept { get; set; }

        public List<string> Problems { get; } = [];

        public List<string> Warnings { get; } = [];

        public List<ImportConflict> Conflicts { get; } = [];
    }

    private sealed record ImportConflict
    {
        public ImportConflict(DateOnly day, DayRecord record, DayStamp stamp)
        {
            Day = day;
            Record = record;
            Stamp = stamp;
        }

        public DateOnly Day { get; }

        public DayRecord Record { get; }

        public DayStamp Stamp { get; }
    }

    /// <summary>The grey question eod asks in the session when no <c>--plan</c> was given.</summary>
    internal const string PlanPrompt = "Plan for tomorrow (one line, Enter or Esc skips)";

    /// <summary>The placeholder in the input box while eod asks for the plan.</summary>
    internal const string PlanPlaceholder = "one line for tomorrow · Enter or Esc skips";

    /// <summary>The most Context todos eod lists before <c>… and N more</c>.</summary>
    internal const int MaxTodoRows = 10;

    private const string EndOfDayName = "eod";
    private const string PlanFlag = "--plan";
    private const string EndOfDayUsage = "Use [bold]eod [[time]] [[--plan <text>]][/].";

    // Ends today: books the leaving (unless the day already ends in one), shows today's summary and Context's open
    // todos, then saves a plan for tomorrow to Context and shows a stand-up draft. In the session without --plan the
    // loop asks for the plan first (AskPlan). Only a refused booking is an error; Context problems are yellow lines.
    private CommandResult EndOfDay(string argument)
    {
        (DateOnly today, TimeOnly now) = Today();
        if (dayView.Current != today)
        {
            return Hint($"{EndOfDayName} works on today. Type [bold]today[/] first.");
        }

        string? timeText = null;
        string? plan = null;
        string rest = argument;
        while (true)
        {
            (string token, string after) = SplitToken(rest);
            if (token.Length == 0)
            {
                break;
            }

            if (string.Equals(token, PlanFlag, StringComparison.Ordinal))
            {
                plan = after.Trim();
                break;
            }

            if (timeText is not null)
            {
                return Hint($"{EndOfDayName}: give at most one time. {EndOfDayUsage}");
            }

            timeText = token;
            rest = after;
        }

        TimeOnly at = now;
        if (timeText is not null && !TryParseTime(EndOfDayName, timeText, out at, out CommandResult notATime))
        {
            return notATime;
        }

        DayRecord current;
        try
        {
            (current, _) = LoadForWrite(today);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(EndOfDayName, today);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{EndOfDayName}: {Markup.Escape(ex.Message)} Nothing was booked.");
        }

        if (current.Absence is { } absence)
        {
            return Hint($"{EndOfDayName}: this day is marked as absence ({DayView.AbsenceLabel(absence)}). " +
                "Use [bold]absence clear[/] first. Nothing was booked.");
        }

        if (!current.Entries.Any(e => e.Kind == EntryKind.Arrival))
        {
            return Hint($"{EndOfDayName}: there is no arrival today. Book it first with [bold]arrive[/]. Nothing was booked.");
        }

        List<IRenderable> parts = [];
        if (current.Entries[^1].Kind == EntryKind.Leaving)
        {
            string booked = current.Entries[^1].Time.ToString("HH:mm", CultureInfo.InvariantCulture);
            parts.Add(new Markup($"[grey]Leaving already booked at {booked}.[/]"));
        }
        else
        {
            CommandResult saved = Save(EndOfDayName, new DayEntry(EntryKind.Leaving, at));
            if (saved.Failed)
            {
                return saved;
            }
        }

        DayRecord record;
        try
        {
            record = Store.Load(today);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{EndOfDayName}: {Markup.Escape(ex.Message)}");
        }

        IReadOnlyList<CheckpointGroup> groups = CheckpointSummary.Calculate(record, isToday: true, now);
        parts.Add(groups.Count == 0 ? new Markup("[grey]No checkpoints on this day.[/]") : SummaryView(today, groups));

        bool context = false;
        if (contextCli is not null)
        {
            // The todos run can block for up to 10 s: say so first (the next redraw clears the line).
            console.MarkupLine("[grey]Reading Context todos…[/]");
        }

        if (contextCli?.Run(["todos", "--json"]) is { } todos)
        {
            context = true;
            parts.Add(TodosView(todos));
        }

        EndOfDayRun run = new EndOfDayRun(parts, groups, LoadProjectsOrNull(), today.AddDays(1), context);
        if (plan is null && !oneShot)
        {
            pendingPlan = run;
            return CommandResult.None;
        }

        return FinishEndOfDay(run, plan);
    }

    // Asks for the plan in the input box, below what eod has shown so far. The answer never enters the history;
    // Esc or an empty line means no plan. Returns null if the input ended.
    private CommandResult? AskPlan(LineEditor editor, EndOfDayRun run)
    {
        framePlaceholder = PlanPlaceholder;
        try
        {
            Draw(new Rows(run.Parts), new Markup($"[grey]{PlanPrompt}[/]"), true);
            PlaceCursor();
            int width = console.Profile.Width;
            string? typed = editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out bool cancelled,
                ShowPasteCut, resized: Resize, hidden: TooSmall);
            if (typed is null)
            {
                return null;
            }

            string answer = cancelled ? string.Empty : typed.Trim();
            return FinishEndOfDay(run, answer.Length == 0 ? null : answer);
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    // Checks the plan, saves a valid one to Context (when it is there) and adds the stand-up draft. An invalid plan
    // is a red hint, but the result is no error: the leaving stays booked.
    private CommandResult FinishEndOfDay(EndOfDayRun run, string? plan)
    {
        List<IRenderable> parts = [.. run.Parts];
        IRenderable? hint = null;
        string? kept = null;
        if (plan is not null)
        {
            if (PlanProblem(plan) is { } problem)
            {
                hint = new Markup($"[red]{EndOfDayName}: {problem} No plan was saved.[/]");
            }
            else
            {
                kept = plan;
            }
        }

        if (kept is not null && run.Context && contextCli is not null)
        {
            ContextRun? saved = contextCli.Run(["capture", $"Plan for {ReportDate(run.Tomorrow)}: {kept}"]);
            if (saved is not null)
            {
                parts.Add(saved.Succeeded
                    ? new Markup("[grey]Plan saved to Context.[/]")
                    : new Markup("[yellow]! Could not save the plan to Context.[/]"));
            }
        }

        parts.AddRange(StandupDraft(run.Groups, run.Projects, kept));
        return new CommandResult(new Rows(parts), hint: hint, hideQuicklist: true);
    }

    // Why a plan is not valid (escaped markup), or null when it passes ProjectList.IsValidTitle.
    private static string? PlanProblem(string plan)
    {
        if (ProjectList.IsValidTitle(plan))
        {
            return null;
        }

        if (plan.Trim().Length == 0)
        {
            return $"say the plan after [bold]{PlanFlag}[/].";
        }

        if (plan.Length > ProjectList.MaxTitleLength)
        {
            return $"the plan is longer than {ProjectList.MaxTitleLength.ToString(CultureInfo.InvariantCulture)} characters.";
        }

        if (ProjectList.HasControlCharacters(plan))
        {
            return $"the plan must not contain control characters. {RetypeHiddenCharacters}";
        }

        return $"the plan must not contain invisible formatting or broken characters. {RetypeHiddenCharacters}";
    }

    /// <summary>
    /// What Context's <c>todos --json</c> run shows: a <c>Todos</c> table of at most <see cref="MaxTodoRows"/> rows
    /// then a grey <c>… and N more</c>, a grey note for no todos, or one yellow line when the run failed, timed out
    /// or gave JSON that does not parse. Every Context text is cleaned and escaped.
    /// </summary>
    internal static IRenderable TodosView(ContextRun run)
    {
        IReadOnlyList<ContextTodo>? todos = run.Succeeded ? ContextTodos.Parse(run.Stdout) : null;
        if (todos is null)
        {
            return new Markup("[yellow]! Could not read todos from Context.[/]");
        }

        if (todos.Count == 0)
        {
            return new Markup("[grey]No open todos in Context.[/]");
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .Title("Todos", new Style(Color.Grey))
            .AddColumn("[grey]Due[/]")
            .AddColumn("[grey]Todo[/]")
            .AddColumn("[grey]Note[/]");
        foreach (ContextTodo todo in todos.Take(MaxTodoRows))
        {
            string due = todo.Due is { } date
                ? ReportDate(date) + (todo.Time is { } at ? " " + at.ToString("HH:mm", CultureInfo.InvariantCulture) : string.Empty)
                : "-";
            table.AddRow(new Markup(Markup.Escape(due)), new Markup(Shown(todo.Text)), new Markup(Shown(todo.Note ?? string.Empty)));
        }

        if (todos.Count > MaxTodoRows)
        {
            return new Rows(table,
                new Markup($"[grey]… and {(todos.Count - MaxTodoRows).ToString(CultureInfo.InvariantCulture)} more[/]"));
        }

        return table;
    }

    /// <summary>
    /// The stand-up draft as plain lines with no markup: <c>Stand-up</c>, <c>Yesterday:</c>, one
    /// <c>- &lt;title&gt; (H:mm)</c> per group (or <c>- No checkpoints booked.</c>), <c>Today:</c> and
    /// <c>- &lt;plan&gt;</c> (or <c>- (no plan)</c>). A work-item group is <c>#&lt;n&gt; &lt;title&gt;</c>, its
    /// quicklist title from <paramref name="projects"/> or else its names; a name group is its name.
    /// </summary>
    internal static IReadOnlyList<IRenderable> StandupDraft(IReadOnlyList<CheckpointGroup> groups, ProjectList? projects, string? plan)
    {
        List<IRenderable> lines = [new Text("Stand-up"), new Text("Yesterday:")];
        foreach (CheckpointGroup group in groups)
        {
            string names = string.Join(", ", group.Names);
            string title = names;
            if (group.WorkItem is { } item)
            {
                string? listed = projects?.Projects.FirstOrDefault(p => p.WorkItem == item)?.Title;
                title = "#" + item.ToString(CultureInfo.InvariantCulture) + " " + (listed ?? names);
            }

            lines.Add(new Text($"- {DataFolder.ForDisplay(title)} ({DayView.FormatTimeLeft(group.Total)})"));
        }

        if (groups.Count == 0)
        {
            lines.Add(new Text("- No checkpoints booked."));
        }

        lines.Add(new Text("Today:"));
        lines.Add(new Text("- " + (plan is null ? "(no plan)" : DataFolder.ForDisplay(plan))));
        return lines;
    }

    // What eod has shown and worked out before the plan is known.
    private sealed class EndOfDayRun
    {
        public EndOfDayRun(IReadOnlyList<IRenderable> parts, IReadOnlyList<CheckpointGroup> groups, ProjectList? projects,
            DateOnly tomorrow, bool context)
        {
            Parts = parts;
            Groups = groups;
            Projects = projects;
            Tomorrow = tomorrow;
            Context = context;
        }

        public IReadOnlyList<IRenderable> Parts { get; }

        public IReadOnlyList<CheckpointGroup> Groups { get; }

        public ProjectList? Projects { get; }

        public DateOnly Tomorrow { get; }

        // True when Context answered the todos run, so it is installed and the plan can be saved there.
        public bool Context { get; }
    }

    private const string MeetingsName = "meetings";

    /// <summary>The grey question meetings asks in the session when it offers at least one meeting.</summary>
    internal const string MeetingsPrompt = "Type the numbers to book (e.g. 1 3) or all. Esc books none.";

    /// <summary>The placeholder in the input box while meetings asks which to book.</summary>
    internal const string MeetingsPlaceholder = "numbers or all · Esc books none";

    /// <summary>The red line when Context is not there.</summary>
    internal const string MeetingsNoContext = "meetings: Context is not installed. Nothing was booked.";

    /// <summary>The red line when Context did not answer in time.</summary>
    internal const string MeetingsTimedOut = "meetings: Context did not answer in time. Nothing was booked.";

    /// <summary>The red line when Context's answer is not its calendar contract.</summary>
    internal const string MeetingsNotUnderstood = "meetings: Context's calendar could not be read. Nothing was booked.";

    /// <summary>The plain line a one-shot ends with when it offers meetings.</summary>
    internal const string MeetingsOneShotNote = "Run meetings in Times to choose which to book.";

    // Lists today's calendar meetings from Context (context current --json) as checkpoints to book. Nothing is booked here:
    // in the session the loop then asks which to book (AskMeetings); a one-shot only lists them. Context's output is never shown.
    private CommandResult Meetings()
    {
        (DateOnly today, _) = Today();
        if (contextCli?.Run(["current", "--json"]) is not { } run)
        {
            return Hint(MeetingsNoContext);
        }

        if (run.TimedOut)
        {
            return Hint(MeetingsTimedOut);
        }

        // An exit code other than 0 is fine as long as the output is the contract.
        if (CalendarMeetings.Parse(run.Stdout) is not { } appointments)
        {
            return Hint(MeetingsNotUnderstood);
        }

        DayRecord record;
        DayStamp stamp;
        try
        {
            (record, stamp) = LoadForWrite(today);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(MeetingsName, today);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{MeetingsName}: {Markup.Escape(ex.Message)} Nothing was booked.");
        }

        ProjectList? projects;
        bool projectsUnreadable = false;
        try
        {
            projects = projectStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            projects = null;
            projectsUnreadable = true;
        }

        IReadOnlyList<MeetingRow> rows = CalendarMeetings.Offer(appointments, today, projects, record);
        List<IRenderable> parts = [.. MeetingsView(rows)];
        if (projectsUnreadable)
        {
            parts.Add(new Markup("[yellow]! projects.json cannot be read, so no meeting gets a project.[/]"));
        }

        List<MeetingRow> offered = rows.Where(r => r.Status == MeetingStatus.Offered).ToList();
        if (offered.Count == 0)
        {
            parts.Add(new Markup("[grey]No meetings to book today.[/]"));
            return new CommandResult(new Rows(parts), hideQuicklist: true);
        }

        if (oneShot)
        {
            parts.Add(new Text(MeetingsOneShotNote));
            return new CommandResult(new Rows(parts));
        }

        pendingMeetings = new MeetingsRun(parts, offered, today, stamp);
        return CommandResult.None;
    }

    /// <summary>
    /// The meetings list: a <c>Meetings today</c> table of the offered (numbered) and already booked (grey, no number) rows,
    /// then one yellow line per meeting that is not offered, which never holds its title. Every text is escaped.
    /// </summary>
    internal static IReadOnlyList<IRenderable> MeetingsView(IReadOnlyList<MeetingRow> rows)
    {
        List<IRenderable> parts = [];
        List<MeetingRow> listed = rows.Where(r => r.Status != MeetingStatus.NotOffered).ToList();
        if (listed.Count > 0)
        {
            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .Title("Meetings today", new Style(Color.Grey))
                .AddColumn("[grey]#[/]")
                .AddColumn("[grey]Time[/]")
                .AddColumn("[grey]Meeting[/]")
                .AddColumn("[grey]Project[/]");
            foreach (MeetingRow row in listed)
            {
                string at = row.Time.ToString("HH:mm", CultureInfo.InvariantCulture);
                string name = Markup.Escape(row.Name ?? string.Empty);
                string project = row.Project is { } picked
                    ? Markup.Escape($"#{picked.WorkItem.ToString(CultureInfo.InvariantCulture)} {picked.Title}")
                    : string.Empty;
                if (row.Status == MeetingStatus.AlreadyBooked)
                {
                    table.AddRow(new Markup("[grey]–[/]"), new Markup($"[grey]{at}[/]"), new Markup($"[grey]{name} · already booked[/]"),
                        new Markup($"[grey]{project}[/]"));
                }
                else
                {
                    table.AddRow(new Markup($"[steelblue1]{row.Number!.Value.ToString(CultureInfo.InvariantCulture)}[/]"),
                        new Markup($"[steelblue1]{at}[/]"), new Markup(name), new Markup(project));
                }
            }

            parts.Add(table);
        }

        foreach (MeetingRow row in rows.Where(r => r.Status == MeetingStatus.NotOffered))
        {
            string at = row.Time.ToString("HH:mm", CultureInfo.InvariantCulture);
            parts.Add(new Markup($"[yellow]! Meeting at {at} not offered: {Markup.Escape(row.Reason ?? string.Empty)}[/]"));
        }

        return parts;
    }

    // Asks in the input box which meetings to book, below the list. The answer never enters the history; Esc or an empty
    // answer books none. Returns null if the input ended.
    private CommandResult? AskMeetings(LineEditor editor, MeetingsRun run)
    {
        framePlaceholder = MeetingsPlaceholder;
        try
        {
            Draw(new Rows(run.Parts), new Markup($"[grey]{MeetingsPrompt}[/]"), true);
            PlaceCursor();
            int width = console.Profile.Width;
            string? typed = editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out bool cancelled,
                ShowPasteCut, resized: Resize, hidden: TooSmall);
            if (typed is null)
            {
                return null;
            }

            string answer = cancelled ? string.Empty : typed.Trim();
            if (answer.Length == 0)
            {
                return new CommandResult(new Markup("[grey]No meetings were booked.[/]"));
            }

            if (ChooseMeetings(answer, run.Offered.Count, out IReadOnlyList<int> chosen) is { } problem)
            {
                return new CommandResult(new Rows(run.Parts), hint: new Markup($"[red]{MeetingsName}: {problem} Nothing was booked.[/]"),
                    hideQuicklist: true, failed: true);
            }

            return BookMeetings(run, chosen.Select(n => run.Offered[n - 1]).ToList());
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    /// <summary>
    /// Reads the answer to <see cref="MeetingsPrompt"/>: <c>all</c> or <c>a</c> (ASCII, any case) for 1..<paramref name="count"/>,
    /// or numbers separated by spaces or commas (each once, in the order typed). Returns null and the numbers, or the
    /// reason (escaped markup) and none.
    /// </summary>
    internal static string? ChooseMeetings(string answer, int count, out IReadOnlyList<int> chosen)
    {
        chosen = [];
        string[] tokens = answer.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1 && (string.Equals(tokens[0], "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tokens[0], "a", StringComparison.OrdinalIgnoreCase)))
        {
            chosen = Enumerable.Range(1, count).ToList();
            return null;
        }

        const string Usage = "type the numbers of the meetings to book (e.g. [bold]1 3[/]) or [bold]all[/].";
        if (tokens.Length == 0)
        {
            return Usage;
        }

        List<int> numbers = [];
        foreach (string token in tokens)
        {
            if (!token.All(char.IsAsciiDigit))
            {
                return Usage;
            }

            if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 1 || number > count)
            {
                string shown = token.Length > 10 ? token[..10] + "…" : token;
                return $"there is no meeting [bold]{EchoText.Markup(shown)}[/] on the list.";
            }

            if (!numbers.Contains(number))
            {
                numbers.Add(number);
            }
        }

        chosen = numbers;
        return null;
    }

    // Adds the chosen meetings to today's file as checkpoints in one save, checked against the stamp the list was built
    // from and the last redraw. A change on disk, an absence day or a failed write books none of them.
    private CommandResult BookMeetings(MeetingsRun run, IReadOnlyList<MeetingRow> chosen)
    {
        DateOnly day = run.Day;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(MeetingsName, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{MeetingsName}: {Markup.Escape(ex.Message)} Nothing was booked.");
        }

        if (stamp != run.Stamp)
        {
            return ChangedOnDisk(MeetingsName, day);
        }

        if (current.Absence is { } absence)
        {
            return Hint($"{MeetingsName}: this day is marked as absence ({DayView.AbsenceLabel(absence)}). " +
                "Use [bold]absence clear[/] first. Nothing was booked.");
        }

        DayRecord updated = current;
        foreach (MeetingRow row in chosen)
        {
            updated = updated.Add(row.ToEntry());
        }

        try
        {
            Store.Save(day, updated, stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(MeetingsName, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{MeetingsName}: could not save the day. {Markup.Escape(ex.Message)} Nothing was booked.");
        }

        // The day view shows the new checkpoints: meetings always books today.
        dayView.Today();
        return new CommandResult(new Markup($"[grey]Booked {chosen.Count.ToString(CultureInfo.InvariantCulture)} meeting(s).[/]"));
    }

    private sealed class MeetingsRun
    {
        public MeetingsRun(IReadOnlyList<IRenderable> parts, IReadOnlyList<MeetingRow> offered, DateOnly day, DayStamp stamp)
        {
            Parts = parts;
            Offered = offered;
            Day = day;
            Stamp = stamp;
        }

        public IReadOnlyList<IRenderable> Parts { get; }

        // The offered rows in number order: number n is Offered[n - 1].
        public IReadOnlyList<MeetingRow> Offered { get; }

        public DateOnly Day { get; }

        // The day file's stamp when the list was built, so a change before the answer books nothing.
        public DayStamp Stamp { get; }
    }

    // The grey note after an export with an open row; a fixed literal, so no escaping is needed.
    internal const string ExportOpenNote = "A row has an open checkpoint: it has no end on its day and counts no time.";

    // Text for markup through the shared rule in EchoText; internal so a test can check the delegation.
    internal static string Shown(string text) => EchoText.Markup(text);

    // True if anything is at path, a symlink included, even one whose target is missing.
    private static bool TargetExists(string path)
    {
        if (Path.Exists(path))
        {
            return true;
        }

        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Splits the export argument into the two date words and the rest of the line (the folder,
    /// trimmed). False if a date or the folder is missing.
    /// </summary>
    internal static bool SplitExportArgument(string argument, out string first, out string last, out string folder)
    {
        first = string.Empty;
        last = string.Empty;
        folder = string.Empty;
        string rest = argument.TrimStart();
        for (int i = 0; i < 2; i++)
        {
            int end = 0;
            while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
            {
                end++;
            }

            if (end == 0)
            {
                return false;
            }

            if (i == 0)
            {
                first = rest[..end];
            }
            else
            {
                last = rest[..end];
            }

            rest = rest[end..].TrimStart();
        }

        folder = rest.Trim();
        return folder.Length > 0;
    }

    /// <summary>
    /// <paramref name="typed"/> without one pair of surrounding double quotes, with a leading <c>~</c>
    /// (alone, or before <c>/</c> or the platform's separator) replaced by <paramref name="home"/>.
    /// Nothing else is changed; the result may still be relative.
    /// </summary>
    internal static string ExpandFolder(string typed, string home)
    {
        string folder = typed;
        if (folder.Length >= 2 && folder[0] == '"' && folder[^1] == '"')
        {
            folder = folder[1..^1];
        }

        if (folder == "~")
        {
            return home;
        }

        if (folder.Length >= 2 && folder[0] == '~' && (folder[1] == '/' || folder[1] == Path.DirectorySeparatorChar))
        {
            return Path.Combine(home, folder[2..]);
        }

        return folder;
    }

    private static string ReportDate(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The report table captioned with the range, with a <c>Total</c> row, or a grey note if
    /// <paramref name="report"/> has no rows; then the open footnote and the yellow skipped line when
    /// they apply. Titles come from <paramref name="projects"/> (<c>null</c>: none), otherwise the names.
    /// A <paramref name="step"/> above 0 adds <c> · rounded to &lt;n&gt; min</c> to the caption. When
    /// <paramref name="homeOfficeDays"/> is set, the view ends with a grey <c>Home office: N day(s)</c> line.
    /// </summary>
    internal static IRenderable ReportView(
        DateOnly from, DateOnly to, ProjectReport report, ProjectList? projects, int step = 0, int? homeOfficeDays = null)
    {
        List<IRenderable> parts = [];
        if (report.Rows.Count == 0)
        {
            parts.Add(new Markup($"[grey]No checkpoints between {ReportDate(from)} and {ReportDate(to)}.[/]"));
        }
        else
        {
            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn("[grey]Work item[/]")
                .AddColumn("[grey]Title[/]")
                .AddColumn("[grey]Time[/]")
                .AddColumn(new TableColumn("[grey]Hours[/]").RightAligned())
                .Caption($"{ReportDate(from)} – {ReportDate(to)}", new Style(Color.Grey));

            foreach (ReportRow row in report.Rows)
            {
                string workItem = row.WorkItem is { } w ? "#" + w.ToString(CultureInfo.InvariantCulture) : string.Empty;
                string titleText = row.Title(projects);
                string open = row.Open ? " [grey]open[/]" : string.Empty;
                table.AddRow(
                    new Text(workItem),
                    new Markup(Markup.Escape(titleText)),
                    new Markup($"[steelblue1]{DayView.FormatTimeLeft(row.Total)}[/]{open}"),
                    new Markup($"[steelblue1]{FormatHours(row.Total)}[/]"));
            }

            table.AddRow(
                new Markup("[bold]Total[/]"),
                Text.Empty,
                new Markup($"[bold steelblue1]{DayView.FormatTimeLeft(report.Total)}[/]"),
                new Markup($"[bold steelblue1]{FormatHours(report.Total)}[/]"));
            parts.Add(table);
            if (step > 0)
            {
                parts.Add(new Markup($"[grey]Rounded to {step.ToString(CultureInfo.InvariantCulture)} min[/]"));
            }

            if (report.Rows.Any(r => r.Open))
            {
                parts.Add(new Markup($"[grey]{OpenFootnote}[/]"));
            }
        }

        AddSkipped(parts, report);
        if (homeOfficeDays is { } days)
        {
            string unit = days == 1 ? "day" : "days";
            parts.Add(new Markup($"[grey]Home office: {days.ToString(CultureInfo.InvariantCulture)} {unit}[/]"));
        }

        return parts.Count == 1 ? parts[0] : new Rows(parts);
    }

    // Shows every day's checkpoint groups whose names or quicklist title contain the text (ignoring case),
    // one row per day and group, or a grey note if none match. Read-only.
    private CommandResult Find(string argument)
    {
        const string Name = "find";
        string text = argument.Trim();
        if (text.Length == 0)
        {
            return Hint($"{Name}: say what to look for. Use [bold]find <text>[/].");
        }

        ProjectList? projects = LoadProjectsOrNull();
        CheckpointSearch search;
        try
        {
            search = CheckpointSearch.Calculate(Store, projects, text, DateOnly.FromDateTime(time.GetLocalNow().DateTime), Now());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }

        return new CommandResult(FindView(text, search, projects), hideQuicklist: true);
    }

    /// <summary>
    /// The find table (date, work item, title, time) captioned with the match count and the text, or a
    /// grey note if <paramref name="search"/> has no matches; then the open footnote and the yellow
    /// skipped line when they apply. Titles come from <paramref name="projects"/> (<c>null</c>: none),
    /// otherwise the names.
    /// </summary>
    internal static IRenderable FindView(string text, CheckpointSearch search, ProjectList? projects)
    {
        List<IRenderable> parts = [];
        string shown = EchoText.Markup(text);
        if (search.Matches.Count == 0)
        {
            parts.Add(new Markup($"[grey]No checkpoints or projects match \"{shown}\".[/]"));
        }
        else
        {
            string count = search.Matches.Count.ToString(CultureInfo.InvariantCulture);
            string matches = search.Matches.Count == 1 ? "match" : "matches";
            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn("[grey]Date[/]")
                .AddColumn("[grey]Work item[/]")
                .AddColumn("[grey]Title[/]")
                .AddColumn("[grey]Time[/]")
                .Caption($"{count} {matches} for \"{shown}\"", new Style(Color.Grey));

            foreach (SearchMatch match in search.Matches)
            {
                string workItem = match.WorkItem is { } w ? "#" + w.ToString(CultureInfo.InvariantCulture) : string.Empty;
                string open = match.Open ? " [grey]open[/]" : string.Empty;
                table.AddRow(
                    new Text(ReportDate(match.Date)),
                    new Text(workItem),
                    new Markup(Markup.Escape(match.Title(projects))),
                    new Markup($"[steelblue1]{DayView.FormatTimeLeft(match.Total)}[/]{open}"));
            }

            parts.Add(table);
            if (search.Matches.Any(m => m.Open))
            {
                parts.Add(new Markup($"[grey]{OpenFootnote}[/]"));
            }
        }

        AddSkipped(parts, search.SkippedFiles);
        return parts.Count == 1 ? parts[0] : new Rows(parts);
    }

    // Shows the average arrival, leaving and work time per weekday over an inclusive date range, with an
    // All days row, or a grey note if no day in the range holds an arrival. Read-only.
    private CommandResult Statistics(string argument)
    {
        const string Name = "statistics";
        const string Usage = "Use [bold]statistics <from> <to>[/] with dates as [bold]yyyy-MM-dd[/].";
        string[] parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return Hint($"{Name}: say the first and the last day. {Usage}");
        }

        if (ParseRange(Name, Usage, parts[0], parts[1], out DateOnly from, out DateOnly to) is { } hint)
        {
            return hint;
        }

        WeekdayStatistics stats;
        try
        {
            stats = WeekdayStatistics.Calculate(Store, from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }

        return new CommandResult(StatisticsView(from, to, stats), hideQuicklist: true);
    }

    /// <summary>
    /// The weekday statistics table (weekday, days, arrival, leaving, work time) captioned with the range,
    /// with a bold <c>All days</c> row, or a grey note if no day counted; then the yellow skipped line
    /// when files were skipped. A row without a leaving shows a grey <c>–</c> for leaving and work time.
    /// </summary>
    internal static IRenderable StatisticsView(DateOnly from, DateOnly to, WeekdayStatistics stats)
    {
        List<IRenderable> parts = [];
        if (stats.All is not { } all)
        {
            parts.Add(new Markup($"[grey]No working days between {ReportDate(from)} and {ReportDate(to)}.[/]"));
        }
        else
        {
            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn("[grey]Weekday[/]")
                .AddColumn(new TableColumn("[grey]Days[/]").RightAligned())
                .AddColumn(new TableColumn("[grey]Arrival[/]").RightAligned())
                .AddColumn(new TableColumn("[grey]Leaving[/]").RightAligned())
                .AddColumn(new TableColumn("[grey]Work time[/]").RightAligned())
                .Caption($"{ReportDate(from)} – {ReportDate(to)}", new Style(Color.Grey));

            foreach (WeekdayRow row in stats.Rows)
            {
                AddStatisticsRow(table, row.Weekday!.Value.ToString(), row, "steelblue1");
            }

            AddStatisticsRow(table, "[bold]All days[/]", all, "bold steelblue1");
            parts.Add(table);
        }

        AddSkipped(parts, stats.SkippedFiles);
        return parts.Count == 1 ? parts[0] : new Rows(parts);
    }

    // One statistics row; label is markup (a fixed weekday name or the bold All days label).
    private static void AddStatisticsRow(Table table, string label, WeekdayRow row, string style)
    {
        const string Missing = "[grey]–[/]";
        table.AddRow(
            new Markup(label),
            new Markup($"[{style}]{row.Days.ToString(CultureInfo.InvariantCulture)}[/]"),
            new Markup($"[{style}]{row.Arrival.ToString("H:mm", CultureInfo.InvariantCulture)}[/]"),
            new Markup(row.Leaving is { } leaving ? $"[{style}]{leaving.ToString("H:mm", CultureInfo.InvariantCulture)}[/]" : Missing),
            new Markup(row.WorkTime is { } work ? $"[{style}]{DayView.FormatTimeLeft(work)}[/]" : Missing));
    }

    // Adds the yellow skipped line when the report skipped unreadable day files.
    private static void AddSkipped(List<IRenderable> parts, ProjectReport report) => AddSkipped(parts, report.SkippedFiles);

    // Adds the yellow skipped line when skipped unreadable day files were counted.
    private static void AddSkipped(List<IRenderable> parts, int skippedFiles)
    {
        if (skippedFiles > 0)
        {
            string files = skippedFiles == 1 ? "day file" : "day files";
            parts.Add(new Markup($"[yellow]! {skippedFiles.ToString(CultureInfo.InvariantCulture)} {files} skipped[/]"));
        }
    }

    // Shows this calendar year's vacation allowance, the vacation days taken and planned, and what is left.
    // The year is today's (from the clock), never the shown day's. Read-only: writes no day file and no settings.json.
    private CommandResult Vacation()
    {
        DateOnly today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        VacationAllowance allowance;
        try
        {
            allowance = VacationAllowance.Calculate(Store, today.Year, today);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"vacation: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }

        return new CommandResult(VacationView(today.Year, VacationDays(), allowance), hideQuicklist: true);
    }

    /// <summary>
    /// The vacation table captioned <c>Vacation &lt;year&gt;</c> with the rows <c>Allowance</c>, <c>Taken</c>,
    /// <c>Planned</c> and <c>Left</c> (allowance minus taken minus planned, negative when over), then a yellow
    /// line when the allowance is exceeded and the yellow skipped line when files were skipped.
    /// </summary>
    internal static IRenderable VacationView(int year, int days, VacationAllowance allowance)
    {
        int left = days - allowance.Taken - allowance.Planned;
        Table table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn("[grey]Vacation[/]")
            .AddColumn(new TableColumn("[grey]Days[/]").RightAligned())
            .Caption($"Vacation {year.ToString(CultureInfo.InvariantCulture)}", new Style(Color.Grey));
        AddVacationRow(table, "Allowance", days, "steelblue1");
        AddVacationRow(table, "Taken", allowance.Taken, "steelblue1");
        AddVacationRow(table, "Planned", allowance.Planned, "steelblue1");
        AddVacationRow(table, "[bold]Left[/]", left, left < 0 ? "bold yellow" : "bold steelblue1");

        List<IRenderable> parts = [table];
        if (left < 0)
        {
            int over = -left;
            string unit = over == 1 ? "day" : "days";
            parts.Add(new Markup($"[yellow]! {over.ToString(CultureInfo.InvariantCulture)} {unit} over your allowance[/]"));
        }

        AddSkippedFiles(parts, allowance.SkippedFiles);
        return parts.Count == 1 ? parts[0] : new Rows(parts);
    }

    // One vacation row; label is fixed markup, the value a whole number in invariant culture.
    private static void AddVacationRow(Table table, string label, int value, string style) =>
        table.AddRow(new Markup(label), new Markup($"[{style}]{value.ToString(CultureInfo.InvariantCulture)}[/]"));

    /// <summary>Whole minutes as decimal hours with two decimals and the invariant culture, e.g. <c>7.50</c>.</summary>
    internal static string FormatHours(TimeSpan value)
    {
        long minutes = value.Ticks / TimeSpan.TicksPerMinute;
        return (minutes / 60m).ToString("0.00", CultureInfo.InvariantCulture);
    }

    /// <summary>The red hint for <c>devops connect</c>, <c>devops disconnect</c> and <c>sync … send</c> without an OS credential store.</summary>
    internal const string DevOpsUnsupported =
        "Azure DevOps needs the macOS Keychain or Windows Credential Manager; not available on this system";

    /// <summary>The placeholder of the masked token prompt.</summary>
    internal const string TokenPlaceholder = "Personal access token · Esc cancels";

    private const string DevOpsUsage =
        "Use [bold]devops[/], [bold]devops connect <organization>[/], [bold]devops import[/] or [bold]devops disconnect[/].";

    /// <summary>The help row of devops: connect and import need Suite Pro.</summary>
    internal const string DevOpsDescription =
        "Show or set the Azure DevOps link: [connect <org> | import | disconnect] (connect, import: Pro)";

    /// <summary>The help row of sync: all of it needs Suite Pro.</summary>
    internal const string SyncDescription = "Send unbooked hours to Azure DevOps: <from> <to> [send] (Pro)";

    private void RegisterDevOps()
    {
        registry.Register("devops", "dv", DevOpsDescription, DevOps);
        registry.Register("sync", "sy", SyncDescription, pro.Gate("sync", Sync));
    }

    // devops shows the connection, devops connect <org> asks for the token (in the loop, masked), and
    // devops disconnect removes it. The token is never shown and never taken as an argument.
    private CommandResult DevOps(string argument)
    {
        const string Name = "devops";
        (string sub, string rest) = SplitToken(argument);
        rest = rest.Trim();
        if (sub.Length == 0)
        {
            return DevOpsStatus();
        }

        // connect and import need Suite Pro: checked first, so a locked user is never asked for a token
        // and the store is never read. Status and disconnect stay free (a stored token can always go).
        bool connect = string.Equals(sub, "connect", StringComparison.OrdinalIgnoreCase);
        bool import = string.Equals(sub, "import", StringComparison.OrdinalIgnoreCase);
        if ((connect || import) && !pro.IsUnlocked)
        {
            return Pro.Locked(connect ? "devops connect" : "devops import");
        }

        if (connect)
        {
            if (!tokenStore.IsSupported)
            {
                return Hint(DevOpsUnsupported);
            }

            // Before the masked prompt, so the user never types a token the store would refuse.
            if (tokenStore.WriteRefusal is { } refusal)
            {
                return Hint($"{Name}: {Markup.Escape(refusal)} Nothing was stored.");
            }

            if (rest.Length == 0)
            {
                return Hint($"{Name}: say the organization, as in dev.azure.com/<organization>. {DevOpsUsage}");
            }

            if (rest.Any(char.IsWhiteSpace))
            {
                // Never echoed: the extra word may be a pasted token.
                return Hint($"{Name}: connect takes only the organization; the token is asked for next. Nothing was stored.");
            }

            if (!DevOpsCredential.IsValidOrganization(rest))
            {
                return Hint($"{Name}: [bold]{EchoText.Markup(rest)}[/] is not an organization name " +
                    "(letters, digits and hyphens, as in dev.azure.com/<organization>). Nothing was stored.");
            }

            connectOrganization = rest;
            return CommandResult.None;
        }

        if (string.Equals(sub, "disconnect", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Length > 0)
            {
                return Hint("[bold]devops disconnect[/] takes no arguments.");
            }

            if (!tokenStore.IsSupported)
            {
                return Hint(DevOpsUnsupported);
            }

            bool deleted;
            try
            {
                deleted = tokenStore.Delete();
            }
            catch (Exception ex) when (IsStoreFailure(ex))
            {
                return Hint($"{Name}: {StoreMessage(ex)} Nothing was removed.");
            }

            return new CommandResult(hint: new Markup(deleted ? "[grey]Disconnected[/]" : "[grey]Nothing to remove[/]"));
        }

        if (import)
        {
            if (rest.Length > 0)
            {
                return Hint("[bold]devops import[/] takes no arguments.");
            }

            return ImportWorkItems();
        }

        return Hint($"{Name}: [bold]{EchoText.Markup(sub)}[/] is not something devops can do. {DevOpsUsage}");
    }

    // devops import: reads the quicklist first, then the token once, fetches the open work items assigned
    // to the user and appends the new ones in one save. Network titles are untrusted: each is checked like
    // a typed title, and a skipped one is shown by its work item number only, never by its text.
    private CommandResult ImportWorkItems()
    {
        const string Name = "devops";
        const string NothingDone = "Nothing was imported.";
        if (!tokenStore.IsSupported)
        {
            return Hint(DevOpsUnsupported);
        }

        if (LoadProjectsFor(Name, NothingDone, out CommandResult? unreadable) is not { } current)
        {
            return unreadable!;
        }

        DevOpsCredential? credential;
        try
        {
            credential = ReadCredential();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"{Name}: {StoreMessage(ex)} {NothingDone}");
        }

        if (credential is null)
        {
            return Hint($"{Name}: not connected to Azure DevOps. Use [bold]devops connect <organization>[/] first. {NothingDone}");
        }

        if (devOpsClient is null)
        {
            return Hint($"{Name}: this build cannot reach Azure DevOps. {NothingDone}");
        }

        IReadOnlyList<(int Id, string? Title)> fetched;
        IDevOpsClient client = devOpsClient(credential);
        try
        {
            fetched = client.GetAssignedWorkItemsAsync().GetAwaiter().GetResult();
        }
        catch (DevOpsException ex)
        {
            return Hint($"{Name}: {Markup.Escape(ex.Message)} {NothingDone}");
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }

        List<Project> added = [];
        List<int> skipped = [];
        int already = 0;
        HashSet<int> seen = [];
        foreach ((int id, string? title) in fetched.OrderBy(item => item.Id))
        {
            if (id < 1 || !seen.Add(id))
            {
                continue;
            }

            if (current.NumberOf(id) is not null)
            {
                already++;
                continue;
            }

            string? trimmed = title?.Trim();
            if (trimmed is null || !ProjectList.IsValidTitle(trimmed))
            {
                skipped.Add(id);
                continue;
            }

            added.Add(new Project(id, trimmed));
        }

        List<IRenderable> parts = [];
        if (added.Count > 0)
        {
            ProjectList updated = new ProjectList(current.Projects.Concat(added));
            if (Encoding.UTF8.GetByteCount(updated.ToJson()) > ProjectStore.MaxFileBytes)
            {
                return Hint($"{Name}: the quicklist would be too large (over " +
                    $"{(ProjectStore.MaxFileBytes / 1024).ToString(CultureInfo.InvariantCulture)} KiB) with " +
                    $"{added.Count.ToString(CultureInfo.InvariantCulture)} more {(added.Count == 1 ? "project" : "projects")}. " +
                    $"Remove some with [bold]removeproject[/]. {NothingDone}");
            }

            if (SaveProjectsFor(Name, updated) is { } saveHint)
            {
                return saveHint;
            }

            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn("[grey]Work item[/]")
                .AddColumn("[grey]Title[/]");
            foreach (Project project in added)
            {
                table.AddRow(
                    new Text("#" + project.WorkItem.ToString(CultureInfo.InvariantCulture)),
                    new Markup(Markup.Escape(project.Title)));
            }

            parts.Add(table);
        }

        if (already > 0)
        {
            parts.Add(new Markup($"[grey]{already.ToString(CultureInfo.InvariantCulture)} already on the quicklist[/]"));
        }

        if (skipped.Count > 0)
        {
            parts.Add(new Markup($"[grey]{skipped.Count.ToString(CultureInfo.InvariantCulture)} skipped (title not valid): " +
                string.Join(", ", skipped.Select(id => "#" + id.ToString(CultureInfo.InvariantCulture))) + "[/]"));
        }

        string done = added.Count > 0
            ? $"[grey]Added {added.Count.ToString(CultureInfo.InvariantCulture)} " +
                $"{(added.Count == 1 ? "work item" : "work items")} to the quicklist.[/]"
            : "[grey]No new work items to add.[/]";
        return new CommandResult(parts.Count == 0 ? null : new Rows(parts), hint: new Markup(done));
    }

    // A devops (dv) line with any argument never enters the in-memory history: connect asks for the
    // token next, but a user may still type or paste it on the line (devops connect contoso <token>),
    // and a typo'd sub-command may hold it too. Name or alias as in Dispatch, but after any number of leading
    // '/' (//devops connect x <token> is an unknown command there, yet must not keep its token in history).
    private bool IsDevOpsLineWithArgument(string line)
    {
        string text = line.Trim();
        int split = text.IndexOfAny([' ', '\t']);
        if (split < 0)
        {
            return false;
        }

        string token = text[..split];
        string name = token.TrimStart('/');
        return name.Length > 0 && registry.TryGet(name, out Command? command)
            && string.Equals(command.Name, "devops", StringComparison.OrdinalIgnoreCase);
    }

    // A line that never enters the in-memory history: a devops line with any argument, or a pro line with
    // anything but status or deactivate after it (pro activate <key>, also mistyped, may hold a licence key).
    internal bool KeepOutOfHistory(string line) => IsDevOpsLineWithArgument(line) || IsProLineWithKey(line);

    private bool IsProLineWithKey(string line)
    {
        (string token, string rest) = SplitToken(line.Trim());
        string name = token.TrimStart('/');
        if (name.Length == 0 || !registry.TryGet(name, out Command? command)
            || !string.Equals(command.Name, "pro", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string argument = rest.Trim();
        return argument.Length > 0
            && !string.Equals(argument, "status", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(argument, "deactivate", StringComparison.OrdinalIgnoreCase);
    }

    private const string ProUsage = "Use [bold]pro activate <key>[/], [bold]pro status[/] or [bold]pro deactivate[/].";

    private void RegisterPro()
    {
        registry.Register("pro", "po", "Show your Suite Pro licence, or change it: activate <key> | deactivate", ProCommand);
    }

    // pro activate <key> stores a verified key and writes the activation file, pro status shows it, and
    // pro deactivate removes both. All offline. The key itself is never shown, not even when it is wrong.
    private CommandResult ProCommand(string argument)
    {
        (string sub, string rest) = SplitToken(argument);
        rest = rest.Trim();
        if (sub.Length == 0 || string.Equals(sub, "status", StringComparison.OrdinalIgnoreCase))
        {
            return rest.Length > 0 ? Hint("[bold]pro status[/] takes no arguments.") : ProStatusResult();
        }

        if (string.Equals(sub, "activate", StringComparison.OrdinalIgnoreCase))
        {
            return ProActivate(rest);
        }

        if (string.Equals(sub, "deactivate", StringComparison.OrdinalIgnoreCase))
        {
            return rest.Length > 0 ? Hint("[bold]pro deactivate[/] takes no arguments.") : ProDeactivate();
        }

        // Never echoed: a mistyped sub-command may be followed by, or be, a pasted key.
        return Hint($"pro: that is not something pro can do. {ProUsage}");
    }

    private CommandResult ProActivate(string key)
    {
        const string NothingStored = "Nothing was stored.";
        if (key.Length == 0)
        {
            return Hint("pro activate: paste your licence key after it: [bold]pro activate <key>[/].");
        }

        if (!licenceStore.IsSupported || activationFile is null)
        {
            return Hint($"pro: {Markup.Escape(UnsupportedTokenStore.NotAvailable)} {NothingStored}");
        }

        if (licenceStore.WriteRefusal is { } refusal)
        {
            return Hint($"pro: {Markup.Escape(refusal)} {NothingStored}");
        }

        LicenceCheck check = pro.Check(key);
        if (check.Licence is not { } licence)
        {
            return Hint($"pro: this licence key cannot be used: {check.Problem}. {NothingStored}");
        }

        try
        {
            licenceStore.Write(key);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"pro: {StoreMessage(ex)} {NothingStored}");
        }

        try
        {
            activationFile.Write(licence);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The store entry goes again, so the store and the file never disagree.
            try
            {
                licenceStore.Delete();
            }
            catch (Exception deleteFailure) when (IsStoreFailure(deleteFailure))
            {
                return Hint("pro: the activation file could not be written, and the stored key could not be removed. " +
                    "Run [bold]pro deactivate[/].");
            }

            return Hint($"pro: the activation file could not be written. {NothingStored}");
        }

        List<IRenderable> lines =
        [
            new Markup($"[green]Suite Pro activated for {Markup.Escape(licence.Name)} · updates until {LicenceKey.FormatDate(licence.Until)}[/]"),
        ];
        if (NotCoveredLine(licence) is { } notCovered)
        {
            lines.Add(notCovered);
        }

        return new CommandResult(hint: lines.Count == 1 ? lines[0] : new Rows(lines));
    }

    private CommandResult ProStatusResult()
    {
        if (!licenceStore.IsSupported)
        {
            return new CommandResult(hint: new Markup(
                $"[grey]No Pro licence activated. {Markup.Escape(UnsupportedTokenStore.NotAvailable)}[/]"));
        }

        ProStatus status;
        try
        {
            status = pro.Status();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"pro: {StoreMessage(ex)}");
        }

        if (status.Kind == ProStatusKind.None)
        {
            return new CommandResult(hint: new Markup(
                "[grey]No Pro licence activated. Activate one with [bold]pro activate <key>[/].[/]"));
        }

        if (status.Licence is not { } licence)
        {
            return Hint($"pro: the stored licence key cannot be used: {status.Problem}. Pro stays locked.");
        }

        List<IRenderable> lines =
        [
            new Markup($"[green]Suite Pro: {Markup.Escape(licence.Name)} · updates until {LicenceKey.FormatDate(licence.Until)}[/]"),
        ];
        if (NotCoveredLine(licence) is { } notCovered)
        {
            lines.Add(notCovered);
        }

        return new CommandResult(hint: lines.Count == 1 ? lines[0] : new Rows(lines));
    }

    // The yellow line when this build is newer than the licence covers (or has no build date), else null.
    private Markup? NotCoveredLine(Licence licence)
    {
        if (pro.Covers(licence))
        {
            return null;
        }

        string until = LicenceKey.FormatDate(licence.Until);
        return new Markup(pro.BuildDate is { } built
            ? $"[yellow]! This Times version (built {LicenceKey.FormatDate(built)}) is newer than this licence covers " +
                $"(updates until {until}); Pro stays locked in it.[/]"
            : "[yellow]! This Times build has no build date, so Pro stays locked in it.[/]");
    }

    private CommandResult ProDeactivate()
    {
        if (!licenceStore.IsSupported || activationFile is null)
        {
            return Hint($"pro: {Markup.Escape(UnsupportedTokenStore.NotAvailable)} Nothing was removed.");
        }

        bool deleted;
        try
        {
            deleted = licenceStore.Delete();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"pro: {StoreMessage(ex)} Nothing was removed.");
        }

        try
        {
            deleted |= activationFile.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint("pro: the licence key was removed, but the activation file could not be deleted.");
        }

        return new CommandResult(hint: new Markup(deleted
            ? "[steelblue1]Suite Pro licence removed from this computer.[/]"
            : "[grey]No Pro licence was activated.[/]"));
    }

    // The organisation and "token stored", or "not connected"; never the token.
    private CommandResult DevOpsStatus()
    {
        if (!tokenStore.IsSupported)
        {
            return new CommandResult(hint: new Markup($"[grey]Azure DevOps: not connected. {DevOpsUnsupported}.[/]"));
        }

        DevOpsCredential? credential;
        try
        {
            credential = ReadCredential();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"devops: {StoreMessage(ex)}");
        }

        return new CommandResult(hint: new Markup(credential is null
            ? "[grey]Azure DevOps: not connected. Use [bold]devops connect <organization>[/] to connect.[/]"
            : $"[grey]Azure DevOps: [steelblue1]{Markup.Escape(credential.Organization)}[/] · token stored[/]"));
    }

    // The stored credential, or null if none is stored or what is stored fails validation.
    private DevOpsCredential? ReadCredential() =>
        tokenStore.Read() is { } stored ? DevOpsCredential.TryCreate(stored.Organization, stored.Pat) : null;

    // A store failure: its own fixed message, or a missing OS library (also fixed, never a secret).
    private static bool IsStoreFailure(Exception ex) =>
        ex is TokenStoreException or DllNotFoundException or EntryPointNotFoundException;

    private static string StoreMessage(Exception ex) =>
        ex is TokenStoreException ? Markup.Escape(ex.Message) : "The credential store cannot be reached.";

    // Asks for the token in the input box, masked, after devops connect <organization>. Esc or an
    // invalid token stores nothing. Returns null if the input ended.
    private CommandResult? ReadToken(LineEditor editor, string organization)
    {
        framePlaceholder = TokenPlaceholder;
        try
        {
            Draw(null, new Markup($"[grey]Paste or type the personal access token for [steelblue1]{Markup.Escape(organization)}[/].[/]"), false);
            PlaceCursor();
            int width = console.Profile.Width;
            string? typed = editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out bool cancelled,
                ShowPasteCut, masked: true, resized: Resize, hidden: TooSmall);
            if (typed is null)
            {
                return null;
            }

            if (cancelled)
            {
                return new CommandResult(hint: new Markup("[grey]Cancelled. Nothing was stored.[/]"));
            }

            string pat = typed.Trim();
            if (!DevOpsCredential.IsValidPat(pat))
            {
                return Hint($"devops: that is not a personal access token (1 to {DevOpsCredential.MaxPatLength} " +
                    "printable ASCII characters, no spaces). Nothing was stored.");
            }

            try
            {
                tokenStore.Write(organization, pat);
            }
            catch (Exception ex) when (IsStoreFailure(ex))
            {
                return Hint($"devops: {StoreMessage(ex)} Nothing was stored.");
            }

            return new CommandResult(hint: new Markup($"[grey]Connected to {Markup.Escape(organization)}[/]"));
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    // sync <from> <to> previews what would be sent, read-only and offline. With send, it reads the
    // token once, then per work item reads Completed Work, adds the hours with the rev test and,
    // only after that succeeded, marks the checkpoints booked.
    private CommandResult Sync(string argument)
    {
        const string Name = "sync";
        const string Usage = "Use [bold]sync <from> <to>[/] to preview and [bold]sync <from> <to> send[/] to send, " +
            "with dates as [bold]yyyy-MM-dd[/].";
        string[] parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (2 or 3))
        {
            return Hint($"{Name}: say the first and the last day. {Usage}");
        }

        bool send = parts.Length == 3;
        if (send && !string.Equals(parts[2], "send", StringComparison.Ordinal))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(parts[2])}[/] is not [bold]send[/]. {Usage}");
        }

        if (ParseRange(Name, Usage, parts[0], parts[1], out DateOnly from, out DateOnly to) is { } hint)
        {
            return hint;
        }

        if (send && !tokenStore.IsSupported)
        {
            return Hint(DevOpsUnsupported);
        }

        SyncPlan plan;
        try
        {
            plan = DevOpsSync.Plan(Store, from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: the data folder cannot be listed: {Markup.Escape(ex.Message)}");
        }

        ProjectList? projects = LoadProjectsOrNull();
        if (!send || plan.Items.Count == 0)
        {
            return new CommandResult(SyncPreview(from, to, plan, projects), hideQuicklist: true);
        }

        DevOpsCredential? credential;
        try
        {
            credential = ReadCredential();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return Hint($"{Name}: {StoreMessage(ex)} Nothing was sent.");
        }

        if (credential is null)
        {
            return Hint($"{Name}: not connected to Azure DevOps. Use [bold]devops connect <organization>[/] first. Nothing was sent.");
        }

        if (devOpsClient is null)
        {
            return Hint($"{Name}: this build cannot reach Azure DevOps. Nothing was sent.");
        }

        IDevOpsClient client = devOpsClient(credential);
        try
        {
            return SendPlan(from, to, plan, projects, client);
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    // Sends each work item in turn; a failure leaves its checkpoints unbooked and the rest still run.
    private CommandResult SendPlan(DateOnly from, DateOnly to, SyncPlan plan, ProjectList? projects, IDevOpsClient client)
    {
        Table table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn("[grey]Work item[/]")
            .AddColumn("[grey]Title[/]")
            .AddColumn(new TableColumn("[grey]Hours[/]").RightAligned())
            .AddColumn("[grey]Completed Work[/]")
            .Caption($"{ReportDate(from)} – {ReportDate(to)}", new Style(Color.Grey));
        List<IRenderable> notSaved = [];
        int failed = 0;
        foreach (SyncItem item in plan.Items)
        {
            console.MarkupLine($"[grey]Sending #{item.WorkItem.ToString(CultureInfo.InvariantCulture)} {EchoText.Markup(item.Title(projects))} …[/]");
            string result;
            try
            {
                (double? completed, int rev) = client.GetCompletedWorkAsync(item.WorkItem).GetAwaiter().GetResult();
                double old = completed ?? 0;
                double updated = Math.Round(old + item.Hours, 2);
                if (!double.IsFinite(updated))
                {
                    throw new DevOpsException(DevOpsException.Unexpected);
                }

                client.SetCompletedWorkAsync(item.WorkItem, rev, updated).GetAwaiter().GetResult();
                result = $"[steelblue1]sent[/] {FormatCompleted(old)} → {FormatCompleted(updated)}";
                notSaved.AddRange(MarkBooked(item));
            }
            catch (DevOpsException ex)
            {
                failed++;
                result = $"[red]failed: {Markup.Escape(ex.Message)}[/]";
            }

            table.AddRow(
                new Text("#" + item.WorkItem.ToString(CultureInfo.InvariantCulture)),
                new Markup(Markup.Escape(item.Title(projects))),
                new Markup($"[steelblue1]{FormatCompleted(item.Hours)}[/]"),
                new Markup(result));
        }

        List<IRenderable> parts = [table];
        parts.AddRange(notSaved);
        AddSkipped(parts, plan.SkippedFiles);

        int count = plan.Items.Count;
        string items = count == 1 ? "work item" : "work items";
        IRenderable hint = failed > 0 || notSaved.Count > 0
            ? new Markup($"[red]sync: {failed.ToString(CultureInfo.InvariantCulture)} of " +
                $"{count.ToString(CultureInfo.InvariantCulture)} {items} failed" +
                (notSaved.Count > 0 ? ", and some days could not be saved" : string.Empty) + "; see the list above.[/]")
            : new Markup($"[grey]Sent {count.ToString(CultureInfo.InvariantCulture)} {items} to Azure DevOps.[/]");
        return new CommandResult(new Rows(parts), hint: hint, hideQuicklist: true);
    }

    // Marks the item's checkpoints booked, one save per day. Each day is loaded again and only an entry
    // that is still the same unbooked checkpoint is marked. Returns a red line for every day that
    // could not be saved, naming the work item, the day and the booked commands to run by hand.
    private List<IRenderable> MarkBooked(SyncItem item)
    {
        List<IRenderable> lines = [];
        foreach (IGrouping<DateOnly, SyncCheckpoint> day in item.Checkpoints.GroupBy(c => c.Day))
        {
            try
            {
                (DayRecord record, DayStamp stamp) = Store.LoadWithStamp(day.Key);
                foreach (SyncCheckpoint checkpoint in day)
                {
                    if (checkpoint.Number > record.Entries.Count)
                    {
                        throw new InvalidDataException("The day changed.");
                    }

                    DayEntry entry = record.Entries[checkpoint.Number - 1];
                    if (entry.Kind != EntryKind.Checkpoint || entry.WorkItem != item.WorkItem || entry.Booked)
                    {
                        throw new InvalidDataException("The day changed.");
                    }

                    record = record.SetBooked(checkpoint.Number, true);
                }

                Store.Save(day.Key, record, stamp);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException)
            {
                string date = ReportDate(day.Key);
                string commands = string.Join(", ", day.Select(c => $"[bold]booked {c.Number.ToString(CultureInfo.InvariantCulture)}[/]"));
                lines.Add(new Markup($"[red]#{item.WorkItem.ToString(CultureInfo.InvariantCulture)}: the hours were sent, " +
                    $"but {date} could not be saved. Run {commands} on {date} by hand.[/]"));
            }
        }

        return lines;
    }

    /// <summary>
    /// What <c>sync</c> would send: one row per work item (ascending) with its title, time, hours and
    /// checkpoint count, and how to send it; or a grey note when there is nothing to send. Then the
    /// yellow skipped line when day files could not be read.
    /// </summary>
    internal static IRenderable SyncPreview(DateOnly from, DateOnly to, SyncPlan plan, ProjectList? projects)
    {
        List<IRenderable> parts = [];
        if (plan.Items.Count == 0)
        {
            parts.Add(new Markup($"[grey]Nothing to send: no unbooked, ended checkpoints with a work item between " +
                $"{ReportDate(from)} and {ReportDate(to)}.[/]"));
        }
        else
        {
            Table table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn("[grey]Work item[/]")
                .AddColumn("[grey]Title[/]")
                .AddColumn("[grey]Time[/]")
                .AddColumn(new TableColumn("[grey]Hours[/]").RightAligned())
                .AddColumn(new TableColumn("[grey]Checkpoints[/]").RightAligned())
                .Caption($"{ReportDate(from)} – {ReportDate(to)}", new Style(Color.Grey));
            foreach (SyncItem item in plan.Items)
            {
                table.AddRow(
                    new Text("#" + item.WorkItem.ToString(CultureInfo.InvariantCulture)),
                    new Markup(Markup.Escape(item.Title(projects))),
                    new Markup($"[steelblue1]{DayView.FormatTimeLeft(TimeSpan.FromMinutes(item.Minutes))}[/]"),
                    new Markup($"[steelblue1]{FormatCompleted(item.Hours)}[/]"),
                    new Text(item.Checkpoints.Count.ToString(CultureInfo.InvariantCulture)));
            }

            parts.Add(table);
            parts.Add(new Markup($"[grey]Type [bold]sync {ReportDate(from)} {ReportDate(to)} send[/] " +
                "to write these hours to Azure DevOps[/]"));
        }

        AddSkipped(parts, plan.SkippedFiles);
        return parts.Count == 1 ? parts[0] : new Rows(parts);
    }

    /// <summary>Hours as Azure DevOps holds them, invariant with two decimals, e.g. <c>3.50</c>.</summary>
    internal static string FormatCompleted(double hours) => hours.ToString("0.00", CultureInfo.InvariantCulture);

    private void RegisterProjects()
    {
        registry.Register("addproject", "ap", "Add a project to the quicklist: <work item> <title>", AddProject);
        registry.Register("projects", "pr", "List the projects on the quicklist", NoArguments("projects", ListProjects));
        registry.Register("renameproject", "rn", "Rename a project on the quicklist: <number> <title>", RenameProject);
        registry.Register("removeproject", "xp", "Remove a project from the quicklist by its number", RemoveProject);
        registry.Register("moveproject", "mp", "Move a project to another number on the quicklist: <number> <new number>", MoveProject);
    }

    // The hint for a project title that is missing or invalid, or null if the title is fine. Used by
    // addproject and renameproject, so both refuse the same titles with the same texts.
    private static CommandResult? ProjectTitleProblem(string name, string title, string usage)
    {
        if (title.Length == 0)
        {
            return Hint($"{name}: the title is missing. {usage}");
        }

        if (title.Length > ProjectList.MaxTitleLength)
        {
            return Hint($"{name}: the title is longer than {ProjectList.MaxTitleLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (ProjectList.HasControlCharacters(title))
        {
            return Hint($"{name}: the title must not contain control characters. {RetypeHiddenCharacters}");
        }

        if (ProjectList.HasInvisibleOrBrokenCharacters(title))
        {
            return Hint($"{name}: the title must not contain invisible formatting or broken characters. {RetypeHiddenCharacters}");
        }

        return null;
    }

    // Parses a quicklist number: a plain positive integer (no sign, no spaces, no separators).
    private static bool TryParseProjectNumber(string text, out int number) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 1;

    // Loads the quicklist for a command that changes it, or returns the hint to show if it cannot be read.
    private ProjectList? LoadProjectsFor(string name, string nothingDone, out CommandResult? hint)
    {
        try
        {
            hint = null;
            return projectStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            hint = Hint($"{name}: {UnreadableProjects(ex)} {nothingDone} {UnreadableProjectsNextStep}");
            return null;
        }
    }

    // The hint for a project number that is not on the list.
    private static CommandResult NoSuchProject(string name, int number, ProjectList list, string usage) =>
        list.IsEmpty
            ? Hint($"{name}: the quicklist is empty, so there is no project {number.ToString(CultureInfo.InvariantCulture)}. {usage}")
            : Hint($"{name}: there is no project {number.ToString(CultureInfo.InvariantCulture)}; the quicklist has " +
                $"{list.Projects.Count.ToString(CultureInfo.InvariantCulture)}. {usage}");

    // Saves a changed quicklist, or returns the hint to show if it cannot be saved.
    private CommandResult? SaveProjectsFor(string name, ProjectList list)
    {
        try
        {
            projectStore.Save(list);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: could not save the project list. {Markup.Escape(ex.Message)}");
        }
    }

    // Gives project <number> a new title, keeping its work item number and position. Nothing is
    // written if the number or title is invalid or projects.json cannot be read.
    private CommandResult RenameProject(string argument)
    {
        const string Name = "renameproject";
        const string Usage = "Use [bold]renameproject <number> <title>[/].";
        if (argument.Length == 0)
        {
            return Hint($"{Name}: say the project number and the new title. {Usage}");
        }

        int split = argument.IndexOfAny([' ', '\t']);
        string numberText = split < 0 ? argument : argument[..split];
        string title = split < 0 ? string.Empty : argument[(split + 1)..].Trim();
        if (!TryParseProjectNumber(numberText, out int number))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(numberText)}[/] is not a project number. {Usage}");
        }

        if (ProjectTitleProblem(Name, title, Usage) is { } titleHint)
        {
            return titleHint;
        }

        if (LoadProjectsFor(Name, "Nothing was renamed.", out CommandResult? unreadable) is not { } current)
        {
            return unreadable!;
        }

        if (number > current.Projects.Count)
        {
            return NoSuchProject(Name, number, current, Usage);
        }

        ProjectList updated = current.Rename(number, title);
        if (SaveProjectsFor(Name, updated) is { } saveHint)
        {
            return saveHint;
        }

        return new CommandResult(new Markup(
            $"Renamed project [steelblue1]{number.ToString(CultureInfo.InvariantCulture)}[/]: " +
            $"#{updated.Projects[number - 1].WorkItem.ToString(CultureInfo.InvariantCulture)} {Markup.Escape(title)}"));
    }

    // Drops project <number> from the quicklist; later projects move up one number. Day files are
    // never read or written: checkpoints store work item numbers, so booked times keep theirs.
    private CommandResult RemoveProject(string argument)
    {
        const string Name = "removeproject";
        const string Usage = "Use [bold]removeproject <number>[/]. It changes only the quicklist; booked times stay.";
        if (argument.Length == 0)
        {
            return Hint($"{Name}: say which project to remove. {Usage}");
        }

        if (!TryParseProjectNumber(argument, out int number))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(argument)}[/] is not a project number. {Usage}");
        }

        if (LoadProjectsFor(Name, "Nothing was removed.", out CommandResult? unreadable) is not { } current)
        {
            return unreadable!;
        }

        if (number > current.Projects.Count)
        {
            return NoSuchProject(Name, number, current, Usage);
        }

        Project removed = current.Projects[number - 1];
        if (SaveProjectsFor(Name, current.Remove(number)) is { } saveHint)
        {
            return saveHint;
        }

        return new CommandResult(new Markup(
            $"Removed project [steelblue1]{number.ToString(CultureInfo.InvariantCulture)}[/]: " +
            $"#{removed.WorkItem.ToString(CultureInfo.InvariantCulture)} {Markup.Escape(removed.Title)}"));
    }

    // Moves project <number> to <new number>; the projects in between shift by one. Nothing is
    // written if either number is invalid, both are the same, or projects.json cannot be read.
    private CommandResult MoveProject(string argument)
    {
        const string Name = "moveproject";
        const string Usage = "Use [bold]moveproject <number> <new number>[/].";
        string[] parts = argument.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return Hint($"{Name}: say the project number and its new number. {Usage}");
        }

        if (!TryParseProjectNumber(parts[0], out int from))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(parts[0])}[/] is not a project number. {Usage}");
        }

        if (parts.Length == 1)
        {
            return Hint($"{Name}: the new number is missing. {Usage}");
        }

        if (parts.Length > 2)
        {
            return Hint($"{Name}: say only the project number and its new number. {Usage}");
        }

        if (!TryParseProjectNumber(parts[1], out int to))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(parts[1])}[/] is not a project number. {Usage}");
        }

        if (LoadProjectsFor(Name, "Nothing was moved.", out CommandResult? unreadable) is not { } current)
        {
            return unreadable!;
        }

        if (from > current.Projects.Count)
        {
            return NoSuchProject(Name, from, current, Usage);
        }

        if (to > current.Projects.Count)
        {
            return NoSuchProject(Name, to, current, Usage);
        }

        string workItem = current.Projects[from - 1].WorkItem.ToString(CultureInfo.InvariantCulture);
        if (from == to)
        {
            return new CommandResult(hint: new Markup(
                $"[grey]Project #{workItem} is already number {to.ToString(CultureInfo.InvariantCulture)}. Nothing was moved.[/]"));
        }

        if (SaveProjectsFor(Name, current.Move(from, to)) is { } saveHint)
        {
            return saveHint;
        }

        return new CommandResult(new Markup(
            $"Moved project #{workItem} to number [steelblue1]{to.ToString(CultureInfo.InvariantCulture)}[/]"));
    }

    // Adds a project to the end of the quicklist. Nothing is written if the work item or title is
    // invalid, the work item is already listed, or projects.json cannot be read.
    private CommandResult AddProject(string argument)
    {
        const string Name = "addproject";
        const string Usage = "Use [bold]addproject <work item> <title>[/].";
        if (argument.Length == 0)
        {
            return Hint($"{Name}: say the work item number and the title. {Usage}");
        }

        int split = argument.IndexOfAny([' ', '\t']);
        string number = split < 0 ? argument : argument[..split];
        string title = split < 0 ? string.Empty : argument[(split + 1)..].Trim();
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int workItem) || workItem < 1)
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(number)}[/] is not a work item number. {Usage}");
        }

        if (ProjectTitleProblem(Name, title, Usage) is { } titleHint)
        {
            return titleHint;
        }

        ProjectList current;
        try
        {
            current = projectStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: {UnreadableProjects(ex)} Nothing was added. {UnreadableProjectsNextStep}");
        }

        if (current.NumberOf(workItem) is { } existing)
        {
            return Hint($"{Name}: work item #{workItem.ToString(CultureInfo.InvariantCulture)} is already project " +
                $"[bold]{existing.ToString(CultureInfo.InvariantCulture)}[/].");
        }

        Project project = new Project(workItem, title);
        ProjectList updated = current.Add(project);
        try
        {
            projectStore.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: could not save the project list. {Markup.Escape(ex.Message)}");
        }

        return new CommandResult(new Markup(
            $"Added project [steelblue1]{updated.Projects.Count.ToString(CultureInfo.InvariantCulture)}[/]: " +
            $"#{workItem.ToString(CultureInfo.InvariantCulture)} {Markup.Escape(title)}"));
    }

    // Shows the quicklist as a table, or a grey note if it is empty. Never writes anything.
    private CommandResult ListProjects()
    {
        ProjectList list;
        try
        {
            list = projectStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"projects: {UnreadableProjects(ex)} {UnreadableProjectsNextStep}");
        }

        if (list.IsEmpty)
        {
            return new CommandResult(new Markup("[grey]No projects yet. Add one with addproject <work item> <title>.[/]"), hideQuicklist: true);
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn("[grey]#[/]")
            .AddColumn("[grey]Work item[/]")
            .AddColumn("[grey]Title[/]");

        for (int i = 0; i < list.Projects.Count; i++)
        {
            Project project = list.Projects[i];
            table.AddRow(
                new Markup($"[steelblue1]{(i + 1).ToString(CultureInfo.InvariantCulture)}[/]"),
                new Text("#" + project.WorkItem.ToString(CultureInfo.InvariantCulture)),
                new Text(project.Title));
        }

        return new CommandResult(table, hideQuicklist: true);
    }

    private static string UnreadableProjects(Exception ex) =>
        $"the project list cannot be read: {Markup.Escape(ex.Message)}";

    // Removes entry <number> from the day being viewed. Nothing is written if the number is not a
    // plain number, there is no such entry, or the day's file cannot be read.
    private CommandResult Remove(string argument)
    {
        const string Name = "remove";
        const string Usage = "Use [bold]remove <number>[/].";
        if (argument.Length == 0)
        {
            return Hint($"{Name}: say which entry to remove. {Usage}");
        }

        if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(argument)}[/] is not an entry number. {Usage}");
        }

        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: {Markup.Escape(ex.Message)} Nothing was removed.");
        }

        if (number < 1 || number > current.Entries.Count)
        {
            return Hint($"{Name}: there is no entry [bold]{number.ToString(CultureInfo.InvariantCulture)}[/].");
        }

        try
        {
            Store.Save(day, current.RemoveAt(number), stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Marks checkpoint <number> on the day being viewed as booked or unbooked. Nothing is written if
    // the number is not a plain number, there is no such entry, it is not a checkpoint, the day's
    // file cannot be read, or the checkpoint already has that state (so a repeat is a no-op).
    private CommandResult SetBooked(string name, string argument, bool booked)
    {
        string usage = $"Use [bold]{name} <number>[/].";
        if (argument.Length == 0)
        {
            return Hint($"{name}: say which checkpoint to mark. {usage}");
        }

        if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return Hint($"{name}: [bold]{EchoText.Markup(argument)}[/] is not an entry number. {usage}");
        }

        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: {Markup.Escape(ex.Message)} Nothing was changed.");
        }

        string numberText = number.ToString(CultureInfo.InvariantCulture);
        if (number < 1 || number > current.Entries.Count)
        {
            return Hint($"{name}: there is no entry [bold]{numberText}[/].");
        }

        DayEntry entry = current.Entries[number - 1];
        if (entry.Kind != EntryKind.Checkpoint)
        {
            return Hint($"{name}: entry [bold]{numberText}[/] is not a checkpoint.");
        }

        if (entry.Booked == booked)
        {
            return CommandResult.None;
        }

        try
        {
            Store.Save(day, current.SetBooked(number, booked), stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Changes the time of entry <number> on the day being viewed, keeping its kind. Nothing is
    // written if the argument is not a number and a time, there is no such entry, or the day's file
    // cannot be read.
    private CommandResult Change(string argument)
    {
        const string Name = "change";
        string usage = $"Use [bold]change <number> <{TimeInput.ShortForms}>[/].";
        string[] parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return Hint($"{Name}: say which entry and its new time. {usage}");
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return Hint($"{Name}: [bold]{EchoText.Markup(parts[0])}[/] is not an entry number. {usage}");
        }

        if (!TryParseTime(Name, parts[1], out TimeOnly at, out CommandResult refused))
        {
            return refused;
        }

        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: {Markup.Escape(ex.Message)} Nothing was changed.");
        }

        if (number < 1 || number > current.Entries.Count)
        {
            return Hint($"{Name}: there is no entry [bold]{number.ToString(CultureInfo.InvariantCulture)}[/].");
        }

        try
        {
            Store.Save(day, current.ChangeTime(number, at), stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(Name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{Name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Adds an entry to the day being viewed, after any earlier ones. Nothing is written if the time
    // is invalid or the day's file cannot be read.
    private CommandResult Book(string name, string argument, EntryKind kind)
    {
        TimeOnly at;
        if (argument.Length == 0)
        {
            at = Now();
        }
        else if (!TryParseTime(name, argument, out at, out CommandResult refused))
        {
            return refused;
        }

        return Save(name, new DayEntry(kind, at));
    }

    // Books a named checkpoint: [H:mm|now|-<n>m|+<n>m] [#<project>] <name>. Only a token right after the optional time
    // that starts with '#' is a project number; it is looked up in the quicklist and the project's
    // work item is stored. Nothing is written if any part is invalid, and projects.json is read only
    // when a project number is given.
    private CommandResult Checkpoint(string argument)
    {
        const string Name = "checkpoint";
        string usage = $"Use [bold]{EchoText.Markup($"checkpoint [{TimeInput.ShortForms}] [#project] <name>")}[/], " +
            "where #project is the project's number on the quicklist.";

        string rest = argument;
        TimeOnly at = Now();
        (string first, string afterFirst) = SplitToken(rest);
        TimeInputResult firstTime = TimeInput.Parse(first, at, out TimeOnly given);
        if (firstTime == TimeInputResult.Valid)
        {
            at = given;
            rest = afterFirst;
        }
        else if (firstTime == TimeInputResult.CrossesMidnight)
        {
            return CrossesMidnight(Name, first);
        }
        else if ((first.Contains(':') && first.All(c => c == ':' || char.IsAsciiDigit(c))) || TimeInput.LooksRelative(first))
        {
            return NotATime(Name, first);
        }

        int? projectNumber = null;
        (string token, string afterToken) = SplitToken(rest);
        if (token.StartsWith('#'))
        {
            rest = afterToken;
            string digits = token[1..];
            if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
            {
                return Hint($"{Name}: [bold]{EchoText.Markup(token)}[/] is not a project number. {usage}");
            }

            // Too many digits for an int can never be a quicklist position: 0 stands for "no such project".
            projectNumber = int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        }

        string checkpoint = rest.Trim();
        if (checkpoint.Length == 0)
        {
            return Hint($"{Name}: say the checkpoint's name. {usage}");
        }

        if (checkpoint.Length > ProjectList.MaxTitleLength)
        {
            return Hint($"{Name}: the name is longer than {ProjectList.MaxTitleLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (ProjectList.HasControlCharacters(checkpoint))
        {
            return Hint($"{Name}: the name must not contain control characters. {RetypeHiddenCharacters}");
        }

        if (ProjectList.HasInvisibleOrBrokenCharacters(checkpoint))
        {
            return Hint($"{Name}: the name must not contain invisible formatting or broken characters. {RetypeHiddenCharacters}");
        }

        int? workItem = null;
        if (projectNumber is { } number)
        {
            ProjectList projects;
            try
            {
                projects = projectStore.Load();
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Hint($"{Name}: {UnreadableProjects(ex)} Nothing was booked. {UnreadableProjectsNextStep}");
            }

            if (number < 1 || number > projects.Projects.Count)
            {
                return Hint($"{Name}: there is no project [bold]{EchoText.Markup(token)}[/] on the quicklist.");
            }

            workItem = projects.Projects[number - 1].WorkItem;
        }

        CommandResult saved = Save(Name, new DayEntry(EntryKind.Checkpoint, at, checkpoint, workItem));
        return saved.Failed || workItem is not { } item ? saved : OpenContextNote(item);
    }

    // After a checkpoint with a work item was saved: with context-note on and today shown, asks Context to open the
    // item's note (context item <n> --open). Context missing gives nothing; a failed or timed-out run gives a yellow
    // line that says the booking is kept. Context's output is never shown.
    private CommandResult OpenContextNote(int workItem)
    {
        if (contextCli is null || !ShowsToday() || !ContextNoteOn())
        {
            return CommandResult.None;
        }

        string number = workItem.ToString(CultureInfo.InvariantCulture);
        ContextRun? run = contextCli.Run(["item", number, "--open"]);
        if (run is null || run.Succeeded)
        {
            return CommandResult.None;
        }

        return new CommandResult(hint: new Markup($"[yellow]! Checkpoint booked, but Context could not open #{number}.[/]"));
    }

    // The context-note setting, read per call; off when settings.json is missing, unreadable or the setting is not registered.
    private bool ContextNoteOn() =>
        settings.TryGet(SettingsRegistry.ContextNoteName, out Setting setting) && setting.Kind == SettingKind.OnOff
            && LoadSettings(out SettingValues values) is null && values.IsOn(SettingsRegistry.ContextNoteName);

    // Splits off the first space- or tab-separated token. The rest keeps its inner spacing.
    private static (string Token, string Remainder) SplitToken(string text)
    {
        string trimmed = text.TrimStart(' ', '\t');
        int split = trimmed.IndexOfAny([' ', '\t']);
        return split < 0 ? (trimmed, string.Empty) : (trimmed[..split], trimmed[(split + 1)..]);
    }

    // A live clock tick, on the loop thread: the top area is redrawn only while the shown day is today. After
    // midnight the shown day stays as it was, so it no longer ticks.
    private bool ShowsToday() => dayView.Current == DateOnly.FromDateTime(time.GetLocalNow().DateTime);

    // A live clock tick, on the loop thread: checks the end-of-day alerts against today's file (not the shown
    // day) and, if any fires, rings once and shows its hint in place. Returns true if the top area must be
    // redrawn (today is shown) or a hint was shown (so the editor redraws the popup and the line after it).
    private bool Tick()
    {
        bool fired = CheckAlerts();
        return ShowsToday() || fired;
    }

    // Today's date and minute, from one clock read.
    private (DateOnly Date, TimeOnly Minute) Today()
    {
        DateTime local = time.GetLocalNow().DateTime;
        return (DateOnly.FromDateTime(local), new TimeOnly(local.Hour, local.Minute));
    }

    // Marks the switched-on end-of-day alerts already reached today as given, so a start past a threshold stays
    // silent; an alert that is off at start stays unmarked and rings once when it is switched on later.
    // An unreadable day file primes nothing.
    private void PrimeAlerts()
    {
        (DateOnly today, TimeOnly now) = Today();
        if (TryLoadDay(today) is not { } day)
        {
            return;
        }

        AlertSettings(out TimeSpan target, out bool targetOn, out bool limitOn);
        alerts.Prime(today, day, target, now, targetOn, limitOn);
    }

    // Checks the end-of-day alerts for today; for any that fire, writes one bell and shows their hint in place.
    // An unreadable day file fires nothing and shows no error. Returns true if a hint was shown.
    private bool CheckAlerts()
    {
        (DateOnly today, TimeOnly now) = Today();
        if (TryLoadDay(today) is not { } day)
        {
            return false;
        }

        AlertSettings(out TimeSpan target, out bool targetOn, out bool limitOn);
        IReadOnlyList<EndOfDayAlert> fired = alerts.Check(today, day, target, now, targetOn, limitOn);
        if (fired.Count == 0)
        {
            return false;
        }

        List<string> parts = [];
        foreach (EndOfDayAlert alert in fired)
        {
            parts.Add(alert == EndOfDayAlert.Target
                ? $"[green]Daily target {DayView.FormatTimeLeft(target)} reached.[/]"
                : "[yellow]! 15 minutes left until 10 hours of work.[/]");
        }

        console.Write(new ControlCode("\a"));
        ShowHintInPlace(new Markup(string.Join(' ', parts)));
        return true;
    }

    // Loads a day file for the alerts, or null if it cannot be read. Never writes.
    private DayRecord? TryLoadDay(DateOnly date)
    {
        try
        {
            return Store.Load(date);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The daily target and both alert settings, from one read of settings.json. A missing or broken file, or a
    // registry without an alert setting, leaves that alert on.
    private void AlertSettings(out TimeSpan target, out bool targetOn, out bool limitOn)
    {
        bool readable = LoadSettings(out SettingValues values) is null;
        target = DailyTarget(readable ? values : null);
        targetOn = !readable || IsOnOrMissing(values, SettingsRegistry.AlertTargetName);
        limitOn = !readable || IsOnOrMissing(values, SettingsRegistry.AlertLimitName);
    }

    // The three working-time checks from settings already read; null (a broken file) or a registry without a check
    // as an OnOff setting leaves that check on.
    private WorkingTimeCheckOptions CheckOptions(SettingValues? values) =>
        values is null
            ? WorkingTimeCheckOptions.All
            : new WorkingTimeCheckOptions(
                IsOnOrMissing(values, SettingsRegistry.CheckBreaksName),
                IsOnOrMissing(values, SettingsRegistry.CheckMaxWorkName),
                IsOnOrMissing(values, SettingsRegistry.CheckRestName));

    // Loads a day file for the working-time checks, or null if it cannot be read for any reason. Never writes.
    private DayRecord? TryLoadDayQuietly(DateOnly date)
    {
        try
        {
            return Store.Load(date);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool IsOnOrMissing(SettingValues values, string name) =>
        !settings.TryGet(name, out Setting setting) || setting.Kind != SettingKind.OnOff || values.IsOn(name);

    // The current local minute, seconds dropped.
    private TimeOnly Now()
    {
        TimeOnly now = TimeOnly.FromDateTime(time.GetLocalNow().DateTime);
        return new TimeOnly(now.Hour, now.Minute);
    }

    // Parses a typed time against the current minute. On failure, refused holds the red hint.
    private bool TryParseTime(string name, string text, out TimeOnly at, out CommandResult refused)
    {
        refused = CommandResult.None;
        switch (TimeInput.Parse(text, Now(), out at))
        {
            case TimeInputResult.Valid:
                return true;
            case TimeInputResult.CrossesMidnight:
                refused = CrossesMidnight(name, text);
                return false;
            default:
                refused = NotATime(name, text);
                return false;
        }
    }

    private static CommandResult NotATime(string name, string text) =>
        Hint($"{name}: [bold]{EchoText.Markup(text)}[/] is not a time. " +
            $"Use [bold]{EchoText.Markup(TimeInput.Forms)}[/].");

    private static CommandResult CrossesMidnight(string name, string text) =>
        Hint($"{name}: [bold]{EchoText.Markup(text)}[/] crosses midnight. " +
            $"Use a time on this day, from [bold]0:00[/] to [bold]23:59[/].");

    // Adds entry to the day being viewed. Nothing is written if the day's file cannot be read.
    private CommandResult Save(string name, DayEntry entry)
    {
        DateOnly day = dayView.Current;
        DayRecord current;
        DayStamp stamp;
        try
        {
            (current, stamp) = LoadForWrite(day);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: {Markup.Escape(ex.Message)} Nothing was booked.");
        }

        if (current.Absence is { } absence)
        {
            return Hint($"{name}: this day is marked as absence ({DayView.AbsenceLabel(absence)}). " +
                "Use [bold]absence clear[/] first. Nothing was booked.");
        }

        DayRecord updated = current.Add(entry);

        try
        {
            Store.Save(day, updated, stamp);
        }
        catch (DayFileChangedException)
        {
            return ChangedOnDisk(name, day);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Hint($"{name}: could not save the day. {Markup.Escape(ex.Message)}");
        }

        return CommandResult.None;
    }

    // Loads the shown day for a command that writes it, with its stamp. Throws DayFileChangedException when the
    // file is not what the last redraw of that day showed (so the command never writes over a change it did not see).
    private (DayRecord Record, DayStamp Stamp) LoadForWrite(DateOnly day)
    {
        (DayRecord record, DayStamp stamp) = Store.LoadWithStamp(day);
        if (shownDay == day && shownStamp != stamp)
        {
            throw new DayFileChangedException(day);
        }

        return (record, stamp);
    }

    private static CommandResult ChangedOnDisk(string name, DateOnly day) =>
        Hint($"{name}: the file for {ReportDate(day)} changed on disk since it was shown. " +
            "The day is reloaded; check it and run the command again. Nothing was saved.");

    private static Func<string, CommandResult> NoArguments(string name, Func<CommandResult> handler) =>
        argument => argument.Length == 0
            ? handler()
            : Hint($"[bold]{EchoText.Markup(name)}[/] takes no arguments.");

    // Teams call tracking (job 327) ----------------------------------------------------------

    private const string TeamsUsage = "Use [bold]teams[/], [bold]teams connect[/] or [bold]teams disconnect[/].";

    /// <summary>The grey hint shown once per drop while Teams cannot be reached.</summary>
    public const string TeamsNotReachableHint = "Teams is not reachable. Retrying quietly.";

    // teams: shows the state; connect turns tracking on (teams.json) and starts the tracker; disconnect stops it and
    // deletes teams.json. Never shows the token.
    private CommandResult Teams(string argument)
    {
        string sub = argument.Trim();
        if (sub.Length == 0)
        {
            return new CommandResult(hint: new Markup($"[grey]Teams:[/] {TeamsStatus()}"));
        }

        if (string.Equals(sub, "connect", StringComparison.OrdinalIgnoreCase))
        {
            if (teamsPairing.Read(out _) is TeamsPairingKind.NotPaired or TeamsPairingKind.Paired)
            {
                StartTeams();
                return new CommandResult(hint: new Markup($"[grey]Teams tracking is already on.[/] [grey]Teams:[/] {TeamsStatus()}"));
            }

            try
            {
                teamsPairing.Create();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Hint($"teams: could not write {TeamsPairing.FileName}. {Markup.Escape(ex.Message)} Teams tracking stays off.");
            }

            StartTeams();
            return new CommandResult(hint: new Markup(
                "[grey]Teams tracking is on. In Teams, turn on [bold]Third-party app API[/] (Settings, Privacy), " +
                "then allow Times when Teams asks during a meeting.[/]"));
        }

        if (string.Equals(sub, "disconnect", StringComparison.OrdinalIgnoreCase))
        {
            StopTeams();
            teamsCall = null;
            bool deleted;
            try
            {
                deleted = teamsPairing.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Hint($"teams: could not delete {TeamsPairing.FileName}. {Markup.Escape(ex.Message)}");
            }

            return new CommandResult(hint: new Markup(deleted
                ? "[grey]Teams tracking is off. The pairing was removed.[/]"
                : "[grey]Teams tracking is already off.[/]"));
        }

        return Hint($"teams: [bold]{EchoText.Markup(sub)}[/] is not something teams can do. {TeamsUsage}");
    }

    // off, on and not paired, or on and paired, connected or not. Never the token.
    private string TeamsStatus()
    {
        TeamsPairingKind kind = teamsPairing.Read(out _);
        return kind switch
        {
            TeamsPairingKind.Off => "off",
            TeamsPairingKind.Paired => teamsTracker is { Connected: true }
                ? "on, paired, [steelblue1]connected[/]"
                : "on, paired, [yellow]not reachable[/]",
            _ => "on, not paired",
        };
    }

    // Starts the tracker while the session runs, with background events and a socket factory, unless it runs already.
    private void StartTeams()
    {
        if (!sessionRunning || events is null || teamsSocket is null || teamsTracker is not null)
        {
            return;
        }

        teamsTracker = new TeamsTracker(time, events, teamsPairing, teamsSocket, AppVersion.Current, TeamsMeetingChanged,
            TeamsNotReachable);
        teamsTracker.Start();
    }

    private void StopTeams()
    {
        teamsTracker?.Dispose();
        teamsTracker = null;
    }

    // On the loop thread, once per drop: the grey hint in place.
    private bool TeamsNotReachable()
    {
        ShowHintInPlace(new Markup($"[grey]{TeamsNotReachableHint}[/]"));
        return true;
    }

    // On the loop thread, for a meeting start (true) or end (false): books on today (never the shown day) through
    // LoadForWrite and Save with the stamp. Not working, an absence day or an unreadable file books nothing and shows
    // nothing; a file changed on disk is a red hint. Returns true when the view must be redrawn.
    private bool TeamsMeetingChanged(bool inMeeting)
    {
        (DateOnly today, TimeOnly now) = Today();
        DayRecord record;
        DayStamp stamp;
        try
        {
            (record, stamp) = LoadForWrite(today);
        }
        catch (DayFileChangedException)
        {
            return TeamsChangedOnDisk(today);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (!inMeeting)
            {
                teamsCall = null;
            }

            return false;
        }

        DayRecord? updated;
        TeamsCall? call = null;
        if (inMeeting)
        {
            (DayRecord Updated, TeamsCall Call)? started = TeamsCallBooking.Start(today, record, now);
            updated = started?.Updated;
            call = started?.Call;
        }
        else
        {
            updated = TeamsCallBooking.End(today, record, now, teamsCall);
        }

        teamsCall = null;
        if (updated is null)
        {
            return false;
        }

        try
        {
            Store.Save(today, updated, stamp);
        }
        catch (DayFileChangedException)
        {
            return TeamsChangedOnDisk(today);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHintInPlace(new Markup($"[red]teams: could not save the day. {Markup.Escape(ex.Message)}[/]"));
            return true;
        }

        teamsCall = call;
        return ShowsToday();
    }

    private bool TeamsChangedOnDisk(DateOnly day)
    {
        ShowHintInPlace(new Markup($"[red]teams: the file for {ReportDate(day)} changed on disk since it was shown. " +
            "The day is reloaded. Nothing was booked.[/]"));
        return true;
    }

    public int Run(string[] args)
    {
        // First of all: --version prints and exits without drawing or touching the data folder.
        if (args.Contains("--version", StringComparer.Ordinal))
        {
            WriteVersion(console, AppVersion.Current);
            return 0;
        }

        // Before anything is drawn, read or written: never fall back to the working directory.
        if (!DayStore.IsValidFolder(Store.Folder))
        {
            string reason;
            if (!string.IsNullOrWhiteSpace(Store.Folder) && DayStore.HasEdgeWhitespace(Store.Folder))
            {
                string shown = EchoText.Markup(Store.Folder);
                reason = folderFromEnvironment
                    ? $"the data folder [bold]\"{shown}\"[/] from {DataFolder.VariableName} starts or ends with whitespace"
                    : $"the data folder [bold]{shown}[/] starts or ends with whitespace";
            }
            else if (folderFromEnvironment)
            {
                reason = $"the data folder [bold]\"{EchoText.Markup(Store.Folder)}\"[/] from {DataFolder.VariableName} is not an absolute path";
            }
            else if (string.IsNullOrWhiteSpace(Store.Folder))
            {
                reason = "the app-data folder could not be found (the path is empty)";
            }
            else
            {
                reason = $"the data folder [bold]{EchoText.Markup(Store.Folder)}[/] is not an absolute path";
            }

            console.MarkupLine($"[red]Times cannot start: {reason}. Nothing was saved.[/]");
            return 2;
        }

        // One Times per data folder: taken before anything is read, drawn or started, released on every way out.
        InstanceLockResult locked = instanceLock.TryAcquire();
        if (locked.Status == InstanceLockStatus.Held)
        {
            console.MarkupLine("[red]Times is already running with this data folder " +
                $"[bold]{EchoText.Markup(Store.Folder)}[/]. Close the other copy first, then start Times again.[/]");
            return 3;
        }

        if (locked.Status == InstanceLockStatus.Failed)
        {
            console.MarkupLine($"[red]Times cannot start: {EchoText.Markup(locked.Reason)} " +
                $"in the data folder [bold]{EchoText.Markup(Store.Folder)}[/]. Nothing was saved.[/]");
            return 4;
        }

        try
        {
            return args.Length > 0 && !args[0].StartsWith('-') ? RunOneShot(args) : RunLocked();
        }
        finally
        {
            instanceLock.Dispose();
        }
    }

    // Commands that need the session (a prompt, the panel, another day or the end of the loop).
    private static readonly string[] SessionOnly = ["quit", "settings", "prev", "next", "today", "update", "import", "teams"];

    // One command from the shell against today: plain lines, no layout, mouse, clock or update check.
    // Exit code 0 on success, 1 on any error.
    private int RunOneShot(string[] args)
    {
        string text = string.Join(' ', args).Trim();
        dayView.Today();
        IRenderable today = RenderDay();

        if (string.Equals(text, "status", StringComparison.OrdinalIgnoreCase))
        {
            console.Write(today);
            return 0;
        }

        string[] words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && string.Equals(words[0], "status", StringComparison.OrdinalIgnoreCase))
        {
            return StatusJsonShot(words);
        }

        if (SessionOnlyName(text) is { } refused)
        {
            console.MarkupLine($"[red]{Markup.Escape(refused)} needs the interactive session. Run times without arguments.[/]");
            return 1;
        }

        oneShot = true;
        CommandResult result = Dispatch(text);
        if (result.Raw is { } raw)
        {
            // Raw for tools: never rendered, wrapped or marked up (report --json).
            console.Profile.Out.Writer.Write(raw);
            console.Profile.Out.Writer.Flush();
            return result.Failed ? 1 : 0;
        }

        foreach (IRenderable? part in new[] { result.Message, result.Hint })
        {
            if (part is not null)
            {
                console.Write(part);
            }
        }

        return result.Failed ? 1 : 0;
    }

    // status --json from the shell: today's state as raw JSON (StatusJson), read-only. Any other argument, or a
    // second --json, is a red usage line; an unreadable day file is one red line. Exit 0 or 1.
    private int StatusJsonShot(string[] words)
    {
        if (words.Length != 2 || words[1] != JsonFlag)
        {
            console.MarkupLine($"[red]status: use [bold]status[/] or [bold]status {JsonFlag}[/], nothing else.[/]");
            return 1;
        }

        DateTime local = time.GetLocalNow().DateTime;
        DateOnly today = DateOnly.FromDateTime(local);
        DayRecord record;
        try
        {
            record = Store.Load(today);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            console.MarkupLine($"[red]status: today's day file cannot be read: {EchoText.Markup(ex.Message)}[/]");
            return 1;
        }

        SettingValues? loaded = LoadSettings(out SettingValues values) is null ? values : null;
        string? holiday = PublicHolidays.NameOf(
            today, HolidaySetting(loaded, SettingsRegistry.HolidayCountryName), HolidaySetting(loaded, SettingsRegistry.HolidayStateName));
        string json = StatusJson.Build(today, record, DailyTarget(loaded), new TimeOnly(local.Hour, local.Minute), holiday,
            CheckInReminder(loaded));
        console.Profile.Out.Writer.Write(json);
        console.Profile.Out.Writer.Flush();
        return 0;
    }

    // True for a command a one-shot refuses as a whole (devops connect is refused by SessionOnlyName on top).
    private static bool IsSessionOnly(Command command) =>
        SessionOnly.Contains(command.Name, StringComparer.OrdinalIgnoreCase);

    internal const string StatusHelpDescription = "Print today's day view, or today's state as JSON with --json";

    internal const string DevOpsOneShotDescription = "Show or set the Azure DevOps link: [import | disconnect] (import: Pro)";

    // help from the shell: only what runs as a one-shot (the SessionOnly rule), a status row (status is not
    // registered, so the session still refuses it) and devops without connect. With an argument, only that
    // command's row; a session-only or unknown name is a red line. Footer: version, then data folder.
    private CommandResult OneShotHelp(string argument)
    {
        string[] words = argument.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        string? typed = words.Length == 0 ? null : words[0];
        string? wanted = typed is null ? null : typed.StartsWith('/') ? typed[1..] : typed;
        Command status = new Command("status", string.Empty, StatusHelpDescription, _ => CommandResult.None);
        Func<Command, bool> include = command => !IsSessionOnly(command)
            && !string.Equals(command.Name, "devops", StringComparison.OrdinalIgnoreCase);
        List<Command> extra = [status];
        if (registry.TryGet("devops", out Command? devops))
        {
            extra.Add(new Command(devops.Name, devops.Alias, DevOpsOneShotDescription, devops.Handler));
        }

        if (wanted is not null)
        {
            Command? only = null;
            if (string.Equals(wanted, status.Name, StringComparison.OrdinalIgnoreCase))
            {
                only = status;
            }
            else if (wanted.Length == 0 || !registry.TryGet(wanted, out only))
            {
                return Hint($"Unknown command [bold]{EchoText.Markup(typed!)}[/]. Type [bold]help[/] to see all commands.");
            }
            else if (IsSessionOnly(only))
            {
                return Hint($"{Markup.Escape(only.Name)} needs the interactive session. Run times without arguments.");
            }

            string name = only.Name;
            Func<Command, bool> listed = include;
            include = command => listed(command) && string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase);
            extra = extra.Where(command => string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        IRenderable footer = new Rows(
            new Markup($"[grey]Version:[/] {Markup.Escape(AppVersion.Current)}"),
            RenderDataFolder());
        return new CommandResult(registry.RenderHelp(footer, include, extra), hideQuicklist: true);
    }

    // The name of the session-only command a one-shot line starts with, or null.
    private string? SessionOnlyName(string text)
    {
        string[] words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return null;
        }

        string token = words[0].StartsWith('/') ? words[0][1..] : words[0];
        if (!registry.TryGet(token, out Command? command))
        {
            return null;
        }

        if (IsSessionOnly(command))
        {
            return command.Name;
        }

        return string.Equals(command.Name, "devops", StringComparison.OrdinalIgnoreCase) && words.Length > 1
            && string.Equals(words[1], "connect", StringComparison.OrdinalIgnoreCase)
            ? "devops connect"
            : null;
    }

    private int RunLocked()
    {
        // The outcome of an update a previous run started, then the one start-up check, outside the loop.
        string? pending = UpdateApplier.ReadOutcome(Store.Folder, updates?.RunningVersion ?? AppVersion.Current);
        if (updates is not null)
        {
            startupCheck = updates.StartBackground(UpdateMode(), UpdateChannel(), Store.Folder);
        }

        // Mouse reporting is on only while the loop runs: off again on every exit, even an exception.
        mouse?.Enable();

        // The live clock ticks only through the background events; it is disposed on every way out.
        LiveClock? clock = events is not null && liveClock ? new LiveClock(time, events, Tick) : null;
        try
        {
            if (clock is not null)
            {
                PrimeAlerts();
            }

            clock?.Start();
            sessionRunning = true;
            if (teamsPairing.Exists)
            {
                StartTeams();
            }

            return Loop(pending is null ? null : new Markup(pending));
        }
        finally
        {
            sessionRunning = false;
            StopTeams();
            clock?.Dispose();
            mouse?.Disable();
        }
    }

    private int Loop(IRenderable? startHint)
    {
        LineEditor editor = new LineEditor(console, registry, KeepOutOfHistory, watchResize);
        IRenderable? message = null;
        IRenderable? hint = startHint;
        bool hideQuicklist = false;

        while (true)
        {
            Draw(message, hint, hideQuicklist);

            // The cursor starts right after the prompt, on the placeholder's first character, not after it.
            InputGeometry geometry = Geometry();
            PlaceCursor();
            string? input = editor.ReadLine(geometry.Column, geometry.Line, geometry.Width, geometry.Popup, Placeholder, Scroll,
                ShowPasteCut, events, ApplyEvent, Resize, geometry.Hidden);
            if (input is null)
            {
                return 0;
            }

            CommandResult result = Dispatch(input);
            if (result.Quit)
            {
                console.Clear(home: true);
                InstallStaged();
                return 0;
            }

            if (connectOrganization is { } organization)
            {
                connectOrganization = null;
                if (ReadToken(editor, organization) is not { } connected)
                {
                    return 0;
                }

                result = connected;
            }

            if (pendingImport is { } import)
            {
                pendingImport = null;
                if (AskImportConflicts(editor, import) is not { } imported)
                {
                    return 0;
                }

                result = imported;
            }

            if (pendingTimesheet is { } sheetRun)
            {
                pendingTimesheet = null;
                if (AskReplaceTimesheet(editor, sheetRun) is not { } replaced)
                {
                    return 0;
                }

                result = replaced;
            }

            if (pendingMeetings is { } meetingsRun)
            {
                pendingMeetings = null;
                if (AskMeetings(editor, meetingsRun) is not { } booked)
                {
                    return 0;
                }

                result = booked;
            }

            if (pendingPlan is { } planRun)
            {
                pendingPlan = null;
                if (AskPlan(editor, planRun) is not { } planned)
                {
                    return 0;
                }

                result = planned;
            }

            if (openSettings)
            {
                openSettings = false;
                if (!RunSettings(editor))
                {
                    return 0;
                }
            }

            message = result.Message;
            hint = result.Hint;
            hideQuicklist = result.HideQuicklist && result.Message is not null;
        }
    }

    private CommandResult Dispatch(string input)
    {
        string text = input.Trim();
        if (text.Length == 0)
        {
            return CommandResult.None;
        }

        int split = text.IndexOfAny([' ', '\t']);
        string token = split < 0 ? text : text[..split];
        string argument = split < 0 ? string.Empty : text[(split + 1)..].Trim();

        // One leading '/' is still accepted (old habit); only one, so "//help" stays unknown.
        string name = token.StartsWith('/') ? token[1..] : token;
        if (name.Length == 0 || !registry.TryGet(name, out Command? command))
        {
            return Hint($"Unknown command [bold]{EchoText.Markup(token)}[/]. Type [bold]help[/] to see all commands.");
        }

        try
        {
            // The data-folder footer belongs to the app, not to the shared registry, so it is passed in here.
            if (string.Equals(command.Name, "help", StringComparison.OrdinalIgnoreCase))
            {
                if (oneShot)
                {
                    return OneShotHelp(argument);
                }

                return new CommandResult(registry.RenderHelp(RenderHelpFooter()), hideQuicklist: true);
            }

            return command.Handler(argument);
        }
        catch (Exception ex)
        {
            return Hint($"{Markup.Escape(command.Name)} failed: {Markup.Escape(ex.Message)}");
        }
    }

    private static CommandResult Hint(string markup) => CommandResult.Error(markup);

    // The lines under the help table: the day view codes, the running version, then the data folder
    // (always last).
    private IRenderable RenderHelpFooter() =>
        new Rows(
            new Markup(DayViewCodes),
            new Markup($"[grey]Version:[/] {Markup.Escape(AppVersion.Current)}"),
            RenderDataFolder());

    private const string DayViewCodes =
        "[grey]Day view codes:[/] [steelblue1]AR[/] arrival · [steelblue1]LE[/] leaving · [steelblue1]BS[/] break start · "
        + "[steelblue1]BE[/] break end · [steelblue1]CP[/] checkpoint · [grey]✓[/] booked";

    // The line under the help table, so the user can always tell where the day files are.
    private Markup RenderDataFolder()
    {
        string source = folderFromEnvironment ? $" [grey](from {DataFolder.VariableName})[/]" : string.Empty;
        return new Markup($"[grey]Data folder:[/] {EchoText.Markup(Store.Folder)}{source}");
    }

    // While help or projects output is shown (hideQuicklist), the quicklist panel is left out so the
    // output fits; projects shows the full list anyway. It comes back with the next command.
    // The top area is rendered once here and starts unscrolled.
    private void Draw(IRenderable? message, IRenderable? hint, bool hideQuicklist)
    {
        shownMessage = message;
        shownHideQuicklist = hideQuicklist;
        SetTop(RenderTop(message, hideQuicklist));
        TakeStartupStaged();
        frameHint = StartupHint(hint) ?? Text.Empty;
        offset = 0;
        DrawFull();
    }

    // The top area's content: the quicklist (unless hidden), the day view, then the message, if any.
    private IRenderable RenderTop(IRenderable? message, bool hideQuicklist)
    {
        List<IRenderable> parts = [];
        if (!hideQuicklist)
        {
            parts.Add(RenderQuicklist());
        }

        parts.Add(RenderDay());
        if (message is not null)
        {
            parts.Add(Text.Empty);
            parts.Add(message);
        }

        return new Rows(parts);
    }

    // Called by the line editor after a background event changed the view: renders the top area again
    // (quicklist, day, the same message) and rewrites only its rows in place, like a scroll. The hint
    // rows, the input box and the scroll offset stay (the offset clamped if the content got shorter);
    // the editor then draws the popup and the input line on top. Returns true: rows were rewritten.
    private bool ApplyEvent()
    {
        SetTop(RenderTop(shownMessage, shownHideQuicklist));
        if (TooSmall)
        {
            return false;
        }

        int topHeight = TopHeight;
        offset = Math.Min(offset, TopArea.MaxOffset(topLines.Count, topHeight));
        frame = RenderFrame();
        for (int row = 1; row <= topHeight; row++)
        {
            RestoreRow(row);
        }

        return true;
    }

    private void SetTop(IRenderable top) =>
        topLines = Segment.SplitLines(top.Render(RenderOptions.Create(console, console.Profile.Capabilities), Math.Max(1, console.Profile.Width)));

    // Called by the line editor (and the settings panel) after the terminal size changed: renders what
    // is showing again at the new size (the settings panel with its selection in view, or the top area
    // with the last message and hidden-quicklist flag), keeps the hint (re-wrapped) and the offset
    // (clamped), and redraws the whole screen. Returns where the input line and popup now go.
    private InputGeometry Resize()
    {
        if (shownSettings is { } view)
        {
            SetTop(SettingsPanel.Render(settings, view.Values, view.Selected, view.Unreadable));
            offset = settings.Settings.Count == 0 || TooSmall
                ? offset
                : TopArea.OffsetShowing(SettingsPanel.LineOf(view.Selected, view.Unreadable is not null, view.Values.Fallbacks.Count), topLines.Count, TopHeight, offset);
        }
        else
        {
            SetTop(RenderTop(shownMessage, shownHideQuicklist));
            offset = TooSmall ? offset : Math.Min(offset, TopArea.MaxOffset(topLines.Count, TopHeight));
        }

        DrawFull();
        PlaceCursor();
        return Geometry();
    }

    // Where the input line and the popup go at the current size. Inside the panel: border + 1 padding on
    // the left, then the prompt. The popup ends on the last hint row (just above the input box) and grows
    // upwards over the others. Hidden while the window is too small for the layout.
    private InputGeometry Geometry()
    {
        int height = console.Profile.Height;
        int width = console.Profile.Width;
        PopupArea popup = new PopupArea(height - InputHeight, width, RestoreRow);
        return new InputGeometry(InputColumn, height - 1, width - InputColumn - 2, popup, TooSmall);
    }

    // True while the terminal is below MinWidth × MinHeight: only the too-small line is drawn.
    private bool TooSmall => console.Profile.Width < MinWidth || console.Profile.Height < MinHeight;

    // Puts the cursor after the prompt, unless the window is too small (then nothing is written).
    private void PlaceCursor()
    {
        if (!TooSmall)
        {
            console.Cursor.SetPosition(InputColumn, InputLine);
        }
    }

    // The rows the screen now shows: the whole layout, or none while the window is too small.
    private List<SegmentLine> Relayout() => TooSmall ? [] : RenderFrame();

    // Clears the screen and writes only the grey too-small line on row 1, cut to the width. With a width
    // or height of 0 or less nothing is written at all.
    private void DrawTooSmall()
    {
        int width = console.Profile.Width;
        if (width <= 0 || console.Profile.Height <= 0)
        {
            return;
        }

        console.Clear(home: true);
        string shown = TooSmallText.Length > width ? TooSmallText[..width] : TooSmallText;
        console.Write(new Text(shown, new Style(Color.Grey)));
    }

    // Clears the screen and writes the whole layout for the current top lines, offset and hint (or only
    // the too-small line while the window is below MinWidth × MinHeight).
    private void DrawFull()
    {
        if (TooSmall)
        {
            frame = [];
            DrawTooSmall();
            return;
        }

        frame = RenderFrame();
        console.Clear(home: true);
        console.Write(new SegmentsRenderable(frame.SelectMany(l => l.Append(Segment.LineBreak)).SkipLast(1)));
    }

    private int TopHeight => console.Profile.Height - HintHeight - InputHeight;

    private int HintHeight => HintRows().Count;

    // The current hint wrapped at the terminal width, one entry per hint row: at least 1 row, at most
    // MaxHintRows, and more than 1 only while the top area keeps MinTopRowsForWrap rows. A hint that
    // needs more rows than it gets ends its last shown row in a grey ….
    private List<SegmentLine> HintRows()
    {
        int width = console.Profile.Width;
        int height = console.Profile.Height;
        if (ReferenceEquals(hintRowsFor, frameHint) && hintRowsWidth == width && hintRowsHeight == height)
        {
            return hintRows;
        }

        List<SegmentLine> lines = Segment.SplitLines(frameHint.Render(RenderOptions.Create(console, console.Profile.Capabilities), width));
        int rows = Math.Min(Math.Min(lines.Count, MaxHintRows), Math.Max(1, height - InputHeight - MinTopRowsForWrap));
        rows = Math.Max(1, rows);
        List<SegmentLine> shown = lines.Take(rows).ToList();
        while (shown.Count < rows)
        {
            shown.Add(new SegmentLine());
        }

        if (lines.Count > rows)
        {
            shown[^1] = WithEllipsis(shown[^1], width);
        }

        hintRowsFor = frameHint;
        hintRowsWidth = width;
        hintRowsHeight = height;
        hintRows = shown;
        return shown;
    }

    // The line cut to leave room for one cell, without trailing whitespace, followed by a grey ….
    private static SegmentLine WithEllipsis(SegmentLine line, int width)
    {
        List<Segment> segments = Segment.Truncate(line, Math.Max(0, width - 1)).ToList();
        while (segments.Count > 0)
        {
            Segment last = segments[^1];
            string trimmed = last.Text.TrimEnd();
            if (trimmed.Length == last.Text.Length)
            {
                break;
            }

            segments.RemoveAt(segments.Count - 1);
            if (trimmed.Length > 0)
            {
                segments.Add(new Segment(trimmed, last.Style));
                break;
            }
        }

        SegmentLine result = new SegmentLine();
        result.AddRange(segments);
        result.Add(new Segment("\u2026", new Style(Color.Grey)));
        return result;
    }

    // Lays out the whole screen for the current top lines, offset and hint, one entry per row.
    private List<SegmentLine> RenderFrame()
    {
        Panel input = new Panel(new Markup($"[steelblue1]{Markup.Escape(Prompt)}[/][grey]{Markup.Escape(framePlaceholder)}[/]"))
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.SteelBlue1)
            .Expand();

        IRenderable content = new SegmentsRenderable(topLines.SelectMany(l => l.Append(Segment.LineBreak)).SkipLast(1));
        List<SegmentLine> hintLines = HintRows();
        IRenderable hint = new SegmentsRenderable(hintLines.SelectMany(l => l.Append(Segment.LineBreak)).SkipLast(1));
        Layout layout = new Layout("Root").SplitRows(
            new Layout("Day", TopArea.Fit(content, TopHeight, offset)),
            new Layout("Hint", hint).Size(hintLines.Count),
            new Layout("Input", input).Size(InputHeight));

        return Segment.SplitLines(layout.GetSegments(console));
    }

    // Moves the top area one page or one wheel notch (WheelLines) up (-1) or down (+1) and rewrites
    // only its rows in place. Returns false, writing nothing, if the offset stays the same (at the
    // top, at the bottom, or it fits).
    private bool Scroll(int direction, ScrollStep step)
    {
        if (TooSmall)
        {
            return false;
        }

        int topHeight = TopHeight;
        int lines = step == ScrollStep.Wheel ? WheelLines : TopArea.PageSize(topHeight);
        int next = Math.Clamp(offset + (direction * lines), 0, TopArea.MaxOffset(topLines.Count, topHeight));
        if (next == offset)
        {
            return false;
        }

        offset = next;
        frame = RenderFrame();
        for (int row = 1; row <= topHeight; row++)
        {
            RestoreRow(row);
        }

        return true;
    }

    // The settings panel, modal in place of the quicklist and day view, until Esc (true) or the end of
    // the input (false). Opening and closing it reads settings.json but never writes it. Every change
    // reloads the file first and saves at once; a file that cannot be read is never overwritten.
    private bool RunSettings(LineEditor editor)
    {
        int selected = 0;
        string? unreadable = LoadSettings(out SettingValues values);
        offset = 0;
        try
        {
            return RunSettingsPanel(editor, selected, unreadable, values);
        }
        finally
        {
            shownSettings = null;
        }
    }

    private bool RunSettingsPanel(LineEditor editor, int selected, string? unreadable, SettingValues values)
    {
        ShowSettings(values, selected, unreadable, null, full: true);
        while (true)
        {
            ConsoleKeyInfo? read = editor.ReadKey(resized: () => Resize());
            if (read is null)
            {
                return false;
            }

            ConsoleKeyInfo key = read.Value;
            if (key.Key == ConsoleKey.Escape)
            {
                return true;
            }

            int count = settings.Settings.Count;
            if (count == 0)
            {
                continue;
            }

            bool control = (key.Modifiers & ConsoleModifiers.Control) != 0;
            int moved = key.Key switch
            {
                ConsoleKey.UpArrow when !control => Math.Max(0, selected - 1),
                ConsoleKey.DownArrow when !control => Math.Min(count - 1, selected + 1),
                _ => selected,
            };

            if (moved != selected)
            {
                selected = moved;
                ShowSettings(values, selected, unreadable, null, full: false);
                continue;
            }

            if (key.Key is not (ConsoleKey.Enter or ConsoleKey.Spacebar) && key.KeyChar != ' ')
            {
                continue;
            }

            Setting setting = settings.Settings[selected];
            IRenderable? hint;
            if (setting.Kind == SettingKind.Number)
            {
                unreadable = LoadSettings(out values);
                if (unreadable is not null)
                {
                    hint = NotSaved();
                }
                else
                {
                    string? text = EditNumber(editor, setting, values, selected, out bool cancelled);
                    if (text is null)
                    {
                        return false;
                    }

                    if (cancelled)
                    {
                        hint = null;
                    }
                    else if (TryParseWhole(text, out int number) && setting.Accepts(number))
                    {
                        hint = ChangeSetting(setting, _ => number, ref values, ref unreadable);
                    }
                    else
                    {
                        hint = Hint($"settings: [bold]{EchoText.Markup(setting.Name)}[/] takes a whole number from " +
                            $"{setting.Min.ToString(CultureInfo.InvariantCulture)} to {setting.Max.ToString(CultureInfo.InvariantCulture)}.").Hint;
                    }
                }
            }
            else
            {
                hint = ChangeSetting(setting, current => NextValue(setting, current.Get(setting.Name)), ref values, ref unreadable);
            }

            ShowSettings(values, selected, unreadable, hint, full: false);
        }
    }

    // Reloads settings.json, sets the setting to next(fresh values) and saves at once. Returns the
    // hint to show (null on success). A file that cannot be read or a failed save leaves values
    // as the file has them and writes nothing.
    private IRenderable? ChangeSetting(Setting setting, Func<SettingValues, object> next, ref SettingValues values, ref string? unreadable)
    {
        unreadable = LoadSettings(out values);
        if (unreadable is not null)
        {
            return NotSaved();
        }

        SettingValues updated = values.With(setting.Name, next(values));
        try
        {
            settingsStore.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Hint($"settings: could not save the settings. {Markup.Escape(ex.Message)}").Hint;
        }

        values = updated;
        return null;
    }

    // The panel already shows why the file cannot be read, so the hint stays short enough to fit.
    private static IRenderable? NotSaved() =>
        Hint("settings: the settings cannot be read (see above). Nothing was saved.").Hint;

    // On/off flips; a choice moves to the next option, wrapping.
    private static object NextValue(Setting setting, object current) => setting.Kind switch
    {
        SettingKind.OnOff => !(bool)current,
        SettingKind.Choice => setting.Options[(IndexOf(setting.Options, (string)current) + 1) % setting.Options.Count],
        _ => current,
    };

    private static int IndexOf(IReadOnlyList<string> options, string option)
    {
        for (int i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i], option, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    // Reads a number for setting in the input box, with a grey placeholder naming the range. Returns
    // null if the input ended; cancelled is set when Esc ended the edit.
    private string? EditNumber(LineEditor editor, Setting setting, SettingValues values, int selected, out bool cancelled)
    {
        framePlaceholder = $"{setting.Name}: a whole number from {setting.Min.ToString(CultureInfo.InvariantCulture)} " +
            $"to {setting.Max.ToString(CultureInfo.InvariantCulture)} · Esc cancels";
        try
        {
            ShowSettings(values, selected, null, null, full: false);
            int width = console.Profile.Width;
            return editor.ReadValue(InputColumn, InputLine, width - InputColumn - 2, framePlaceholder, out cancelled, ShowPasteCut,
                resized: Resize, hidden: TooSmall);
        }
        finally
        {
            framePlaceholder = Placeholder;
        }
    }

    // A whole number: optional leading '-', invariant ASCII digits, surrounding whitespace trimmed.
    internal static bool TryParseWhole(string text, out int number)
    {
        number = 0;
        string trimmed = text.Trim();
        int start = trimmed.StartsWith('-') ? 1 : 0;
        if (trimmed.Length == start || !trimmed[start..].All(char.IsAsciiDigit))
        {
            return false;
        }

        return int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
    }

    // Loads the settings. Returns null, or the reason the file cannot be read (values are then the defaults).
    private string? LoadSettings(out SettingValues values)
    {
        try
        {
            values = settingsStore.Load(settings);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            values = SettingValues.Defaults(settings);
            return ex.Message;
        }
    }

    // Draws the settings panel in the top area, scrolled so the selected row is in view, and the hint.
    // full clears the screen first; otherwise every row is rewritten in place. The cursor ends in the input box.
    private void ShowSettings(SettingValues values, int selected, string? unreadable, IRenderable? hint, bool full)
    {
        // The hint first: its height sets the top area's rows, which the offset must keep the selected row in.
        frameHint = hint ?? Text.Empty;
        shownSettings = new SettingsView(values, selected, unreadable);
        SetTop(SettingsPanel.Render(settings, values, selected, unreadable));
        offset = settings.Settings.Count == 0 || TooSmall
            ? 0
            : TopArea.OffsetShowing(SettingsPanel.LineOf(selected, unreadable is not null, values.Fallbacks.Count), topLines.Count, TopHeight, offset);
        if (full)
        {
            DrawFull();
        }
        else
        {
            frame = Relayout();
            for (int row = 1; row <= frame.Count; row++)
            {
                RestoreRow(row);
            }
        }

        PlaceCursor();
    }

    /// <summary>What the open settings panel shows: the values, the selected row and why the file cannot be read (or null).</summary>
    private sealed class SettingsView
    {
        public SettingsView(SettingValues values, int selected, string? unreadable)
        {
            Values = values;
            Selected = selected;
            Unreadable = unreadable;
        }

        public SettingValues Values { get; }

        public int Selected { get; }

        public string? Unreadable { get; }
    }

    // Inside the input panel: border + 1 padding on the left, then the prompt.
    private static int InputColumn => 3 + Prompt.Length;

    private int InputLine => console.Profile.Height - 1;

    // Reloads projects.json on every redraw, so a project added a moment ago shows up. Never writes.
    private IRenderable RenderQuicklist()
    {
        try
        {
            return QuicklistPanel.Render(projectStore.Load());
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return QuicklistPanel.RenderUnreadable(
                $"The project list cannot be read: {Markup.Escape(ex.Message)}",
                Markup.Escape(UnreadableProjectsNextStep));
        }
    }

    // The daily-target setting, read from settings.json on every redraw. A missing or broken file, or
    // a registry without the setting, gives the default (8:00). Reading never writes the file.
    private TimeSpan DailyTarget() => DailyTarget(LoadSettings(out SettingValues values) is null ? values : null);

    // The daily-target setting from values already read, or the default for null (a broken file).
    private TimeSpan DailyTarget(SettingValues? values)
    {
        int minutes = SettingsRegistry.DailyTargetDefault;
        if (values is not null && settings.TryGet(SettingsRegistry.DailyTargetName, out Setting setting) && setting.Kind == SettingKind.Number)
        {
            int value = values.Number(SettingsRegistry.DailyTargetName);
            if (value >= 0 && value <= SettingsRegistry.DailyTargetMax)
            {
                minutes = value;
            }
        }

        return TimeSpan.FromMinutes(minutes);
    }

    // The vacation-days setting, read from settings.json at each call. A missing or broken file, an
    // out-of-range value or a registry without the setting gives the default (30). Reading never writes the file.
    private int VacationDays()
    {
        int days = SettingsRegistry.VacationDaysDefault;
        if (LoadSettings(out SettingValues values) is null
            && settings.TryGet(SettingsRegistry.VacationDaysName, out Setting setting) && setting.Kind == SettingKind.Number)
        {
            int value = values.Number(SettingsRegistry.VacationDaysName);
            if (value >= 0 && value <= SettingsRegistry.VacationDaysMax)
            {
                days = value;
            }
        }

        return days;
    }

    // The checkin-reminder setting from already loaded values: null for off, its time otherwise; missing, broken,
    // unregistered or not a time: 9:30.
    private TimeOnly? CheckInReminder(SettingValues? values)
    {
        string option = SettingsRegistry.CheckInReminderDefault;
        if (values is not null && settings.TryGet(SettingsRegistry.CheckInReminderName, out Setting setting)
            && setting.Kind == SettingKind.Choice)
        {
            option = values.Choice(SettingsRegistry.CheckInReminderName);
        }

        if (option == SettingsRegistry.CheckInReminderOff)
        {
            return null;
        }

        return TimeOnly.TryParseExact(option, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly time)
            ? time
            : new TimeOnly(9, 30);
    }

    // A holiday Choice setting from already loaded values, or none when they are missing, broken or it is not registered.
    private string HolidaySetting(SettingValues? values, string name)
    {
        if (values is not null && settings.TryGet(name, out Setting setting) && setting.Kind == SettingKind.Choice)
        {
            return values.Choice(name);
        }

        return PublicHolidays.None;
    }

    private IRenderable RenderDay()
    {
        try
        {
            DateOnly shown = dayView.Current;
            shownDay = shown;
            shownStamp = null;
            (DayRecord day, DayStamp stamp) = Store.LoadWithStamp(shown);
            shownStamp = stamp;
            SettingValues? loaded = LoadSettings(out SettingValues values) is null ? values : null;
            TimeSpan target = DailyTarget(loaded);
            WorkingTimeCheckOptions options = CheckOptions(loaded);

            // Only today is live: one clock read gives both the date and the minute.
            DateTime local = time.GetLocalNow().DateTime;
            TimeOnly? now = shown == DateOnly.FromDateTime(local) ? new TimeOnly(local.Hour, local.Minute) : null;
            DayRecord? previous = shown == DateOnly.MinValue ? null : TryLoadDayQuietly(shown.AddDays(-1));
            WorkingTimeChecks checks = WorkingTimeChecks.Check(day, previous, options, now);
            IReadOnlyList<DateOnly> week = WorkingTimeChecks.WeekWarnings(
                shown, date => date == shown ? day : TryLoadDayQuietly(date), options, now);
            string? holiday = PublicHolidays.NameOf(
                shown, HolidaySetting(loaded, SettingsRegistry.HolidayCountryName), HolidaySetting(loaded, SettingsRegistry.HolidayStateName));
            DateOnly monthStart = new DateOnly(shown.Year, shown.Month, 1);
            DateOnly monthEnd = monthStart.AddDays(DateTime.DaysInMonth(shown.Year, shown.Month) - 1);
            int homeOffice = HomeOfficeCount.Calculate(Store, monthStart, monthEnd);
            return dayView.Render(
                day, target, FlexitimeBalance.Compute(Store, shown, target, now, dayRecords), now, checks, week, holiday, homeOffice);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return dayView.RenderUnreadable(Markup.Escape(ex.Message));
        }
    }

    // Called by the line editor when a paste was cut: shows its hint in place.
    private void ShowPasteCut() => ShowHintInPlace(new Markup(PasteCutHint));

    // Shows a hint on the hint rows in place, without a clear. If the hint keeps the same number of rows,
    // only those are rewritten; otherwise the top area changes size too, so every row is rewritten except
    // the input line, which holds the typed text the editor redraws next (with the popup, if open). The next
    // full redraw shows the hint it is given, as always.
    private void ShowHintInPlace(IRenderable hint)
    {
        if (TooSmall)
        {
            // Nothing is drawn now; the hint shows once the window is big enough again.
            frameHint = hint;
            return;
        }

        int before = HintHeight;
        frameHint = hint;
        int after = HintHeight;
        int bottom = console.Profile.Height - InputHeight;
        if (after == before)
        {
            frame = RenderFrame();
            for (int row = bottom - after + 1; row <= bottom; row++)
            {
                RestoreRow(row);
            }

            return;
        }

        offset = Math.Min(offset, TopArea.MaxOffset(topLines.Count, TopHeight));
        frame = RenderFrame();
        for (int row = 1; row <= frame.Count; row++)
        {
            if (row != InputLine)
            {
                RestoreRow(row);
            }
        }

        console.Cursor.SetPosition(InputColumn, InputLine);
    }

    // Redraws one screen row (1-based) with what the last frame had there.
    private void RestoreRow(int row)
    {
        if (row < 1 || row > frame.Count)
        {
            return;
        }

        console.Cursor.SetPosition(1, row);
        console.Write(new SegmentsRenderable(frame[row - 1]));
    }

    /// <summary>Writes already rendered segments as they are.</summary>
    private sealed class SegmentsRenderable : IRenderable
    {
        private readonly List<Segment> segments;

        public SegmentsRenderable(IEnumerable<Segment> segments)
        {
            this.segments = segments.ToList();
        }

        public Measurement Measure(RenderOptions options, int maxWidth) => new(maxWidth, maxWidth);

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth) => segments;
    }
}
