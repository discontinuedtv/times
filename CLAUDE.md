# Times — conventions

Every factory agent reads this file before working on Times. Keep it short and accurate.

- **What it is:** a C# console app that helps tracking times used on projects. The user checks in, checks out and books breaks and can also add checkpoints that are later transfered into azure devops work items for controlling purposes.
- **How it runs:** the app stays open in the terminal until the user closes it (an interactive
  session). `times <command ...>` (first argument not starting with `-`) is a one-shot: `App.RunOneShot`
  runs that line through `Dispatch` against today, prints plain lines (no layout, mouse or clock), exits 0, or 1 on
  an error (`CommandResult.Failed`); `status` (and `status --json`, see Tray app) is one-shot only; session-only commands are refused; one-shot `help [command]` (`App.OneShotHelp`) lists only the non-session-only commands (same `SessionOnly` list) plus a synthetic `status` row, `devops` without `connect`, and a Version/Data folder footer without day view codes. The current day's view sits above an
  **input box at the bottom of the screen**, in the style of the GitHub Copilot CLI: a bordered
  prompt line where the user types commands.
  - Commands are bare words (e.g. `arrive 8:15`); one leading `/` is still accepted and stripped
    before the lookup (only one, so a double `/` is an unknown command). Names are registered
    without `/`, and `Register` rejects a name that is empty, starts with `/` or holds whitespace.
    The set of commands (the "palette") grows feature by feature. Each feature adds its commands
    to a single command registry (name, alias, short description, handler), and `help` lists
    whatever is registered. Every command has a required, unique alias of 1–2 ASCII letters (`a` for
    `arrive`, `cp` for `checkpoint`); `Register` rejects an alias that clashes (ignoring case) with
    any name or alias. `TryGet` and the popup's `Match` accept the alias (exact alias first, prefix
    only, no typo matching); Tab completion stays on names. `help` and popup rows show the alias in
    `steelblue1`. Unknown commands and other validation errors show a short `[red]` hint on the line
    **just above the input box** (not at the top of the screen) and never crash the loop.
  - **How the box is built** (no extra packages): a Spectre `Layout` that fills the terminal,
    with the quicklist panel (`QuicklistPanel`, a `Projects` panel with a grey border, a bold
    steelblue1 header and the `#id` in grey, reloaded from `projects.json` on every redraw, at
    most 5 content lines; left out while `help` or `projects` output is shown, via
    `CommandResult.HideQuicklist`) and the day view on top, both fitted by `TopArea.Fit`, then
    the hint rows (the hint wrapped at the terminal width onto 1 to 3 rows, `App.MaxHintRows`; more than 1
    only while the top area keeps 4 rows; a cut hint ends its last row in a grey `…`; the rows come out
    of the top area, never moving the input box), and a 3-line bordered input panel at the bottom; the
    empty input line shows a grey `Type help for commands` placeholder after the prompt, and a
    line wider than the box shows its tail behind a grey leading `…`.
    After each command, clear the screen and redraw the whole layout. Input is read by our own
    small line editor, using `console.Cursor.SetPosition` and
    `console.Input.ReadKey(intercept: true)`: typing, Backspace, Enter, Esc (close the popup if
    it is open, otherwise clear the line), Tab (complete a command name from the registry,
    keeping a leading `/` if one was typed; if several match, extend to their common prefix and
    list them in the popup with a grey count footer; nothing on an empty line) and ↑/↓ (history). Don't use Spectre's `Live` display: it can't run while we read input.
  - **Scrolling:** the top area is a scrollable window (`TopArea.Fit(content, height, offset)`;
    `TopArea.MaxOffset` and `TopArea.PageSize` hold the rule). When it is taller than its rows (and
    has at least 3), grey cues show `↑ N more lines above · PgUp / Ctrl+↑` on its first row and
    `↓ N more lines below · PgDn / Ctrl+↓` on its last (`1 more line` when one line is hidden).
    PageUp/PageDown, Shift+PageUp/PageDown and Ctrl+↑/↓ (for macOS Terminal) move it by a page
    (height - 2 lines); plain ↑/↓ stay history. Like the
    popup, a scroll redraws in place: only the top-area rows, then the popup (if open) and the input
    line. The offset goes back to 0 on every full redraw (after every Enter).
    The mouse wheel moves it by 3 lines per notch through the same in-place redraw: `App.Run` turns
    terminal mouse reporting on (`MouseReporting`, SGR `ESC[?1000h ESC[?1006h`) before the first draw
    and off in a `finally` on every exit (Program.cs also turns it off on Ctrl+C and process exit).
    The line editor reads the `ESC [ …` sequence after an Esc that has a `[` waiting and decodes it
    with `MouseInput`; a lone Esc stays Esc. On Windows, `WindowsConsole.cs` sets the console input
    mode and turns wheel records into the same SGR keys. A sequence longer than `MouseInput.MaxKeys`
    (32) is read to its final `@`–`~` character and dropped whole, never typed.
    `MouseReporting` also turns bracketed paste on and off (`ESC[?2004h` / `ESC[?2004l`): the editor
    appends the text between `ESC[200~` and `ESC[201~` to the line in one step (line breaks and Tab
    become one space each, other control characters and `ESC [` sequences are dropped), never submitting it.
    A paste keeps at most 4096 characters (`LineEditor.MaxPasteLength`, counted after that clean-up, never
    half a surrogate pair); the rest is read to `ESC[201~` and dropped, and a red hint on the hint rows says so (in place; if the hint's row count changes, every row but the input line is rewritten in place).
  - **Command popup:** while the line is non-empty and does not start with whitespace (after Esc:
    closed until the line is empty again; a lone `/` lists every command), a popup just above the input box lists the
    registered commands with their descriptions, filtered by what was typed and ranked by
    Levenshtein distance so typos still match. The popup is the one thing redrawn **while
    typing**: the line editor redraws only the popup's rows and the input line in place (via
    `Cursor.SetPosition`), never the whole layout. Everything else redraws only after a command.
  - **Background events:** `IBackgroundEvents` (`BackgroundEvents.cs`; production `BackgroundEventQueue`,
    `ConcurrentQueue` plus a wake signal, polling `keyAvailable` at most every 50 ms) lets other threads `Post` a
    `BackgroundEvent`. The queue is bounded (`DefaultCapacity` 64, exact `Interlocked` count): a post to a full queue
    is refused (the newest event is dropped, never applied, no wake) and `Post` returns `false`. Only
    `LineEditor.ReadLine` (given `events` and `applied`) drains it, on the loop thread, before each fresh key: wait,
    apply all in FIFO order (a throwing event is dropped), call `applied` for those that changed the view, then
    redraw popup and line. `App.ApplyEvent` re-renders the top area with the last message and
    hidden-quicklist flag and rewrites only its rows in place (offset kept, clamped). `ReadValue`, `ReadKey`, the
    settings panel and the token prompt never apply events. `App` takes an optional `events`; `Program.cs` passes
    a `BackgroundEventQueue` and `liveClock: true`. Tests use `ScriptedEvents` (releases events on the n-th wait, never
    blocks), `ObservedEvents` (records each applied event's result) and `HookedInput`.
    - **Live clock:** `LiveClock` (started by `App.Run` only with `events` and `liveClock`, disposed in its `finally`) arms a
      one-shot `TimeProvider.CreateTimer` due at the next local minute boundary, re-armed from the clock on each fire, and
      posts one tick per fire; an `Interlocked` pending flag keeps at most one tick queued (cleared again when the
      queue refuses the tick, so the next fire posts). A tick returns `true` (so `ApplyEvent` redraws the top area in
      place) only while `dayView.Current` is today; after midnight the shown day stays and stops ticking.
      On today, `App.RenderDay` passes the current minute to `DayView.Render` and `FlexitimeBalance.Compute`:
      while `DayRecord.IsWorking` (and the minute is not before the last entry) a `now` row (grey `now`, steelblue1 `HH:mm`,
      `left` from `TimeLeftAt`) follows the last entry, and `day`/`balance` use `WorkTimeAt(now)`; otherwise the view is as
      before. Tests fire timers by hand through `SettableTimeProvider.Timers` (`ManualTimer`).
    - **End-of-day alerts:** each tick runs `App.Tick()`: `EndOfDayAlerts.Check` against **today's** file (not the shown day;
      unreadable or missing: nothing) with `daily-target` and the `OnOff` settings `alert-target`/`alert-limit` (read per tick;
      missing, broken or unregistered: on). While today `IsWorking`, `Target` fires at the target (above 0) and `Limit` at
      `LimitWarning` (9:45), each at most once per date and session; a fire writes one `ControlCode("\a")` and shows the hint
      (green `Daily target H:mm reached.`, yellow `! 15 minutes left until 10 hours of work.`) through `ShowHintInPlace`
      (shared with the paste-cut hint). `Run` calls `Prime` (with the two on/off values) before the first draw, so a start past a threshold stays silent for an alert that is on; an alert that is off at start stays unmarked and rings once at the next tick after it is switched on.
  - **Resize:** `LineEditor.ReadLine`/`ReadValue` (callback returns the new `InputGeometry`) and `ReadKey` take a resize callback;
    before each fresh key (where events are applied) the editor compares `console.Profile.Width/Height` with the size it last saw
    and, on a change, calls it once at the latest size, then draws popup and line on top (line, history, popup, Tab list kept).
    `App.Resize` re-renders what is showing (top area with `shownMessage`/`shownHideQuicklist`, or the settings panel with its
    selection in view), keeps the hint (re-wrapped) and the clamped offset, and calls `DrawFull`. Below `App.MinWidth` × `MinHeight`
    (20×8) only a grey `Window too small` (cut to the width) is drawn on row 1 and the editor draws nothing (keys still edit,
    Enter still runs); 0 or less writes nothing. With `events` a size change wakes `WaitForKeyOrEvent`; without, the editor polls
    every `PollInterval` only with `watchResize` (`App` option, `Program.cs` passes `true`). Spectre's `Profile.Width/Height`
    read the live size while unset (`Console.BufferWidth`/`WindowHeight`; on Windows the buffer width, which matches the
    window in Windows Terminal and in conhost with wrap-on-resize). Tests set `TestConsole.Profile` sizes in `HookedInput.BeforeKey`
    or `OnKeyAvailable`.
  - `quit` ends the loop with exit code 0.
  - Tests drive the loop by queuing input on `TestConsole.Input` (`PushTextWithEnter`, `PushKey`)
    and always end with `quit`, so they can't hang.
- **Data:** stored as JSON, **one file per day**, in the user's app-data folder:
  `Environment.GetFolderPath(SpecialFolder.ApplicationData)/Times/yyyy-MM-dd.json`
  (`%APPDATA%\Times\` on Windows, `~/.config/Times/` on macOS/Linux). Setting the `TIMES_DATA_DIR`
  environment variable overrides that default; it must be an absolute path (used as given, no `~`
  expansion or trimming), otherwise Times refuses to start with exit code 2. A value that starts or
  ends with whitespace (`char.IsWhiteSpace`) is also refused with exit code 2 ("starts or ends
  with whitespace"). Unset or empty means the default. `DataFolder.Resolve` picks the folder and `help` shows it.
  Every shown data-folder path (startup errors, `help`) goes through `DataFolder.ForDisplay`, which
  drops control characters, line/paragraph separators and Cf code points (both halves of a
  supplementary pair); the real path is never changed. The data folder is injected,
  so tests use a temp folder and never touch the real app data. Use `System.Text.Json`.
  The project quicklist lives next to the day files in `projects.json` (`ProjectStore`), as
  `{"projects":[{"workItem":1234,"title":"…"}]}`; a project's number is its 1-based position.
  `renameproject` (`rn`), `removeproject` (`xp`) and `moveproject` (`mp`) change a project by its number
  (`ProjectList.Rename/Remove/Move`) and write only `projects.json`, never a day file.
  Day files and `projects.json` must be regular files (the final link target) of at most 64 KiB, read
  through `CappedFile`: `FileKind` checks the path first, then on Unix the file is opened with
  `O_NONBLOCK | O_CLOEXEC` and the opened descriptor is checked with `fstat` before a capped read, so a
  FIFO or device (even one swapped in after the check) is refused without blocking. On Windows the file is opened with
  `File.OpenHandle` and the handle is checked before any read (`GetFileType` must be `FILE_TYPE_DISK`, no `Directory`,
  `Device` or `ReparsePoint` attribute; pure rule in `CappedFile.IsRegularWindowsHandle`), so a cloud placeholder
  (OneDrive) or dedup file, whose final target carries `ReparsePoint`, is refused as not a regular file. A day file or
  `projects.json` whose property names or strings cannot be decoded (lone surrogates) is unreadable.
  Project titles and checkpoint names (`ProjectList.IsValidTitle`) must be non-blank, at most 200
  characters, and hold no control characters, no unpaired surrogates and no invisible code points
  (`ProjectList.HasInvisibleOrBrokenCharacters`, checked per code point): Unicode Format (Cf) (bidi
  overrides, zero-width characters, soft hyphens, tag characters), `Default_Ignorable_Code_Point`
  (Hangul fillers, combining grapheme joiner, Khmer inherent vowels, Mongolian and other variation
  selectors, unassigned ignorables; one table, `DefaultIgnorableRanges`) and U+2800 braille blank. Only
  U+FE0E/U+FE0F are allowed, and only right after a visible code point (so `❤️` stays valid); this is checked
  when typed (red hint; for hidden or broken characters it also says to retype the text without
  them) and when `projects.json` or a day file is loaded (file is unreadable).
  A day file may instead hold `"absence":"vacation"|"sick"|"publicHoliday"` (written before `"entries"`,
  left out when none; never together with entries or the legacy properties, otherwise unreadable), set by
  `absence` (`ab`) on the shown day; booking commands refuse an absence day.
  A day that is not an absence may hold `"workplace":"home"|"office"` (after `"absence"`, before `"entries"`, left out
  when none; any other value, or together with `absence`, is unreadable), set by `workplace` (`wp`, `home|office|clear`)
  on the shown day; `absence` refuses a marked day. `HomeOfficeCount.Calculate` (read-only, unreadable files skipped)
  counts `home` days in a range: `DayView` shows `Workplace: Home office · N home-office days in <Month yyyy>` (shown
  month) below the heading, and `report` ends with a grey `Home office: N day(s)` line (not in `--json` or CSV).
  - **Single instance:** `App.Run` (after the folder check and `--version`, before anything else) creates the data folder
    if missing and takes `InstanceLock` on `<folder>/times.lock` (`FileShare.None`: `flock` on Unix, share mode/`DeleteOnClose`
    on Windows; file holds `pid=<pid>`, deleted then released on every exit, also from `Program.cs`'s Ctrl+C/exit handlers).
    Another live holder: one red line, exit **3**; a link, directory or other non-regular `times.lock`, or a folder that cannot
    be created/written: `Times cannot start: …`, exit **4**. A leftover file with no live lock is taken over. Tests that make the
    data folder unwritable pass `instanceLock:` on another folder (`AppTests.UseSideLock`). `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1`
    turns the lock off. Writing commands on the shown day (`arrive` … `absence`) load with `DayStore.LoadWithStamp` and refuse
    (red hint, nothing saved) when the file's SHA-256 `DayStamp` differs from what the last `RenderDay` showed; they save with
    `Save(day, record, stamp)`, which re-checks before the move (`DayFileChangedException`, an `IOException`). `MarkBooked` does the same.
- **Relative times:** every typed time (`arrive`, `leave`, `break`, `breakend`, `checkpoint`, `change`) also takes
  `now`, `-<n>m` or `+<n>m` (1-4 ASCII digits, exact and case-sensitive), worked out by `TimeInput.Parse` from `App.Now()`
  (seconds dropped); a result outside 0:00-23:59 is `CrossesMidnight` (own red hint), never wrapped; files keep plain times.
- **Settings:** features register their user preferences in the one `SettingsRegistry` (kinds
  `OnOff`, `Number` with min/max, `Choice` with options; registration order is display order;
  `CreateDefault()` registers `daily-target`, a `Number` 0..1440 with default 480, the daily work target
  in minutes; `checkin-reminder`, a `Choice` `off`/`7:00`…`11:00` in half hours, default `9:30`, right after `alert-limit`,
  is read only by `status --json` for the tray), the way commands use `CommandRegistry`, and never add their own
  command for them. `settings` (`se`) opens the modal `SettingsPanel` in place of the top area. Values
  live in `settings.json` next to the day files (`SettingsStore`, `{"settings":{"<name>":true|1|"opt"}}`),
  read like `projects.json` through `CappedFile` (regular file, 64 KiB cap); a structurally broken file (not JSON, not
  `{"settings":{…}}`, a duplicate property, an unreadable name, too large, not a regular file) is shown as unreadable and
  never overwritten. A value a registered setting cannot take (wrong type, out of range, unknown option) falls back to its
  default for that setting only (`SettingValues.Fallbacks`, file order): the panel shows a yellow
  `! settings.json has a wrong value for "<name>": its default is used.` line per name above the rows, and the raw value is
  kept on save byte for byte until that setting is changed. Unknown names are kept on save, and every change is saved at once.
- **Target and balance:** `DayRecord.TimeLeft(target)` counts down from the target `App.RenderDay`
  reads from `daily-target` in `settings.json` on every redraw (missing, broken or out of range: 480;
  never written). Below the `Breaks` line, `DayView` shows `Target 8:00 · day -0:30 · balance +1:15`
  (signed values via `DayView.FormatSigned`; an empty day shows it without `day`, only when a day
  counts; with no counted day and unreadable files it shows the yellow skipped hint alone). `FlexitimeBalance.Compute` sums `WorkTime() - target` over every day file (`DayStore.Days()`:
  names `yyyy-MM-dd.json`, folder listing only; `.JSON`/`.Json` in any ASCII case only when the lower-case path
  exists or is a link, so on a case-insensitive file system; each day once; `TryParseName` stays strict) on or before
  the shown day that holds an arrival; unreadable files are skipped and counted (yellow `! N day file(s) skipped`, no names).
  `RenderDay` passes the `App`'s one `DayRecordCache`: a day's record is kept while its final target's length and
  `LastWriteTimeUtc` are unchanged and the store has not saved that day since (`DayStore.SaveCount`); failed and
  missing loads are never kept. Other `Days()` callers load directly.
  An absence day counts with a delta of zero, and `DayView` shows `Absence: Vacation` plus the
  target line with `day +0:00` for it.
  `correction` (`co`) books `+H:mm|-H:mm <reason>` (`BalanceCorrection.TryParseAmount`, ASCII, 1-3 hour digits, not zero; reason
  `IsValidTitle`) or `remove <n>` on the shown day, next to entries or an absence, as a top-level `"corrections"` array after
  `"entries"` (left out when empty, strict on load). `Compute` adds every readable day's corrections (such a day counts); `DayView`
  shows one grey `Correction <n>` row per correction above the target line, whose `day` part excludes them.
- **Public holidays:** `PublicHolidays` (pure: `Easter` computus, `NameOf(date, country, state)`, English name or `null`)
  knows Germany's nationwide and per-state holidays (current rules, a few with start years). `App.RenderDay` reads the
  `Choice` settings `holiday-country` (`none`/`Germany`) and `holiday-state` (`none` or a state code) per redraw (missing,
  broken or unregistered: `none`) and passes the name to `DayView.Render`: an empty day shows
  `Absence: Public holiday · <name>` (only the name in steelblue1) with `day +0:00`, a stored `publicHoliday` names it too, and a booked day gets a grey
  `Public holiday: <name>` line below the heading. Nothing is written for a holiday; the balance is unchanged.
- **Working-time checks:** `WorkingTimeChecks.Check` (pure) gives a day's warnings for the `OnOff` settings `check-breaks`
  (the `Breaks too short` rule), `check-max-work` (work over 10:00, `WorkTimeAt(now)` on live today) and `check-rest` (previous
  calendar day's last `Leaving` to the first `Arrival` under 11:00; missing, unreadable, absence or no-leaving previous day: none),
  appended in that order to the `Breaks` line as yellow `! …`. `WeekWarnings` checks Monday to Sunday of the shown day (each
  against its own previous day; unreadable files skipped silently) and `DayView` ends with a yellow
  `! Working-time warnings this week: Mon, Wed`. `App.RenderDay` reads the settings per redraw (missing, broken or unregistered: on).
- **Vacation:** `vacation` (`va`, `NoArguments`) runs `VacationAllowance.Calculate(store, year, today)` (read-only) for today's year from
  the `TimeProvider` (never the shown day): each listed day file in the year with `absence` `vacation` counts as one day, **taken** up to
  today, **planned** after; unreadable files are skipped and counted. `App.VacationView`: table `Allowance`/`Taken`/`Planned`/`Left`
  (caption `Vacation <year>`), yellow `! N day(s) over your allowance` when `Left` < 0, yellow `! N file(s) skipped`. The allowance is the
  `Number` setting `vacation-days` (0..366, default 30; missing, broken or out of range: 30; never written).
- **Report:** `report <from> <to>` (`rp`, dates `yyyy-MM-dd`, inclusive) sums `CheckpointSummary` per day over the
  day files `DayStore.Days()` lists in the range (`ProjectReport.Calculate`, read-only), one row per work item
  (ascending, title from `projects.json` or the names) then per name (ordinal), with `H:mm`, decimal hours
  (invariant, 2 decimals) and a `Total` row (`App.ReportView`); unreadable day files are skipped and counted.
  Titles come from `ReportRow.Title(projects)`. `export <from> <to> <folder>` (`ex`) writes the same rows as
  `times-report-<from>-to-<to>.csv` (`ReportCsv`: UTF-8 BOM, CRLF, `Work item,Title,Hours`, RFC 4180 quoting, a `'`
  before titles starting `=+-@`, no total) into an existing absolute folder (one pair of quotes removed, `~` expanded),
  created by `App.OpenExportFile` with `FileMode.CreateNew` (never overwrites or follows a link; a failed write deletes the file;
  on Unix owner-only 0600 via `UnixCreateMode`, Windows keeps its ACLs). Tests inject the optional `App` parameter `exportStream`
  (e.g. `FailingExportStream`) to fail a write.
  The `report-rounding` setting (`off`/`5 min`/`10 min`/`15 min`, read at each call, anything else is `off`) rounds
  each row's time per day to the nearest step (half rounds up) in `report` and `export` only, adding
  a grey `Rounded to <n> min` line after the report table and ` · rounded to <n> min` to the export success line.
  `report --from <d> --to <d>` (flags in any order; missing, repeated or unknown flags and mixing with positional dates are red
  hints) prints the same table; with `--json` (one-shot only, the session shows a red hint) `HoursJson.Build` (read-only,
  `Utf8JsonWriter`, fixed camelCase names, `schemaVersion` 1) gives `days` (arrival, leaving, breaks, break/work minutes) and
  `workItems` (the `ProjectReport` rows), passed as `CommandResult.Raw` and written by `RunOneShot` straight to
  `console.Profile.Out.Writer` (the one exception to Spectre rendering), ending in `\n`.
- **Timesheet:** `timesheet <yyyy-MM> <folder>` (`ts`, month exactly `yyyy-MM` via `App.TryParseMonth`, folder through `ExpandFolder`
  with `export`'s hints) runs `Timesheet.Calculate(store, year, month, target, holiday)` (read-only; one `TimesheetDay` per calendar day:
  first `Arrival`, last `Leaving`, `BreakTime`/`WorkTime` when booked, absence, holiday name, corrections, unreadable flag; `MonthWork`,
  `MonthBalance` by the `FlexitimeBalance` rule over the month, `EndBalance` = `FlexitimeBalance.Compute` to the month's last day; no live
  minute) with `daily-target` and the holiday settings read like `RenderDay`. `TimesheetHtml.Format(sheet, created)` gives one
  self-contained page (every text through `TimesheetHtml.Escape`, a CSP `meta` allowing only the inline `<style>`, `@media print` A4, no
  script, link or `url(`, footer `Created yyyy-MM-dd HH:mm` from the `TimeProvider`), written UTF-8 without BOM as
  `times-timesheet-yyyy-MM.html`. The target is checked with `FileKind.OfEntry` (lstat, never follows a link): a link, directory or other
  non-regular entry is a red hint; a missing one is created with `CreateNew`; a regular one is asked about in the loop (`pendingTimesheet`,
  grey `… already exists. Replace it? Type yes to replace.`, only `yes`/`y`), then a `CreateNew` temp file in the same folder is moved over
  it; anything else or Esc is a grey `Kept <path>. Nothing was written.` The one-shot never replaces (red line, exit 1). A failed write
  deletes its file.
- **End of day:** `eod [<time>] [--plan <text…>]` (`ed`, today only) books a `Leaving` through `Save`, shows `SummaryView`, Context's
  todos, saves the plan via `context capture` and prints a plain stand-up draft. `IContextCli` (`ContextCli.cs`; `null` = not installed,
  nothing shown); the session asks for the plan (`pendingPlan`); only a refused booking fails. Tests use `FakeContextCli`.
  With the `context-note` setting (OnOff, default off) on, a `checkpoint` with a `#project` saved on today then runs
  `context item <n> --open` (`OpenContextNote`); Context missing shows nothing, a failed run a yellow hint.
- **Meetings:** `meetings` (`mt`, `NoArguments`) runs `context current --json` once (missing, timed out or unparsable: fixed red line, fails;
  any exit code with a parsable answer is used). `CalendarMeetings.Parse` (strict contract, `null` otherwise) and `Offer` (pure: today's non-all-day
  starts in their own offset, sorted stably, titles checked like typed names before the first `#<work item>` token matching `projects.json` is removed,
  duplicates of today's checkpoints `already booked`) build the rows; titles never appear in not-offered lines. The session asks (`pendingMeetings`,
  numbers or `all`/`a`, never in history) and books the chosen ones in one `Save` with the stamp from the listing; the one-shot only lists.
- **Search:** `find <text>` (`f`, whole trimmed argument) runs `CheckpointSearch.Calculate` (read-only) over every day file
  `DayStore.Days()` lists: each day's `CheckpointSummary` group whose names or quicklist title contain the text
  (`OrdinalIgnoreCase`) is one row (`App.FindView`: `Date`, `Work item`, `Title`, `Time`, by date then group order, caption
  `N match(es) for "<text>"`, open footnote, yellow skipped line); no text is a red usage hint, no match a grey note.
- **Statistics:** `statistics <from> <to>` (`st`, dates `yyyy-MM-dd`, inclusive, `ParseRange` hints) runs `WeekdayStatistics.Calculate`
  (read-only) over the day files `DayStore.Days()` lists in the range: a day counts if it holds an arrival (absence days do not); its
  arrival is the first `Arrival`, its leaving the last `Leaving`, and only a day with a leaving has one and a work time (`WorkTime()`).
  Averages are whole-minute means, half rounding up (`WeekdayStatistics.RoundedMean`). `App.StatisticsView`: `Weekday`, `Days`, `Arrival`,
  `Leaving`, `Work time`, Monday to Sunday (only weekdays with a counted day), a bold `All days` row over every counted day, a grey `–`
  where no day has a leaving, caption `<from> – <to>`; no counted day is a grey note; unreadable files give the yellow skipped line.
- **Backup:** `backup <folder>` (`bu`, whole trimmed argument through `ExpandFolder`, same folder hints as `export`) zips every
  day file `DayStore.Days()` lists plus `projects.json` byte for byte (`DataBackup.Write`: root entries in ordinal name order, each read
  through `CappedFile` with the 64 KiB cap, never parsed; a file that cannot be read is left out and counted, yellow `! N file(s) skipped`)
  into `times-backup-yyyy-MM-dd-HHmm.zip` (`DataBackup.FileName`, local time). The zip is built in memory, then written with
  `FileMode.CreateNew` (an existing name, a link included, is refused; a failed write deletes the file; on Unix owner-only 0600 via
  `OpenExportFile`, the same `exportStream` seam); nothing to back up is a grey note
  and no file. A target that is the data folder or below it is refused (`DataBackup.IsInside`: every symlink resolved in both paths,
  `..` after a link goes up from its target, case and trailing separators ignored). The data folder is never written.
- **Import:** `import <folder>` (`im`, whole trimmed argument through `ExpandFolder`, `backup`'s folder hints, data folder refused) reads
  the old tool's day files (format and fixture: `import-samples/`; the test project copies `import-samples/*.json` to its output).
  `OldDataImport` (no output, no writes): `Scan` lists top-level names (`DayStore.TryParseName` candidates by date, the rest skipped,
  at most 20 shown; `Collect` streams the listing once and keeps only the 20 ordinal-smallest skipped names
  plus `SkippedCount`), `Read` goes through `CappedFile`, `Parse` (strict UTF-8, `JsonDocument` without duplicate properties) gives a
  `DayRecord` plus `UsedTime` warnings, or one fixed reason with the 1-based entry number. A new day is saved with `DayStamp.Missing`, an
  identical one counts as `already there`, a differing one is asked about in the loop (`pendingImport`, like the token prompt; `yes`/`y`
  replaces with the stamp loaded before asking, Esc keeps the rest; a replaced day keeps the existing day's balance corrections in
  their order, and the question says how many are kept); unreadable existing files are kept and listed. Never writes the source.
  The yellow `!` lines (problems, then `UsedTime` warnings, including those added while asking) are capped at `MaxImportLines` (20)
  with a grey `… and N more`, before the skipped names and their own cap.
- **Updates:** `UpdateService` (wired in `Program.cs`, `null` in tests unless injected) runs one background
  check at start (`IReleaseSource`, GitHub's release list only, allow-listed asset URLs, capped and timed out) and
  the `update` (`up`) command. Settings `update-mode` (`notify only` / `install on quit` / `install and restart`)
  and `update-channel` (`stable` / `beta` / `develop`). A package is staged only after `UpdateDownloader` checks
  the digest, the ECDSA P-256 `.sig` against the keys embedded from `src/Times/update-key.pem` (public key only,
  committed by the user; missing means nothing is staged) and the nuspec, and writes a `nuget.config` with
  `<clear />` next to it (passed as `--configfile`, so no other feed can serve the version). At quit `UpdateApplier` writes
  `update-pending.json` and starts one detached helper (`nohup sh -c` fixed script, or `cmd /c` with refused
  characters) through `IProcessLauncher`; the next start reports and deletes the pending file. Tests use
  `FakeReleaseSource`, `TestSigner` and `FakeLauncher`: no network, no real `dotnet tool update`, never the real key.
- **Teams calls:** `teams` (`tc`, session only): no argument shows `Teams: off|on, not paired|on, paired, connected|on, paired,
  not reachable` (never the token); `connect` writes `teams.json` (`TeamsPairing`: `{"token":null|"…"}`, 0600, temp file and move,
  read through `CappedFile`; a link, non-regular, oversize or malformed file is `Broken` = not paired and only `connect`/`disconnect`
  replace or delete it) and starts the tracker; `disconnect` stops it and deletes the file. `TeamsTracker` (started by `Run` only with
  `events`, a `teamsSocket` factory and an existing `teams.json`; disposed in `finally` without waiting) connects to
  `ws://127.0.0.1:8124/` (`TeamsProtocol.BuildUri`, protocol 2.0.0, app `Times`; `ClientWebSocketTeamsSocket`, no proxy, 64 KiB
  message cap), sends only the pair request (once per meeting while not paired and `canPair`), saves a valid `tokenRefresh`, retries
  after 5 s/15 s/60 s through the `TimeProvider`, and posts at most one queued state event (pending flag). The event shows the grey
  `App.TeamsNotReachableHint` once per drop and on false→true/true→false (first state only a baseline) calls
  `App.TeamsMeetingChanged`: `TeamsCallBooking.Start` books `Call` on today (working, no absence), `End` rebooks the remembered
  open checkpoint if the entries are unchanged since; both with `LoadForWrite` and `Save(…, stamp)`. `null` `teamsSocket` (tests
  by default) never connects. Tests use `FakeTeams`, `CountingEvents` and `SettableTimeProvider.WaitForTimer`.
- **Azure DevOps:** `devops` (`dv`) shows, sets (`connect <org>`, masked `LineEditor` prompt, never in history) or
  removes (`disconnect`) the link; the PAT lives only in the OS store (`ITokenStore`: macOS Keychain generic password
  service `Times Azure DevOps` whose access list (`SecAccessCreate`, built first; a stored item gets it and is updated in
  place, and nothing is deleted before the new token is stored: duplicates go only after the update; a
  failed duplicate delete shows an error and may leave a stale item until the next `connect` or `disconnect`) trusts only the
  apphost at `Environment.ProcessPath` (symlinks resolved), never a .NET host (named `dotnet` or next to `host/fxr`);
  `ITokenStore.WriteRefusal` says so before the masked prompt; Windows Credential Manager target `Times/AzureDevOps`; `UnsupportedTokenStore` elsewhere
  and in tests unless injected), never in a file, output or exception. A `devops`/`dv` line with an argument never enters
  `LineEditor.History` (the editor's `keepOutOfHistory` predicate; the first word counts after any number of
  leading `/`). `sync <from> <to>` (`sy`) previews
  `DevOpsSync.Plan` (ended, unbooked checkpoints with a work item, per work item) with no store read or network;
  `sync <from> <to> send` reads the store once, then per work item GETs Completed Work and PATCHes
  `round(old + hours, 2)` with a rev test (`AzureDevOpsClient`: no redirects, 15 s, 1 MiB cap, fixed error texts),
  then marks those checkpoints booked; failures stay per item. Before each item's calls it writes a grey `Sending #<id> <title> …` line (title through `EchoText.Markup`). `devops import` reads `projects.json` first, then the store once,
  fetches the open work items assigned to the user (`GetAssignedWorkItemsAsync`: constant `Wiql` POST, then one titles GET for at most
  200 parsed Int32 ids) and appends the new ones whose trimmed title passes `IsValidTitle` in one save (skipped items are named by
  number only; refused if `projects.json` would pass 64 KiB). Suite Pro gates `sync` (all of it, also the preview:
`pro.Gate("sync", Sync)`) and `devops connect`/`devops import` (`pro.IsUnlocked` checked first in `DevOps`, before any
store call, prompt or argument check; red `Pro.Locked`); `devops` and `devops disconnect` stay free. Tests use
`FakeTokenStore` and `FakeDevOpsClient`, and pass `pro: TestLicences.Unlocked()` (or `Locked()`/`Expired()`).
- **Suite Pro:** one licence for Times and Context. Keys are `CTX1-<b64url(payload)>.<b64url(sig)>` (`LicenceKey`, at most
  1024 characters, strict unpadded base64url, ECDSA P-256 SHA-256 P1363 over the exact payload bytes, signature checked
  before the strict JSON parse; payload `v`, `kid`, `lid`, `name`, `ed`, `until`, `issued`, each once). Failures carry one
  fixed reason, never the key. Public keys live only in `LicencePublicKeys.Compiled` (a PEM holding `PRIVATE KEY` empties
  the table), revoked `lid`s in `LicenceRevocations.Compiled`. `Pro.IsUnlocked` is the one gate: the stored key verifies,
  is not revoked, and `until` >= the build date (`AppVersion.BuildDate`, MSBuild `BuildDate`, UTC, `-p:BuildDate=`
  overrides; missing: locked); any failure is locked and it never reads the activation file. A Pro command wraps its
  handler in `pro.Gate(name, handler)` (red `Pro.LockedHint`). `pro` (`po`): `status`, `activate <key>`, `deactivate`;
  the key is stored in `ILicenceStore` (Keychain service `Suite Pro licence` trusting the apphost like DevOps, Windows target
  `Suite/ProLicence`, `UnsupportedLicenceStore` elsewhere), then `LicenceActivationFile` writes
  `<ApplicationData>/SuitePro/activation.json` (0700/0600, temp file and move, shown only); a failed file write removes the
  store entry again. A `pro` line with an argument other than `status`/`deactivate` never enters history (name or
  alias after any number of leading `/`). `App` takes
  `licenceStore`, `pro` and `activationFolder` (a store without a folder throws); tests use `FakeLicenceStore` and
  `TestLicences` (a fresh key per test, never a real one). Signing lives only in `tools/Times.LicenceIssuer`
  (`create-key --kid`, `issue --kid --name --until [--ledger]`, signing keys in the macOS Keychain, ledger outside any git
  repo; not packable, never referenced by `src/Times`).
- **Tray app:** `Times.Tray` keeps no data and never reads the data folder: it only runs the installed `tm` one-shots
  (`status --json`, `arrive`, `break`, `breakend`, `leave`, no time argument except `arrive H:mm` from the check-in
  reminder). `tm status --json` (`StatusJson.Build`, read-only, raw like `report --json`; properties `schemaVersion` 1,
  `date`, `state` out/working/break/absent, `since` from `DayRecord.StateEntry`, `checkpoint` (last one with no
  `CheckpointSummary.EndOf`, only while working), `workedMinutes`, `targetMinutes`, `leftMinutes`, then the additive
  `arrival` (first `Arrival` or null), `holiday` (`PublicHolidays.NameOf` from the holiday settings, or null) and `reminder`
  (`checkin-reminder` as `HH:mm`, null for `off`; missing, broken or unregistered: `09:30`)); `status` with another
  argument is a red usage line, exit 1. `TrayStatus.Parse` reads those three as optional (absent: null, reminder off),
  a present mistyped one is `NotUnderstood`.
  **Check-in reminder:** after each refresh `tm` answered, `TrayController` checks `CheckInReminder.IsDue` (pure: status date
  is the local date, Monday–Friday, `out`, no arrival, no holiday, at or after `reminder`, last input under
  `ActiveWithin` 5 min or unknown, from `IIdleSource`) and raises `ReminderDue` (worker thread) with a `CheckInNotice`
  (date, minute) at most `CheckInReminder.NoticesPerDate` (2) times per date per run: the first due refresh, then the
  first due refresh at or after the first notice's minute plus `CheckInReminder.RemindAgainAfter` (30 min), unless an
  `ArriveFromReminder` for that date ran `tm arrive`; `ArriveFromReminder` runs `tm arrive H:mm` with the notice time (not on
  another date, not when Arrive is disabled, not during an action). macOS: idle from CoreGraphics
  `CGEventSourceSecondsSinceLastEventType` (by path), notice through `osascript` (absolute path) with the fixed
  `CheckInReminder.MacScriptArguments` (no click booking); Windows: `GetLastInputInfo`, `NotifyIcon.ShowBalloonTip`,
  `BalloonTipClicked` books. Each `ArriveFromReminder` that ran `tm arrive` then raises `ReminderBooked` (after `Changed`,
  never after `Dispose`) with a `ReminderBooking` (notice, error row or null), and the Windows shell confirms it in a
  second balloon (`CheckInReminder.BookingText`: `Arrival booked at H:mm.` or `Arrival not booked: <error>`). Tests use
  `FakeIdleSource`.
  `TmLocator` takes only absolute paths to existing files (`TIMES_TM`, `~/.dotnet/tools/tm[.exe]`, absolute `PATH`
  entries). `ProcessRunner` uses `ArgumentList` (no shell), the inherited environment, stdin closed, a 64 KiB stdout cap
  and a 10 s tree kill. `TrayStatus.Parse` is strict (fixed `NotUnderstood` text, never the raw output); `TrayText.Clean`
  drops ANSI, control and bidi characters and cuts names to 40 / error lines to 120. `TrayMenuModel` is plain data;
  `TrayController` runs one operation at a time (a refresh joins the running one, a second action is ignored), refreshes
  at start, every 60 s (`TimeProvider.CreateTimer`), on menu open and after an action, and raises `Changed` on a worker
  thread (the shell posts to the UI thread). Tests use `FakeProcessRunner` and `SettableTimeProvider`; only
  `ProcessRunnerTests` start real processes (scripts through /bin/sh, skipped on Windows). The shell has no unit tests.
- **Days:** the app always shows one "current" day, starting at today. The user can move to
  the previous or next day or jump to a date. Navigating to a day with no file shows it as an
  empty day **without creating a file**. The day's file is created only when the first
  entry is booked on that day, so browsing never leaves empty files behind.
- **Stack:** .NET 10 (`net10.0`), C# with nullable reference types and implicit usings on.
  [Spectre.Console](https://spectreconsole.net) handles all terminal output.
- **Build:** `dotnet build`
- **Test command:** `dotnet test` (xUnit + Spectre.Console.Testing)
- **Run:** `dotnet run --project src/Times -- <args>` (the tray app: `dotnet run --project src/Times.Tray`)
- **Layout:**
  - `Times.slnx`: the solution.
  - `src/Times/`: the app. `Program.cs` only wires things up, and the logic starts in `App.cs`.
  - `src/Times.Tray.Core/`: the tray app's logic (net10.0 library, **no packages**, `InternalsVisibleTo` Times.Tests and
    Times.Tray). `src/Times.Tray/`: the thin shell on each OS's own tray API, **no packages** (WinExe): `MacOS/` is an
    `NSStatusItem` + `NSMenu` through Objective-C runtime P/Invoke (`ObjC.cs`, AppKit loaded by path, accessory policy so no
    Dock icon, callbacks via `[UnmanagedCallersOnly]` on a runtime-registered class, model changes posted with
    `performSelectorOnMainThread`); `Windows/` is WinForms `NotifyIcon` + `ContextMenuStrip` (target `net10.0-windows`, chosen
    on Windows or with `-p:TrayWindows=true`; elsewhere the project is `net10.0` and `Windows/` is not compiled). Tests
    reference Times.Tray.Core, never Times.Tray.
  - `tests/Times.Tests/`: one test class per production class (`AppTests.cs` tests `App.cs`).
  - `tools/Times.LicenceIssuer/`: the developer-only licence issuer (in the solution's tools folder).
  - `.github/workflows/release.yml`: on a push to `develop` or a merged `develop` -> `main` pull request
    titled `release vX.Y.Z`, tests, packs with `-p:Version` (the `ValidateVersion` target in
    `Times.csproj` refuses non-SemVer), smoke-installs the tool and creates the GitHub release with the
    `.nupkg`. A `develop` push makes a prerelease versioned `X.Y.(Z+1)-develop.<run number>` (next patch
    after the highest release tag, computed by `.github/scripts/develop-version.sh`); a `develop` push
    that changes only `backlog.md` or files under `backlog/` runs no workflow (`paths-ignore`) and makes
    no prerelease. Releases are made only from a merged release PR into `main`: tags do not trigger the
    workflow, and the Version step refuses any other push (not to `develop`) before the tests. A release
    PR takes its version from the title (`.github/scripts/release-pr-version.sh`: exactly
    `release vX.Y.Z`, no `-develop`, tag not yet there), and the release and its tag are made on the merge
    commit; the job's `if:` skips closed-unmerged PRs and PRs from other branches or forks. After a proper
    (non-prerelease) release `vX.Y.Z`, the `Prune old prereleases` step (`continue-on-error`) deletes
    older `-develop` prereleases with their tags (core <= X.Y.Z, filtered by
    `.github/scripts/old-prereleases.sh`); proper releases and higher prereleases stay.
    The prune script's tests run it under both bash and dash (POSIX `sh` on the runner); dash is required in CI.
    Both actions are pinned to full commit SHAs with a trailing `# vX.Y.Z` comment (change the SHA and the comment together),
    so a moved tag cannot run new code with the `contents: write` token. `develop-version.sh` runs under
    `LC_ALL=C` and ignores a tag whose MAJOR, MINOR or PATCH has more than 9 digits, so the bumped patch
    fits in 32-bit version parts. The workflow tests read `release.yml` through their own small YAML reader
    (`tests/Times.Tests/WorkflowYaml.cs`), so reformatting the YAML does not break them.
    `<Version>0.1.0</Version>` is only the local default; `help` shows the running version above
    `Data folder:`.
  - `.github/workflows/pull-request.yml`: on every pull request into `develop` or `main` (opened,
    synchronize, reopened, ready_for_review; no path filter), one job with the fixed check name `PR tests`
    runs release.yml's `dotnet test -c Release` on its runner, with nothing granted at the top, only
    `contents: read` for the job, no secrets, a checkout without credentials and the same pinned SHAs as
    release.yml; a newer push to the PR cancels the older run. It only tests (no pack, sign or release).
    Branch protection can require `PR tests`. Tests: `tests/Times.Tests/PullRequestWorkflowTests.cs`
    (through `WorkflowYaml`, which reads `{}` as an empty mapping and refuses every other flow collection).
- **Style:**
  - Write all output through an injected `IAnsiConsole`, never `Console.*` or the static
    `AnsiConsole.*` methods (except in `Program.cs`). Tests use `TestConsole` and assert on `.Output`.
  - Read the clock through an injected `TimeProvider`, never `DateTime.Now` or `DateTimeOffset.Now`.
    Tests use a fixed `TimeProvider` subclass.
  - Echo user-typed or file text in a hint through `EchoText.Markup` (drops control and invisible characters with
    `DataFolder.ForDisplay`, then escapes). Wrap any other user or external text in `Markup.Escape` before it goes into markup.
  - Use Spectre widgets (`Table`, `Panel`, `Rule`, `FigletText`) instead of hand-drawn ASCII.
    Keep the colours consistent with what is already there (`SteelBlue1` accents, `grey` headers).
  - File-scoped namespaces, `internal sealed` unless a type must be public.
  - No primary constructors anywhere (classes, structs or positional records). Write a
    conventional constructor that assigns to fields or properties.
  - Private fields are camelCase **without** a leading underscore (`console`, not `_console`).
    Use `this.` where a field and a constructor parameter share a name.
  - No `var`: always write the explicit type. Braces on every `if`/`else`/`for`/`foreach`/`while`
    body, even single lines. `this.` only where a field and a parameter share a name.
  - `.editorconfig` holds these rules. The build enforces it (`EnforceCodeStyleInBuild`), so a
    style break is a build warning, and builds must stay at 0 warnings.
  - `Run` returns a process exit code: 0 for success, non-zero for errors. Show errors as
    `[red]` markup, never as a stack trace.
  - No new NuGet packages without a reason in the spec. The approver escalates any new dependency.
- **Git:** `develop` is the working branch: factory work branches off it as `factory/<job-id>` and is merged back with `--no-ff`. `main` holds releases only and is pushed to only for a new release.
  `.gitignore` is the standard `dotnet new gitignore`.

## Lessons
- Write a test for every case an acceptance criterion names (each boundary, each input kind, each order); don't count on existing tests to cover it.
- After editing CLAUDE.md, README.md or MANUAL.md, rewrap the changed paragraph so no line runs past the width of the lines around it.
- When the full suite has failures, list their names in build.md and show the same names fail on develop (run the suite at the base commit).
