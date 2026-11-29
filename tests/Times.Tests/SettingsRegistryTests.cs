namespace Times.Tests;

public sealed class SettingsRegistryTests
{
    // AC-1 (091); AC-1 (093): the daily target comes first, then the two update settings.
    [Fact]
    public void CreateDefault_RegistersTheDailyTargetFirst()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;
        Setting setting = all[0];

        Assert.Equal(
            ["daily-target", "alert-target", "alert-limit", "checkin-reminder", "check-breaks", "check-max-work", "check-rest", "holiday-country", "holiday-state", "vacation-days", "report-rounding", "update-mode", "update-channel", "context-note"],
            all.Select(s => s.Name));
        Assert.Equal("daily-target", setting.Name);
        Assert.Equal("Daily work target in minutes (480 = 8:00)", setting.Description);
        Assert.Equal(SettingKind.Number, setting.Kind);
        Assert.Equal(480, setting.Default);
        Assert.Equal(0, setting.Min);
        Assert.Equal(1440, setting.Max);
    }

    // AC-1 (104); AC-5 (113); AC-6 (114); AC-5 (115): after the daily target, the two alerts, the three checks and the two holiday settings.
    [Fact]
    public void CreateDefault_RegistersReportRoundingAfterTheDailyTargetAndTheAlerts()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;
        Setting setting = all[10];

        Assert.Equal("daily-target", all[0].Name);
        Assert.Equal("report-rounding", setting.Name);
        Assert.Equal(SettingsRegistry.ReportRoundingName, setting.Name);
        Assert.Equal(SettingKind.Choice, setting.Kind);
        Assert.Equal(["off", "5 min", "10 min", "15 min"], setting.Options);
        Assert.Equal("off", setting.Default);
        Assert.False(string.IsNullOrWhiteSpace(setting.Description));
    }

    // AC-1 (307): checkin-reminder is a Choice off, 7:00 … 11:00 in half-hour steps, default 9:30, right after alert-limit.
    [Fact]
    public void CreateDefault_RegistersCheckInReminder_RightAfterAlertLimit()
    {
        List<Setting> all = SettingsRegistry.CreateDefault().Settings.ToList();
        int limit = all.FindIndex(s => s.Name == SettingsRegistry.AlertLimitName);
        Setting setting = all[limit + 1];

        Assert.Equal("checkin-reminder", setting.Name);
        Assert.Equal(SettingsRegistry.CheckInReminderName, setting.Name);
        Assert.Equal("Remind me to book my arrival from this time on workdays", setting.Description);
        Assert.Equal(SettingKind.Choice, setting.Kind);
        Assert.Equal(["off", "7:00", "7:30", "8:00", "8:30", "9:00", "9:30", "10:00", "10:30", "11:00"], setting.Options);
        Assert.Equal("9:30", setting.Default);
    }

    // AC-5 (113)
    [Fact]
    public void CreateDefault_RegistersBothAlertsAsOnOff_DefaultOn_RightAfterTheDailyTarget()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;

        Assert.Equal(["daily-target", "alert-target", "alert-limit"], all.Take(3).Select(s => s.Name));
        Assert.Equal(SettingsRegistry.AlertTargetName, all[1].Name);
        Assert.Equal(SettingsRegistry.AlertLimitName, all[2].Name);
        Assert.Equal("Ring and show a hint when today's work reaches the daily target (needs the live clock, while working)", all[1].Description);
        Assert.Equal("Ring and show a hint 15 minutes before 10 hours of work (needs the live clock, while working)", all[2].Description);
        foreach (Setting setting in all.Skip(1).Take(2))
        {
            Assert.Contains("live clock", setting.Description);
            Assert.Equal(SettingKind.OnOff, setting.Kind);
            Assert.Equal(true, setting.Default);
        }
    }

    // AC-1 (116): vacation-days is a Number 0..366, default 30, right after holiday-state.
    [Fact]
    public void CreateDefault_RegistersVacationDays_RightAfterHolidayState()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;
        int state = all.ToList().FindIndex(s => s.Name == SettingsRegistry.HolidayStateName);
        Setting setting = all[state + 1];

        Assert.Equal("vacation-days", setting.Name);
        Assert.Equal(SettingsRegistry.VacationDaysName, setting.Name);
        Assert.Equal("Vacation days per year", setting.Description);
        Assert.Equal(SettingKind.Number, setting.Kind);
        Assert.Equal(30, setting.Default);
        Assert.Equal(0, setting.Min);
        Assert.Equal(366, setting.Max);
        Assert.True(setting.Accepts(0));
        Assert.True(setting.Accepts(366));
        Assert.False(setting.Accepts(367));
        Assert.False(setting.Accepts(-1));
    }

    // AC-1 (104)
    [Theory]
    [InlineData("off", 0)]
    [InlineData("5 min", 5)]
    [InlineData("10 min", 10)]
    [InlineData("15 min", 15)]
    [InlineData("7 min", 0)]
    [InlineData("15 MIN", 0)]
    [InlineData(" 15 min", 0)]
    [InlineData("15", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void ReportRoundingMinutes_MapsOnlyTheExactOptions(string? option, int expected)
    {
        Assert.Equal(expected, SettingsRegistry.ReportRoundingMinutes(option));
    }

    // AC-1 (093)
    [Fact]
    public void CreateDefault_RegistersUpdateModeAndChannelChoices()
    {
        SettingsRegistry registry = SettingsRegistry.CreateDefault();

        Assert.True(registry.TryGet("update-mode", out Setting mode));
        Assert.Equal(SettingKind.Choice, mode.Kind);
        Assert.Equal(["notify only", "install on quit", "install and restart"], mode.Options);
        Assert.Equal("notify only", mode.Default);
        Assert.False(string.IsNullOrWhiteSpace(mode.Description));

        Assert.True(registry.TryGet("update-channel", out Setting channel));
        Assert.Equal(SettingKind.Choice, channel.Kind);
        Assert.Equal(["stable", "beta", "develop"], channel.Options);
        Assert.Equal("stable", channel.Default);
        Assert.False(string.IsNullOrWhiteSpace(channel.Description));
    }

    // AC-1 (500): context-note is an OnOff setting, default off, registered directly after update-channel (last).
    [Fact]
    public void CreateDefault_RegistersContextNoteLast_OffByDefault()
    {
        SettingsRegistry registry = SettingsRegistry.CreateDefault();
        IReadOnlyList<Setting> all = registry.Settings;

        Assert.True(registry.TryGet(SettingsRegistry.ContextNoteName, out Setting note));
        Assert.Equal("context-note", note.Name);
        Assert.Equal(SettingKind.OnOff, note.Kind);
        Assert.False(Assert.IsType<bool>(note.Default));
        Assert.Equal("Open the work item's Context note when a checkpoint with a #project is booked today", note.Description);
        int index = all.ToList().FindIndex(s => s.Name == "context-note");
        Assert.Equal(all.Count - 1, index);
        Assert.Equal("update-channel", all[index - 1].Name);
    }

    // AC-1
    [Fact]
    public void Register_KeepsRegistrationOrder_AndEveryField()
    {
        SettingsRegistry registry = new SettingsRegistry();

        registry.RegisterOnOff("round", "Round times", true);
        registry.RegisterNumber("target", "Daily target", 480, 0, 720);
        registry.RegisterChoice("theme", "Theme", "light", ["dark", "light"]);
        registry.RegisterNumber("a", "Single letter, min equals max", -3, -3, -3);
        registry.RegisterOnOff("a1234567890-abcdefghijklmnopqrstuvwxyz12", "Forty characters", false);

        Assert.Equal(["round", "target", "theme", "a", "a1234567890-abcdefghijklmnopqrstuvwxyz12"], registry.Settings.Select(s => s.Name));
        Setting target = registry.Settings[1];
        Assert.Equal(SettingKind.Number, target.Kind);
        Assert.Equal("Daily target", target.Description);
        Assert.Equal(480, target.Default);
        Assert.Equal(0, target.Min);
        Assert.Equal(720, target.Max);
        Setting theme = registry.Settings[2];
        Assert.Equal(SettingKind.Choice, theme.Kind);
        Assert.Equal("light", theme.Default);
        Assert.Equal(["dark", "light"], theme.Options);
        Assert.Equal(true, registry.Settings[0].Default);
        Assert.True(registry.TryGet("theme", out Setting found) && found == theme);
        Assert.False(registry.TryGet("Theme", out _));
    }

    // AC-1
    [Theory]
    [InlineData("")]
    [InlineData("Round")]
    [InlineData("1round")]
    [InlineData("-round")]
    [InlineData("round time")]
    [InlineData("round_time")]
    [InlineData("round\n")]
    [InlineData("ründ")]
    [InlineData("a1234567890-abcdefghijklmnopqrstuvwxyz123")]
    public void Register_InvalidName_Throws_AndAddsNothing(string name)
    {
        SettingsRegistry registry = new SettingsRegistry();

        Assert.Throws<ArgumentException>(() => registry.RegisterOnOff(name, "Description", false));
        Assert.Throws<ArgumentException>(() => registry.RegisterNumber(name, "Description", 1, 0, 2));
        Assert.Throws<ArgumentException>(() => registry.RegisterChoice(name, "Description", "a", ["a", "b"]));

        Assert.Empty(registry.Settings);
    }

    // AC-1
    [Fact]
    public void Register_DuplicateName_Throws_WhateverTheKind_AndAddsNothing()
    {
        SettingsRegistry registry = new SettingsRegistry();
        registry.RegisterOnOff("round", "Round times", false);

        Assert.Throws<ArgumentException>(() => registry.RegisterOnOff("round", "Again", true));
        Assert.Throws<ArgumentException>(() => registry.RegisterNumber("round", "Again", 1, 0, 2));
        Assert.Throws<ArgumentException>(() => registry.RegisterChoice("round", "Again", "a", ["a", "b"]));

        Setting only = Assert.Single(registry.Settings);
        Assert.Equal("Round times", only.Description);
    }

    // AC-1
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\n")]
    public void Register_BlankDescription_Throws_AndAddsNothing(string description)
    {
        SettingsRegistry registry = new SettingsRegistry();

        Assert.Throws<ArgumentException>(() => registry.RegisterOnOff("round", description, false));
        Assert.Throws<ArgumentException>(() => registry.RegisterNumber("target", description, 1, 0, 2));
        Assert.Throws<ArgumentException>(() => registry.RegisterChoice("theme", description, "a", ["a", "b"]));

        Assert.Empty(registry.Settings);
    }

    // AC-1
    [Theory]
    [InlineData(5, 6, 4)] // min > max
    [InlineData(-1, 0, 10)] // default below min
    [InlineData(11, 0, 10)] // default above max
    public void RegisterNumber_BadRange_Throws_AndAddsNothing(int defaultValue, int min, int max)
    {
        SettingsRegistry registry = new SettingsRegistry();

        Assert.Throws<ArgumentException>(() => registry.RegisterNumber("target", "Target", defaultValue, min, max));

        Assert.Empty(registry.Settings);
    }

    public static TheoryData<string, string[]> BadChoices => new()
    {
        { "a", [] },
        { "a", ["a"] },
        { "a", ["a", "a"] },
        { "a", ["a", "b", "a"] },
        { "a", ["a", ""] },
        { "a", ["a", "  "] },
        { "a", ["a", "b\u0007"] },
        { "a", ["a", "b‮c"] },
        { "a", ["a", "b​c"] },
        { "a", ["a", new string('x', 41)] },
        { "c", ["a", "b"] },
        { "A", ["a", "b"] },
    };

    // AC-1
    [Theory]
    [MemberData(nameof(BadChoices))]
    public void RegisterChoice_BadOptionsOrDefault_Throws_AndAddsNothing(string defaultValue, string[] options)
    {
        SettingsRegistry registry = new SettingsRegistry();

        Assert.Throws<ArgumentException>(() => registry.RegisterChoice("theme", "Theme", defaultValue, options));

        Assert.Empty(registry.Settings);
    }

    // AC-1 (a lone surrogate cannot travel through theory data, which replaces it)
    [Fact]
    public void RegisterChoice_OptionWithALoneSurrogate_Throws_AndAddsNothing()
    {
        SettingsRegistry registry = new SettingsRegistry();

        Assert.Throws<ArgumentException>(() => registry.RegisterChoice("theme", "Theme", "a", ["a", "b\ud800"]));

        Assert.Empty(registry.Settings);
    }

    // AC-1
    [Fact]
    public void RegisterChoice_FortyCharacterOption_IsFine_AndOptionsAreCopied()
    {
        SettingsRegistry registry = new SettingsRegistry();
        string[] options = ["a", new string('x', 40)];

        registry.RegisterChoice("theme", "Theme", "a", options);
        options[0] = "changed";

        Assert.Equal(["a", new string('x', 40)], registry.Settings[0].Options);
    }

    // AC-6 (114)
    [Fact]
    public void CreateDefault_RegistersTheThreeChecksAsOnOff_DefaultOn_RightAfterTheAlerts()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;

        // Job 307 put checkin-reminder between the alerts and the checks.
        Assert.Equal(["alert-limit", "checkin-reminder", "check-breaks", "check-max-work", "check-rest", "holiday-country"],
            all.Skip(2).Take(6).Select(s => s.Name));
        Assert.Equal(SettingsRegistry.CheckBreaksName, all[4].Name);
        Assert.Equal(SettingsRegistry.CheckMaxWorkName, all[5].Name);
        Assert.Equal(SettingsRegistry.CheckRestName, all[6].Name);
        Assert.Equal("Warn when breaks are shorter than the law requires", all[4].Description);
        Assert.Equal("Warn when a day has more than 10 hours of work", all[5].Description);
        Assert.Equal("Warn when the rest between two working days is under 11 hours", all[6].Description);
        foreach (Setting setting in all.Skip(4).Take(3))
        {
            Assert.Equal(SettingKind.OnOff, setting.Kind);
            Assert.Equal(true, setting.Default);
        }
    }

    // AC-5 (115)
    [Fact]
    public void CreateDefault_RegistersTheHolidayChoicesRightAfterCheckRest()
    {
        IReadOnlyList<Setting> all = SettingsRegistry.CreateDefault().Settings;
        int rest = all.ToList().FindIndex(s => s.Name == SettingsRegistry.CheckRestName);
        Setting country = all[rest + 1];
        Setting state = all[rest + 2];

        Assert.Equal(SettingsRegistry.HolidayCountryName, country.Name);
        Assert.Equal("holiday-country", country.Name);
        Assert.Equal(SettingKind.Choice, country.Kind);
        Assert.Equal(["none", "Germany"], country.Options);
        Assert.Equal("none", country.Default);
        Assert.Equal(SettingsRegistry.HolidayStateName, state.Name);
        Assert.Equal("holiday-state", state.Name);
        Assert.Equal(SettingKind.Choice, state.Kind);
        Assert.Equal(
            ["none", "BB", "BE", "BW", "BY", "HB", "HE", "HH", "MV", "NI", "NW", "RP", "SH", "SL", "SN", "ST", "TH"],
            state.Options);
        Assert.Equal("none", state.Default);
        Assert.False(string.IsNullOrWhiteSpace(country.Description));
        Assert.False(string.IsNullOrWhiteSpace(state.Description));
    }
}
