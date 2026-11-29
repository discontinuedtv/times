using System.Collections.Concurrent;
using Times.Tray;

namespace Times.Tests;

// Job 306, AC-7 to AC-9. The runner is scripted, the clock's timers fire by hand; each wait is on a task or a call
// count, bounded by WaitBound so a broken controller fails instead of hanging.
public sealed class TrayControllerTests : IDisposable
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);
    private const string Tm = "/opt/times/tm";

    private readonly FakeProcessRunner runner = new();
    private readonly SettableTimeProvider time = new(new DateTimeOffset(2026, 10, 27, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeIdleSource idle = new();
    private readonly TrayController controller;

    public TrayControllerTests()
    {
        controller = new TrayController(runner, () => Tm, time, idle);
    }

    public void Dispose() => controller.Dispose();

    private static string Status(string state, string since = "\"08:15\"") =>
        $"{{\"schemaVersion\":1,\"date\":\"2026-10-27\",\"state\":\"{state}\",\"since\":{since}," +
        "\"checkpoint\":null,\"workedMinutes\":0,\"targetMinutes\":480,\"leftMinutes\":480}";

    private static async Task Done(Task task) => await task.WaitAsync(WaitBound);

    private async Task Started()
    {
        await Done(controller.Start());
        Assert.Equal("Working since 8:15", controller.Model.InfoRows[0]);
    }

    private static bool AnyAction(TrayMenuModel model) =>
        new[] { TrayAction.Arrive, TrayAction.Break, TrayAction.BreakEnd, TrayAction.Leave }.Any(model.CanRun);

    // AC-9
    [Fact]
    public async Task Start_RefreshesWithStatusJson()
    {
        Assert.Equal([TrayMenuModel.LoadingRow], controller.Model.InfoRows);

        await Started();

        (string fileName, string[] arguments) = Assert.Single(runner.Calls);
        Assert.Equal(Tm, fileName);
        Assert.Equal(["status", "--json"], arguments);
        Assert.Equal(TrayIconState.In, controller.Model.Icon);
    }

    // AC-9
    [Fact]
    public async Task Timer_RefreshesEvery60Seconds()
    {
        await Started();

        ManualTimer timer = Assert.Single(time.Timers);
        Assert.Equal([TimeSpan.FromSeconds(60)], timer.DueTimes);
        Assert.Equal(TimeSpan.FromSeconds(60), timer.Period);

        time.UtcNow += TimeSpan.FromSeconds(60);
        timer.Fire();
        await Done(controller.RefreshCompleted);
        time.UtcNow += TimeSpan.FromSeconds(60);
        timer.Fire();
        await Done(controller.RefreshCompleted);

        Assert.Equal(3, runner.Calls.Count);
    }

    // AC-9
    [Fact]
    public async Task MenuOpened_Refreshes()
    {
        await Started();

        await Done(controller.MenuOpened());

        Assert.Equal(["status --json", "status --json"], runner.CommandLines);
    }

    // AC-9
    [Fact]
    public async Task RunningRefresh_IsNotStartedAgain()
    {
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task first = controller.Start();
        await Done(runner.WhenCalls(1));

        Task second = controller.Refresh();
        Task third = controller.MenuOpened();
        time.Timers[0].Fire();

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Single(runner.Calls);
        hold.SetResult(ProcessResult.Exited(0, TrayStatusTests.Working));
        await Done(first);
        Assert.Single(runner.Calls);
        Assert.Equal("Working since 8:15", controller.Model.InfoRows[0]);
    }

    // AC-7
    [Theory]
    [InlineData("out", "Arrive", "arrive")]
    [InlineData("working", "Break", "break")]
    [InlineData("break", "BreakEnd", "breakend")]
    [InlineData("working", "Leave", "leave")]
    public async Task Action_RunsItsCommand_ThenRefreshes(string state, string actionName, string command)
    {
        TrayAction action = Enum.Parse<TrayAction>(actionName);
        runner.Answer = arguments => ProcessResult.Exited(0, arguments == "status --json" ? Status(state) : string.Empty);
        await Done(controller.Start());
        Assert.True(controller.Model.CanRun(action));

        await Done(controller.Run(action));

        Assert.Equal(["status --json", command, "status --json"], runner.CommandLines);
        Assert.All(runner.Calls, c => Assert.Equal(Tm, c.FileName));
    }

    // AC-7: a disabled action does nothing.
    [Fact]
    public async Task DisabledAction_RunsNothing()
    {
        await Started();

        await Done(controller.Run(TrayAction.Arrive));

        Assert.Equal(["status --json"], runner.CommandLines);
    }

    // AC-7
    [Fact]
    public async Task WhileAnActionRuns_Loading_NoActions_SecondClickIgnored()
    {
        await Started();
        TaskCompletionSource<ProcessResult> hold = runner.Hold();

        Task action = controller.Run(TrayAction.Break);
        await Done(runner.WhenCalls(2));

        Assert.Equal(TrayMenuModel.LoadingRow, controller.Model.InfoRows[0]);
        Assert.False(AnyAction(controller.Model));
        Task again = controller.Run(TrayAction.Break);
        Task other = controller.Run(TrayAction.Leave);
        Task refresh = controller.Refresh();
        Assert.Same(action, again);
        Assert.Same(action, other);
        Assert.Same(action, refresh);
        Assert.Equal(["status --json", "break"], runner.CommandLines);

        hold.SetResult(ProcessResult.Exited(0, string.Empty));
        await Done(action);

        Assert.Equal(["status --json", "break", "status --json"], runner.CommandLines);
        Assert.Equal("Working since 8:15", controller.Model.InfoRows[0]);
    }

    // AC-7: an action clicked during a refresh waits for it and keeps Loading until its own refresh.
    [Fact]
    public async Task ActionDuringARefresh_WaitsForIt()
    {
        await Started();
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task refresh = controller.MenuOpened();
        await Done(runner.WhenCalls(2));

        Task action = controller.Run(TrayAction.Leave);
        Assert.Equal(TrayMenuModel.LoadingRow, controller.Model.InfoRows[0]);
        hold.SetResult(ProcessResult.Exited(0, TrayStatusTests.Working));
        await Done(refresh);
        await Done(action);

        Assert.Equal(["status --json", "status --json", "leave", "status --json"], runner.CommandLines);
        Assert.NotEqual(TrayMenuModel.LoadingRow, controller.Model.InfoRows[0]);
    }

    private static readonly (ProcessResult Result, string Row)[] FailureCases =
    [
        (ProcessResult.Exited(3, "red line"), "Times is open in a terminal. Use it there or close it."),
        (ProcessResult.Failed(ProcessOutcome.TimedOut), "Times did not answer."),
        (ProcessResult.Failed(ProcessOutcome.FailedToStart), "Times (tm) not found. Install it with dotnet tool install -g Times."),
        (ProcessResult.Failed(ProcessOutcome.TooMuchOutput), "Times answered in a way the tray does not understand."),
        (ProcessResult.Exited(2, "x"), "Times cannot read its data folder (exit 2)."),
        (ProcessResult.Exited(4, "x"), "Times cannot read its data folder (exit 4)."),
        (ProcessResult.Exited(134, "x"), "Times cannot read its data folder (exit 134)."),
        (ProcessResult.Exited(0, "{\"secret\":\"raw text\"}"), "Times answered in a way the tray does not understand."),
    ];

    public static TheoryData<int> Failures() => new(Enumerable.Range(0, FailureCases.Length));

    // AC-8 (and AC-5: the raw text never shows).
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task RefreshFailure_IsOneRow_NoActions(int index)
    {
        (ProcessResult result, string row) = FailureCases[index];
        runner.Answer = _ => result;

        await Done(controller.Start());

        Assert.Equal([row], controller.Model.InfoRows);
        Assert.False(AnyAction(controller.Model));
        Assert.Equal(TrayIconState.Out, controller.Model.Icon);
        Assert.DoesNotContain("raw text", controller.Model.Tooltip, StringComparison.Ordinal);
    }

    // AC-8
    [Fact]
    public async Task TmNotFound_SaysHowToInstall_AndRunsNothing()
    {
        using TrayController missing = new TrayController(runner, () => null, time, idle);

        await Done(missing.Start());

        Assert.Equal(["Times (tm) not found. Install it with dotnet tool install -g Times."], missing.Model.InfoRows);
        Assert.Empty(runner.Calls);
    }

    // AC-8: exit 1 on an action shows its first non-empty line, cleaned and cut; no refresh hides it.
    [Fact]
    public async Task ActionExitOne_ShowsTheFirstLine_Cleaned()
    {
        string message = "\u001b[31mbreak: you are\u202E not working " + new string('x', 200) + "\u001b[0m";
        runner.Answer = arguments => arguments == "status --json"
            ? ProcessResult.Exited(0, TrayStatusTests.Working)
            : ProcessResult.Exited(1, "\n  \n" + message + "\nsecond line\n");
        await Started();

        await Done(controller.Run(TrayAction.Break));

        string row = Assert.Single(controller.Model.InfoRows);
        Assert.StartsWith("break: you are not working xxx", row, StringComparison.Ordinal);
        Assert.Equal(120, row.Length);
        Assert.EndsWith("…", row, StringComparison.Ordinal);
        Assert.False(AnyAction(controller.Model));
        Assert.Equal(["status --json", "break"], runner.CommandLines);
    }

    // AC-8: the next successful refresh clears the error.
    [Fact]
    public async Task NextSuccessfulRefresh_ClearsTheError()
    {
        runner.Answer = _ => ProcessResult.Exited(3, string.Empty);
        await Done(controller.Start());
        Assert.Equal([TrayController.Locked], controller.Model.InfoRows);

        runner.Answer = _ => ProcessResult.Exited(0, TrayStatusTests.Working);
        await Done(controller.MenuOpened());

        Assert.Equal("Working since 8:15", controller.Model.InfoRows[0]);
        Assert.True(controller.Model.CanRun(TrayAction.Break));
    }

    // AC-9
    [Fact]
    public async Task Dispose_StopsTheTimer_NothingRunsAfterIt()
    {
        await Started();
        int changes = 0;
        controller.Changed += (_, _) => Interlocked.Increment(ref changes);

        controller.Dispose();
        time.Timers[0].Fire();
        await Done(controller.Refresh());
        await Done(controller.MenuOpened());
        await Done(controller.Run(TrayAction.Break));

        Assert.True(time.Timers[0].Disposed);
        Assert.Single(runner.Calls);
        Assert.Equal(0, changes);
    }

    // AC-9: Start twice makes one timer.
    [Fact]
    public async Task Start_Twice_OneTimer()
    {
        await Started();

        await Done(controller.Start());

        Assert.Single(time.Timers);
        Assert.Single(runner.Calls);
    }

    // AC-9: Changed is raised after each new model.
    [Fact]
    public async Task Changed_IsRaised()
    {
        int changes = 0;
        controller.Changed += (_, _) => Interlocked.Increment(ref changes);

        await Started();
        await Done(controller.Run(TrayAction.Break));

        Assert.Equal(3, Volatile.Read(ref changes));
    }

    // Job 307: an out status for the clock's date with no arrival, no holiday and the reminder at 9:30.
    private string DueStatus(string state = "out", string arrival = "null") =>
        $"{{\"schemaVersion\":1,\"date\":\"{time.GetUtcNow():yyyy-MM-dd}\",\"state\":\"{state}\",\"since\":null," +
        $"\"checkpoint\":null,\"workedMinutes\":0,\"targetMinutes\":480,\"leftMinutes\":480,\"arrival\":{arrival}," +
        "\"holiday\":null,\"reminder\":\"09:30\"}";

    private ConcurrentQueue<CheckInNotice> Reminders()
    {
        ConcurrentQueue<CheckInNotice> notices = new();
        controller.ReminderDue += (_, notice) => notices.Enqueue(notice);
        return notices;
    }

    private void AnswerDue() =>
        runner.Answer = arguments => ProcessResult.Exited(0, arguments == "status --json" ? DueStatus() : string.Empty);

    // Job 307, AC-5 (job 499: its refreshes stay within RemindAgainAfter): once for a due refresh, with the date and the
    // clock's minute; not again before the second notice may come.
    [Fact]
    public async Task DueRefresh_RaisesReminderOnce_PerDate()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 40, TimeSpan.Zero);
        AnswerDue();
        ConcurrentQueue<CheckInNotice> notices = Reminders();

        await Done(controller.Start());
        CheckInNotice notice = Assert.Single(notices);
        Assert.Equal(new DateOnly(2026, 10, 27), notice.Date);
        Assert.Equal(new TimeOnly(9, 32), notice.Time);

        time.UtcNow += TimeSpan.FromSeconds(60);
        time.Timers[0].Fire();
        await Done(controller.RefreshCompleted);
        await Done(controller.MenuOpened());

        Assert.Equal(3, runner.Calls.Count);
        Assert.Single(notices);
    }

    // Job 307, AC-5: on the next due date it raises again.
    [Fact]
    public async Task NextDueDate_RaisesAgain()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        ConcurrentQueue<CheckInNotice> notices = Reminders();
        await Done(controller.Start());

        time.UtcNow = new DateTimeOffset(2026, 10, 28, 9, 45, 0, TimeSpan.Zero);
        time.Timers[0].Fire();
        await Done(controller.RefreshCompleted);

        Assert.Equal(
            [(new DateOnly(2026, 10, 27), new TimeOnly(9, 32)), (new DateOnly(2026, 10, 28), new TimeOnly(9, 45))],
            notices.Select(n => (n.Date, n.Time)));
    }

    // Job 307, AC-5: a refresh that is not due (idle, before the time) raises nothing; once due, it does.
    [Fact]
    public async Task NotDue_RaisesNothing_UntilItIs()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 29, 0, TimeSpan.Zero);
        AnswerDue();
        ConcurrentQueue<CheckInNotice> notices = Reminders();
        await Done(controller.Start());
        Assert.Empty(notices);

        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 31, 0, TimeSpan.Zero);
        idle.Since = TimeSpan.FromMinutes(5);
        time.Timers[0].Fire();
        await Done(controller.RefreshCompleted);
        Assert.Empty(notices);

        idle.Since = TimeSpan.FromSeconds(10);
        time.Timers[0].Fire();
        await Done(controller.RefreshCompleted);
        Assert.Equal(new TimeOnly(9, 31), Assert.Single(notices).Time);
    }

    // Job 307, AC-5: a failed refresh (the error model) never raises.
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task FailedRefresh_NeverRaisesReminder(int index)
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        runner.Answer = _ => FailureCases[index].Result;
        ConcurrentQueue<CheckInNotice> notices = Reminders();

        await Done(controller.Start());

        Assert.Equal([FailureCases[index].Row], controller.Model.InfoRows);
        Assert.Empty(notices);
    }

    // Job 307, AC-6: books exactly the notice's time, then refreshes.
    [Fact]
    public async Task ArriveFromReminder_RunsArriveAtTheNoticeTime_ThenRefreshes()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        ConcurrentQueue<CheckInNotice> notices = Reminders();
        await Done(controller.Start());
        CheckInNotice notice = Assert.Single(notices);
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 50, 0, TimeSpan.Zero);

        await Done(controller.ArriveFromReminder(notice));

        Assert.Equal(["status --json", "arrive 9:32", "status --json"], runner.CommandLines);
        Assert.All(runner.Calls, c => Assert.Equal(Tm, c.FileName));
        Assert.Equal(["arrive", "9:32"], runner.Calls[1].Arguments);
    }

    // Job 307, AC-6: a notice from another date books nothing.
    [Fact]
    public async Task ArriveFromReminder_OnAnotherDate_RunsNothing()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 28, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        await Done(controller.Start());

        await Done(controller.ArriveFromReminder(new CheckInNotice(new DateOnly(2026, 10, 27), new TimeOnly(9, 32))));

        Assert.Equal(["status --json"], runner.CommandLines);
    }

    // Job 307, AC-6: already arrived (Arrive disabled in the model) books nothing.
    [Fact]
    public async Task ArriveFromReminder_AlreadyArrived_RunsNothing()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        runner.Answer = _ => ProcessResult.Exited(0, DueStatus("working", "\"08:00\""));
        await Done(controller.Start());
        Assert.False(controller.Model.CanRun(TrayAction.Arrive));

        await Done(controller.ArriveFromReminder(new CheckInNotice(new DateOnly(2026, 10, 27), new TimeOnly(9, 32))));

        Assert.Equal(["status --json"], runner.CommandLines);
    }

    // Job 307, AC-6: while another action runs, it books nothing.
    [Fact]
    public async Task ArriveFromReminder_WhileAnActionRuns_RunsNothing()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        await Done(controller.Start());
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task action = controller.Run(TrayAction.Arrive);
        await Done(runner.WhenCalls(2));

        Task fromReminder = controller.ArriveFromReminder(new CheckInNotice(new DateOnly(2026, 10, 27), new TimeOnly(9, 32)));

        Assert.Same(action, fromReminder);
        hold.SetResult(ProcessResult.Exited(0, string.Empty));
        await Done(action);
        Assert.Equal(["status --json", "arrive", "status --json"], runner.CommandLines);
    }

    // Job 498: the reminder bookings raised, and Changed as "changed", in the order they came.
    private static ConcurrentQueue<object> Events(TrayController which)
    {
        ConcurrentQueue<object> events = new();
        which.Changed += (_, _) => events.Enqueue("changed");
        which.ReminderBooked += (_, booking) => events.Enqueue(booking);
        return events;
    }

    private static CheckInNotice Notice932() => new CheckInNotice(new DateOnly(2026, 10, 27), new TimeOnly(9, 32));

    private async Task StartedDue()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        await Done(controller.Start());
        Assert.True(controller.Model.CanRun(TrayAction.Arrive));
    }

    // Job 498, AC-1: a successful booking is confirmed once with the notice, after the Changed of its refresh.
    [Fact]
    public async Task ArriveFromReminder_Booked_RaisesReminderBookedOnce_AfterChanged()
    {
        await StartedDue();
        ConcurrentQueue<object> events = Events(controller);
        CheckInNotice notice = Notice932();

        await Done(controller.ArriveFromReminder(notice));

        object[] seen = events.ToArray();
        Assert.Equal(3, seen.Length);
        Assert.Equal("changed", seen[0]);
        Assert.Equal("changed", seen[1]);
        ReminderBooking booking = Assert.IsType<ReminderBooking>(seen[2]);
        Assert.Same(notice, booking.Notice);
        Assert.True(booking.Booked);
        Assert.Null(booking.Error);
        Assert.Equal(["status --json", "arrive 9:32", "status --json"], runner.CommandLines);
    }

    // Job 498, AC-1: tm arrive exited 0, so it is booked even when the refresh after it fails.
    [Fact]
    public async Task ArriveFromReminder_RefreshFailsAfter_StillBooked()
    {
        await StartedDue();
        runner.Answer = arguments => arguments == "status --json"
            ? ProcessResult.Failed(ProcessOutcome.TimedOut)
            : ProcessResult.Exited(0, string.Empty);
        ConcurrentQueue<object> events = Events(controller);

        await Done(controller.ArriveFromReminder(Notice932()));

        Assert.Equal([TrayController.NoAnswer], controller.Model.InfoRows);
        ReminderBooking booking = Assert.Single(events.OfType<ReminderBooking>());
        Assert.True(booking.Booked);
    }

    public static TheoryData<int, string> ArriveFailures() => new()
    {
        { 1, "arrive: already booked" },
        { 3, TrayController.Locked },
    };

    // Job 498, AC-2: a failed tm arrive is reported with the menu's error row (exit 1: the cleaned first line).
    [Theory]
    [MemberData(nameof(ArriveFailures))]
    public async Task ArriveFromReminder_Fails_RaisesTheErrorRow(int exitCode, string row)
    {
        await StartedDue();
        runner.Answer = arguments => arguments == "status --json"
            ? ProcessResult.Exited(0, DueStatus())
            : ProcessResult.Exited(exitCode, "\u001b[31marrive: already booked\u001b[0m\n");
        ConcurrentQueue<object> events = Events(controller);

        await Done(controller.ArriveFromReminder(Notice932()));

        Assert.Equal([row], controller.Model.InfoRows);
        ReminderBooking booking = Assert.Single(events.OfType<ReminderBooking>());
        Assert.False(booking.Booked);
        Assert.Equal(row, booking.Error);
    }

    // Job 498, AC-2: tm missing at the booking is reported as not found.
    [Fact]
    public async Task ArriveFromReminder_TmMissing_RaisesNotFound()
    {
        string? path = Tm;
        using TrayController missing = new TrayController(runner, () => Volatile.Read(ref path), time, idle);
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        await Done(missing.Start());
        ConcurrentQueue<object> events = Events(missing);
        Volatile.Write(ref path, null);

        await Done(missing.ArriveFromReminder(Notice932()));

        ReminderBooking booking = Assert.Single(events.OfType<ReminderBooking>());
        Assert.Equal(TrayController.NotFound, booking.Error);
        Assert.Equal(["status --json"], runner.CommandLines);
    }

    // Job 498, AC-3: nothing is confirmed when the click runs nothing: a notice of another date, already arrived.
    [Fact]
    public async Task ArriveFromReminder_RunsNothing_RaisesNothing()
    {
        time.UtcNow = new DateTimeOffset(2026, 10, 28, 9, 32, 0, TimeSpan.Zero);
        AnswerDue();
        await Done(controller.Start());
        ConcurrentQueue<object> events = Events(controller);

        await Done(controller.ArriveFromReminder(Notice932()));

        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 32, 0, TimeSpan.Zero);
        runner.Answer = _ => ProcessResult.Exited(0, DueStatus("working", "\"08:00\""));
        await Done(controller.MenuOpened());
        Assert.False(controller.Model.CanRun(TrayAction.Arrive));
        await Done(controller.ArriveFromReminder(Notice932()));

        Assert.Empty(events.OfType<ReminderBooking>());
        Assert.Equal(["status --json", "status --json"], runner.CommandLines);
    }

    // Job 498, AC-3: nothing is confirmed while another action runs, nor for that menu Arrive.
    [Fact]
    public async Task ArriveFromReminder_WhileAnActionRuns_AndMenuArrive_RaiseNothing()
    {
        await StartedDue();
        ConcurrentQueue<object> events = Events(controller);
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task action = controller.Run(TrayAction.Arrive);
        await Done(runner.WhenCalls(2));

        Task fromReminder = controller.ArriveFromReminder(Notice932());
        hold.SetResult(ProcessResult.Exited(0, string.Empty));
        await Done(action);
        await Done(fromReminder);

        Assert.Empty(events.OfType<ReminderBooking>());
        Assert.Equal(["status --json", "arrive", "status --json"], runner.CommandLines);
    }

    // Job 498, AC-3: disposed while tm arrive runs, nothing is confirmed.
    [Fact]
    public async Task ArriveFromReminder_DisposedWhileBooking_RaisesNothing()
    {
        await StartedDue();
        ConcurrentQueue<object> events = Events(controller);
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task booking = controller.ArriveFromReminder(Notice932());
        await Done(runner.WhenCalls(2));

        controller.Dispose();
        hold.SetResult(ProcessResult.Exited(0, string.Empty));
        await Done(booking);

        Assert.Empty(events.OfType<ReminderBooking>());
    }

    // Job 499: sets the clock, fires the refresh timer and waits for that refresh.
    private async Task TickAt(int hour, int minute, int second = 0, int day = 27)
    {
        time.UtcNow = new DateTimeOffset(2026, 10, day, hour, minute, second, TimeSpan.Zero);
        time.Timers[0].Fire();
        await Done(controller.RefreshCompleted);
    }

    private void AnswerWith(string status) =>
        runner.Answer = arguments => ProcessResult.Exited(0, arguments == "status --json" ? status : string.Empty);

    // Job 499: starts at 9:32 with a due status; the first notice is raised.
    private async Task<ConcurrentQueue<CheckInNotice>> StartedWithFirstNotice(int second = 0, int day = 27)
    {
        time.UtcNow = new DateTimeOffset(2026, 10, day, 9, 32, second, TimeSpan.Zero);
        AnswerDue();
        ConcurrentQueue<CheckInNotice> notices = Reminders();
        await Done(controller.Start());
        Assert.Equal(new TimeOnly(9, 32), Assert.Single(notices).Time);
        return notices;
    }

    // Job 499, AC-1: due refreshes before the first notice's minute + 30 min raise nothing more (boundary 10:01:59).
    [Fact]
    public async Task RemindAgain_BeforeThirtyMinutes_RaisesNothing()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice(second: 40);

        await TickAt(9, 45);
        await TickAt(10, 1, 59);

        Assert.Equal(3, runner.Calls.Count);
        Assert.Single(notices);
    }

    // Job 499, AC-1: the first due refresh at 10:02:00 raises the second notice at its own minute and the date.
    [Fact]
    public async Task RemindAgain_AtThirtyMinutes_RaisesTheSecondNotice()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice(second: 40);
        await TickAt(10, 1, 59);
        Assert.Single(notices);

        await TickAt(10, 2, 0);

        Assert.Equal(
            [(new DateOnly(2026, 10, 27), new TimeOnly(9, 32)), (new DateOnly(2026, 10, 27), new TimeOnly(10, 2))],
            notices.Select(n => (n.Date, n.Time)));
    }

    // Job 499, AC-2: after two notices, nothing more that date (+60, +120 min); the next date starts again.
    [Fact]
    public async Task RemindAgain_AtMostTwoPerDate_ThenTheNextDateStartsAgain()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        await TickAt(10, 2);
        Assert.Equal(2, notices.Count);

        await TickAt(10, 32); // first notice (9:32) + 60 min
        await TickAt(11, 32); // first notice (9:32) + 120 min
        Assert.Equal(2, notices.Count);

        await TickAt(9, 45, day: 28);
        await TickAt(10, 14, day: 28);
        Assert.Equal(3, notices.Count);
        await TickAt(10, 15, day: 28);
        await TickAt(11, 15, day: 28);

        Assert.Equal(
            [
                (new DateOnly(2026, 10, 27), new TimeOnly(9, 32)), (new DateOnly(2026, 10, 27), new TimeOnly(10, 2)),
                (new DateOnly(2026, 10, 28), new TimeOnly(9, 45)), (new DateOnly(2026, 10, 28), new TimeOnly(10, 15)),
            ],
            notices.Select(n => (n.Date, n.Time)));
    }

    // Job 499, AC-3: not due when the second notice's time comes (idle, then working): nothing; the next due refresh
    // raises it at its own minute.
    [Fact]
    public async Task RemindAgain_NotDueAtThirtyMinutes_WaitsForTheNextDueRefresh()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();

        idle.Since = TimeSpan.FromMinutes(5);
        await TickAt(10, 2);
        Assert.Single(notices);

        idle.Since = TimeSpan.FromSeconds(10);
        AnswerWith(DueStatus("working", "\"10:00\""));
        await TickAt(10, 3);
        Assert.Single(notices);

        AnswerDue();
        await TickAt(10, 7);

        Assert.Equal(2, notices.Count);
        Assert.Equal(new TimeOnly(10, 7), notices.Last().Time);
    }

    // Job 499, AC-4: once a click booked the notice (tm arrive exit 0, status still due), no second notice; the click
    // comes after 30 min, so even the action's own refresh raises nothing.
    [Fact]
    public async Task RemindAgain_AfterAClickThatBooked_RaisesNothing()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 10, 5, 0, TimeSpan.Zero);

        await Done(controller.ArriveFromReminder(notices.First()));
        await TickAt(10, 10);
        await TickAt(11, 0);

        Assert.Equal(["status --json", "arrive 9:32", "status --json", "status --json", "status --json"], runner.CommandLines);
        Assert.Single(notices);
    }

    // Job 499, AC-4: a click whose tm arrive failed (status still out) also stops the second notice.
    [Fact]
    public async Task RemindAgain_AfterAClickThatFailed_RaisesNothing()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        runner.Answer = arguments => arguments == "status --json"
            ? ProcessResult.Exited(0, DueStatus())
            : ProcessResult.Exited(1, "arrive: failed\n");
        ConcurrentQueue<ReminderBooking> bookings = new();
        controller.ReminderBooked += (_, booking) => bookings.Enqueue(booking);
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 9, 40, 0, TimeSpan.Zero);

        await Done(controller.ArriveFromReminder(notices.First()));
        Assert.False(Assert.Single(bookings).Booked);
        AnswerDue();
        await TickAt(10, 2);
        await TickAt(10, 30);

        Assert.Single(notices);
    }

    // Job 499, AC-4: a click with a notice of another date runs nothing, so the second notice still comes.
    [Fact]
    public async Task RemindAgain_AfterAClickOnAnotherDate_StillComes()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice(day: 28);

        await Done(controller.ArriveFromReminder(Notice932()));
        Assert.Equal(["status --json"], runner.CommandLines);
        await TickAt(10, 2, day: 28);

        Assert.Equal(2, notices.Count);
        Assert.Equal((new DateOnly(2026, 10, 28), new TimeOnly(10, 2)), (notices.Last().Date, notices.Last().Time));
    }

    // Job 499, AC-4: a click while Arrive is disabled runs nothing, so the second notice still comes once due again.
    [Fact]
    public async Task RemindAgain_AfterAClickWithArriveDisabled_StillComes()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        AnswerWith(DueStatus("working", "\"09:35\""));
        await TickAt(9, 40);
        Assert.False(controller.Model.CanRun(TrayAction.Arrive));

        await Done(controller.ArriveFromReminder(notices.First()));
        AnswerDue();
        await TickAt(10, 2);

        Assert.DoesNotContain("arrive 9:32", runner.CommandLines);
        Assert.Equal(2, notices.Count);
        Assert.Equal(new TimeOnly(10, 2), notices.Last().Time);
    }

    // Job 499, AC-4: a click while another action runs is ignored, so the second notice still comes.
    [Fact]
    public async Task RemindAgain_AfterAClickWhileAnActionRuns_StillComes()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        Task action = controller.Run(TrayAction.Arrive);
        await Done(runner.WhenCalls(2));

        Task fromReminder = controller.ArriveFromReminder(notices.First());
        Assert.Same(action, fromReminder);
        hold.SetResult(ProcessResult.Exited(1, "arrive: failed\n"));
        await Done(action);
        await TickAt(10, 2);

        Assert.DoesNotContain("arrive 9:32", runner.CommandLines);
        Assert.Equal(2, notices.Count);
        Assert.Equal(new TimeOnly(10, 2), notices.Last().Time);
    }

    // Job 499, AC-5: booked another way (working, then out with an arrival): not due, nothing; due again later the
    // same date: the second notice, then nothing more.
    [Fact]
    public async Task RemindAgain_BookedAnotherWay_NothingUntilDueAgain()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();

        AnswerWith(DueStatus("working", "\"09:50\""));
        await TickAt(10, 5);
        AnswerWith(DueStatus("out", "\"09:50\""));
        await TickAt(10, 10);
        Assert.Single(notices);

        AnswerDue();
        await TickAt(10, 15);
        Assert.Equal(2, notices.Count);
        Assert.Equal(new TimeOnly(10, 15), notices.Last().Time);

        await TickAt(11, 0);
        Assert.Equal(2, notices.Count);
    }

    // Job 499, AC-6: a failed refresh at 10:02 raises nothing and does not count; the next due refresh raises the second.
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task RemindAgain_FailedRefresh_RaisesNothing_AndDoesNotCount(int index)
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        runner.Answer = _ => FailureCases[index].Result;
        await TickAt(10, 2);
        Assert.Equal([FailureCases[index].Row], controller.Model.InfoRows);
        Assert.Single(notices);

        AnswerDue();
        await TickAt(10, 3);

        Assert.Equal(2, notices.Count);
        Assert.Equal(new TimeOnly(10, 3), notices.Last().Time);
    }

    // Job 499, AC-6: a due refresh that completes after Dispose raises nothing, and nothing runs after it.
    [Fact]
    public async Task RemindAgain_RefreshCompletingAfterDispose_RaisesNothing()
    {
        ConcurrentQueue<CheckInNotice> notices = await StartedWithFirstNotice();
        TaskCompletionSource<ProcessResult> hold = runner.Hold();
        time.UtcNow = new DateTimeOffset(2026, 10, 27, 10, 2, 0, TimeSpan.Zero);
        time.Timers[0].Fire();
        Task refresh = controller.RefreshCompleted;
        await Done(runner.WhenCalls(2));

        controller.Dispose();
        hold.SetResult(ProcessResult.Exited(0, DueStatus()));
        await Done(refresh);
        await Done(controller.Refresh());

        Assert.Single(notices);
        Assert.Equal(2, runner.Calls.Count);
    }
}
