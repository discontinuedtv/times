using System.Globalization;

namespace Times.Tests;

public class DayStoreTests
{
    private static readonly DateOnly Day = new(2026, 10, 27);

    // AC-11
    [Fact]
    public void PathFor_UsesInvariantFileName_UnderGermanCulture()
    {
        using TempFolder temp = new TempFolder(create: false);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(Path.Combine(temp.Path, "2026-10-27.json"), new DayStore(temp.Path).PathFor(Day));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // AC-11
    [Fact]
    public void Exists_IsFalse_WhenFolderIsMissing_AndDoesNotCreateIt()
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.False(new DayStore(temp.Path).Exists(Day));
        Assert.False(Directory.Exists(temp.Path));
    }

    // AC-11
    [Fact]
    public void Exists_IsFalse_WhenFileIsMissing()
    {
        using TempFolder temp = new TempFolder();

        Assert.False(new DayStore(temp.Path).Exists(Day));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    // AC-11
    [Fact]
    public void Exists_IsTrue_AfterTheFileIsWritten()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "2026-10-27.json"), "{}");

        Assert.True(store.Exists(Day));
        Assert.False(store.Exists(Day.AddDays(1)));
    }

    // Snapshot of the working directory, to prove nothing was written relative to it.
    private static string[] WorkingDirectoryEntries() =>
        Directory.EnumerateFileSystemEntries(Directory.GetCurrentDirectory()).Order(StringComparer.Ordinal).ToArray();

    // AC-8
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Times")]
    [InlineData("./data")]
    [InlineData("data/Times")]
    public void IsValidFolder_RejectsEmptyWhitespaceAndRelative(string folder)
    {
        Assert.False(DayStore.IsValidFolder(folder));
    }

    // AC-8
    [Fact]
    public void IsValidFolder_AcceptsAbsolutePath()
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.True(DayStore.IsValidFolder(temp.Path));
    }

    // AC-8
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Times")]
    [InlineData("./data")]
    public void Save_WithInvalidFolder_ThrowsAndWritesNothing(string folder)
    {
        string[] before = WorkingDirectoryEntries();

        Assert.Throws<InvalidOperationException>(() =>
            new DayStore(folder).Save(Day, DayRecord.Empty.Add(Arrival(8, 15))));

        Assert.Equal(before, WorkingDirectoryEntries());
    }

    // 051 AC-1
    [Theory]
    [InlineData("", " ")]
    [InlineData("", "\t")]
    [InlineData("", "\u00a0")]
    [InlineData("", "\u2003")]
    [InlineData("", "\n")]
    [InlineData(" ", "")]
    [InlineData("\t", " ")]
    public void IsValidFolder_RejectsEdgeWhitespace(string before, string after)
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.False(DayStore.IsValidFolder(before + temp.Path + after));
    }

    // 051 AC-1
    [Fact]
    public void IsValidFolder_AcceptsASpaceInsideThePath()
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.True(DayStore.IsValidFolder(Path.Combine(temp.Path, "my times")));
    }

    // 051 AC-6
    [Theory]
    [InlineData("", " ")]
    [InlineData("", "\t")]
    [InlineData("", "\u00a0")]
    [InlineData(" ", "")]
    public void Save_WithEdgeWhitespace_ThrowsAndCreatesNothing(string before, string after)
    {
        using TempFolder temp = new TempFolder(create: false);
        string padded = before + temp.Path + after;

        Assert.Throws<InvalidOperationException>(() =>
            new DayStore(padded).Save(Day, DayRecord.Empty.Add(Arrival(8, 15))));

        Assert.False(Directory.Exists(padded));
        Assert.False(File.Exists(padded));
        Assert.False(Directory.Exists(temp.Path));
    }

    // 051 AC-6
    [Theory]
    [InlineData("", " ")]
    [InlineData("", "\t")]
    [InlineData(" ", "")]
    public void ProjectStoreSave_WithEdgeWhitespace_ThrowsAndCreatesNothing(string before, string after)
    {
        using TempFolder temp = new TempFolder(create: false);
        string padded = before + temp.Path + after;

        Assert.Throws<InvalidOperationException>(() =>
            new ProjectStore(padded).Save(ProjectList.Empty.Add(new Project(1, "first"))));

        Assert.False(Directory.Exists(padded));
        Assert.False(File.Exists(padded));
        Assert.False(Directory.Exists(temp.Path));
    }

    // AC-1, AC-4
    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        DayRecord record = new DayRecord([Arrival(8, 15), Leaving(12, 0), Arrival(13, 0), Leaving(17, 30)]);

        store.Save(Day, record);

        Assert.Equal(record, store.Load(Day));
        Assert.Equal(DayRecord.Empty, store.Load(Day.AddDays(1)));
    }

    // AC-1, AC-3 (017)
    [Fact]
    public void Save_WritesEntriesFormat_InTimeOrder_UnderGermanCulture()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            store.Save(Day, DayRecord.Empty.Add(Leaving(12, 0)).Add(Arrival(8, 15)));
            Assert.Equal(
                "{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:15\"},{\"kind\":\"leaving\",\"time\":\"12:00\"}]}",
                File.ReadAllText(store.PathFor(Day)));

            store.Save(Day, DayRecord.Empty.Add(Arrival(8, 5)));
            Assert.Equal("{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:05\"}]}", File.ReadAllText(store.PathFor(Day)));
            Assert.Equal(DayRecord.Empty.Add(Arrival(8, 5)), store.Load(Day));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // AC-6 (017)
    [Theory]
    [InlineData("{\"arrival\":\"08:15\",\"leaving\":\"17:30\"}", "A08:15 L17:30")]
    [InlineData("{\"leaving\":\"17:30\",\"arrival\":\"08:15\"}", "A08:15 L17:30")]
    [InlineData("{\"arrival\":\"08:15\"}", "A08:15")]
    [InlineData("{\"leaving\":\"17:30\"}", "L17:30")]
    [InlineData("{\"arrival\":\"17:30\",\"leaving\":\"08:15\"}", "L08:15 A17:30")]
    [InlineData("{}", "")]
    [InlineData("{\"entries\":[]}", "")]
    [InlineData("{\"entries\":[{\"kind\":\"leaving\",\"time\":\"12:00\"},{\"kind\":\"arrival\",\"time\":\"08:00\"}]}", "A08:00 L12:00")]
    public void Load_ReadsLegacyAndNewFormat_InTimeOrder(string contents, string expected)
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), contents);

        Assert.Equal(expected, Describe(store.Load(Day)));
    }

    // AC-7 (017)
    [Fact]
    public void Load_LegacyFile_DoesNotRewriteIt()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), "{\"arrival\":\"08:15\"}");
        DateTime written = File.GetLastWriteTimeUtc(store.PathFor(Day));

        store.Load(Day);

        Assert.Equal("{\"arrival\":\"08:15\"}", File.ReadAllText(store.PathFor(Day)));
        Assert.Equal(written, File.GetLastWriteTimeUtc(store.PathFor(Day)));
    }

    // AC-9
    [Fact]
    public void Load_WhenFolderIsMissing_GivesEmptyDay_AndCreatesNothing()
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.Equal(DayRecord.Empty, new DayStore(temp.Path).Load(Day));
        Assert.False(Directory.Exists(temp.Path));
    }

    // AC-9
    [Fact]
    public void Save_CreatesMissingFolder_AndLeavesNoTempFile()
    {
        using TempFolder temp = new TempFolder(create: false);
        DayStore store = new DayStore(temp.Path);

        store.Save(Day, DayRecord.Empty.Add(Leaving(17, 30)));
        store.Save(Day, DayRecord.Empty.Add(Leaving(17, 45)));

        Assert.Equal([store.PathFor(Day)], Directory.EnumerateFileSystemEntries(temp.Path));
        Assert.Equal([Leaving(17, 45)], store.Load(Day).Entries);
    }

    // AC-10, AC-8 (017)
    [Theory]
    [InlineData("{not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"arrival\":\"8:15\"}")]
    [InlineData("{\"arrival\":\"08:15:00\"}")]
    [InlineData("{\"arrival\":815}")]
    [InlineData("{\"entries\":[{\"kind\":\"lunch\",\"time\":\"08:15\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"Arrival\",\"time\":\"08:15\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":1,\"time\":\"08:15\"}]}")]
    [InlineData("{\"entries\":[{\"time\":\"08:15\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":\"8:15\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:15:00\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":null}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":815}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:15\",\"time\":\"09:00\"}]}")]
    [InlineData("{\"entries\":[\"08:15\"]}")]
    [InlineData("{\"entries\":{}}")]
    [InlineData("{\"entries\":\"08:15\"}")]
    [InlineData("{\"entries\":null}")]
    [InlineData("{\"entries\":[],\"entries\":[]}")]
    [InlineData("{\"entries\":[],\"arrival\":\"08:15\"}")]
    [InlineData("{\"leaving\":\"17:30\",\"entries\":[]}")]
    [InlineData("{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:15\"}]} []")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\u202Edef\"}]}")] // AC-8 (056)
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\u200Bdef\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\u202edef\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\ud800def\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\udc00def\"}]}")]
    public void Load_InvalidFile_ThrowsInvalidData(string contents)
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), contents);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => store.Load(Day));
        Assert.Equal("The file for 2026-10-27 is not a valid day file.", ex.Message);
    }

    // AC-10
    [Fact]
    public void Load_TooLargeFile_ThrowsInvalidData()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), new string(' ', (int)DayStore.MaxFileBytes + 1) + "{}");

        Assert.Throws<InvalidDataException>(() => store.Load(Day));
    }

    // AC-8
    [Theory]
    [InlineData("")]
    [InlineData("Times")]
    public void Load_WithInvalidFolder_Throws(string folder)
    {
        Assert.Throws<InvalidOperationException>(() => new DayStore(folder).Load(Day));
    }

    // AC-6 (036)
    [Fact]
    public void SaveThenLoad_RoundTripsBreaksAndCheckpoints()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        DayRecord record = new DayRecord(
        [
            Arrival(8, 0),
            new DayEntry(EntryKind.BreakStart, new TimeOnly(12, 0)),
            new DayEntry(EntryKind.BreakEnd, new TimeOnly(12, 30)),
            new DayEntry(EntryKind.Checkpoint, new TimeOnly(9, 30), "Standup [x]", 5678),
            new DayEntry(EntryKind.Checkpoint, new TimeOnly(15, 0), "2024 review", null),
            Leaving(17, 0),
        ]);

        store.Save(Day, record);

        Assert.Equal(record, store.Load(Day));
        Assert.Equal(
            "{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:00\"}," +
            "{\"kind\":\"checkpoint\",\"time\":\"09:30\",\"name\":\"Standup [x]\",\"workItem\":5678}," +
            "{\"kind\":\"breakStart\",\"time\":\"12:00\"},{\"kind\":\"breakEnd\",\"time\":\"12:30\"}," +
            "{\"kind\":\"checkpoint\",\"time\":\"15:00\",\"name\":\"2024 review\"}," +
            "{\"kind\":\"leaving\",\"time\":\"17:00\"}]}",
            File.ReadAllText(store.PathFor(Day)));
    }

    // AC-7 (036)
    [Theory]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"A\",\"workItem\":0}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"lunch\",\"time\":\"09:00\"}]}")]
    public void Load_InvalidCheckpointOrKind_ThrowsInvalidData(string contents)
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), contents);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => store.Load(Day));
        Assert.Equal("The file for 2026-10-27 is not a valid day file.", ex.Message);
    }

    // AC-6 (095): a day file with a hidden code point in a checkpoint name is unreadable, like a Cf name.
    [Theory]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\u115fdef\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\udb40\\udd00def\"}]}")]
    [InlineData("{\"entries\":[{\"kind\":\"checkpoint\",\"time\":\"09:00\",\"name\":\"abc\\u200bdef\"}]}")]
    public void Load_InvisibleCheckpointName_ThrowsInvalidData(string contents)
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), contents);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => store.Load(Day));
        Assert.Equal("The file for 2026-10-27 is not a valid day file.", ex.Message);
    }

    private static DayEntry Arrival(int hour, int minute) => new(EntryKind.Arrival, new TimeOnly(hour, minute));

    private static DayEntry Leaving(int hour, int minute) => new(EntryKind.Leaving, new TimeOnly(hour, minute));

    private static string Describe(DayRecord record) =>
        string.Join(' ', record.Entries.Select(e =>
            (e.Kind == EntryKind.Arrival ? "A" : "L") + e.Time.ToString("HH:mm", CultureInfo.InvariantCulture)));

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // AC-1 (086)
    [Theory]
    [MemberData(nameof(DayRecordTests.LoneSurrogateDayFiles), MemberType = typeof(DayRecordTests))]
    public void Load_LoneSurrogateInNameKindOrTime_ThrowsInvalidData(string contents)
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), contents);

        Exception? thrown = Record.Exception(() => store.Load(Day));

        InvalidDataException ex = Assert.IsType<InvalidDataException>(thrown);
        Assert.Equal("The file for 2026-10-27 is not a valid day file.", ex.Message);
    }

    // AC-5 (086)
    [Fact]
    public void Load_Fifo_IsRefused_WithoutBlocking_AndStaysAFifo()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        SpecialFiles.MakeFifo(store.PathFor(Day));

        Exception? thrown = SpecialFiles.RunWithin(Timeout, () => store.Load(Day));

        InvalidDataException ex = Assert.IsType<InvalidDataException>(thrown);
        Assert.Equal("The file for 2026-10-27 is not a regular file.", ex.Message);
        Assert.True(SpecialFiles.IsFifo(store.PathFor(Day)));
    }

    // AC-5 (086)
    [Fact]
    public void Load_LinkToFifo_IsRefused_WithoutBlocking_AndBothStay()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        string fifo = Path.Combine(temp.Path, "pipe");
        SpecialFiles.MakeFifo(fifo);
        File.CreateSymbolicLink(store.PathFor(Day), fifo);

        Exception? thrown = SpecialFiles.RunWithin(Timeout, () => store.Load(Day));

        InvalidDataException ex = Assert.IsType<InvalidDataException>(thrown);
        Assert.Equal("The file for 2026-10-27 is not a regular file.", ex.Message);
        Assert.True(SpecialFiles.IsFifo(fifo));
        Assert.Equal(fifo, new FileInfo(store.PathFor(Day)).LinkTarget);
    }

    // AC-7 (086)
    [Fact]
    public void Load_TooLargeFile_HasTheTooLargeMessage()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), new string(' ', (int)DayStore.MaxFileBytes - 1) + "{}");
        Assert.Equal(DayStore.MaxFileBytes + 1, new FileInfo(store.PathFor(Day)).Length);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => store.Load(Day));
        Assert.Equal("The file for 2026-10-27 is too large to be a day file.", ex.Message);
    }

    // AC-7 (086)
    [Fact]
    public void Load_LinkToTooLargeFile_HasTheTooLargeMessage_AndLeavesItUnchanged()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        string target = Path.Combine(temp.Path, "big.json");
        File.WriteAllText(target, new string(' ', (int)DayStore.MaxFileBytes - 1) + "{}");
        byte[] before = File.ReadAllBytes(target);
        File.CreateSymbolicLink(store.PathFor(Day), target);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => store.Load(Day));
        Assert.Equal("The file for 2026-10-27 is too large to be a day file.", ex.Message);
        Assert.Equal(before, File.ReadAllBytes(target));
    }

    // AC-7 (086)
    [Fact]
    public void Load_FileOfExactlyMaxBytes_Loads()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        string json = "{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:15\"}]}";
        File.WriteAllText(store.PathFor(Day), new string(' ', (int)DayStore.MaxFileBytes - json.Length) + json);
        Assert.Equal(DayStore.MaxFileBytes, new FileInfo(store.PathFor(Day)).Length);

        Assert.Equal("A08:15", Describe(store.Load(Day)));
    }

    // AC-7, AC-8 (091)
    [Fact]
    public void Days_ListsOnlyExactDayFileNames_Sorted()
    {
        using TempFolder temp = new TempFolder();
        foreach (string name in new[]
        {
            "2026-11-02.json", "2026-10-30.json", "2026-13-01.json", "2026-02-30.json", "settings.json",
            "projects.json", "x2026-11-01.json", "2026-11-01.json.bak", "2026-1-01.json",
            "2026-11-01.json ", ".2026-11-01.json.abc.tmp",
        })
        {
            File.WriteAllText(Path.Combine(temp.Path, name), "{}");
        }

        Directory.CreateDirectory(Path.Combine(temp.Path, "2026-10-01.json"));

        Assert.Equal(
            [new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 30), new DateOnly(2026, 11, 2)],
            new DayStore(temp.Path).Days());
    }

    // AC-8 (091)
    [Fact]
    public void Days_MissingFolder_IsEmpty_AndCreatesNothing()
    {
        using TempFolder temp = new TempFolder(create: false);

        Assert.Empty(new DayStore(temp.Path).Days());
        Assert.False(Directory.Exists(temp.Path));
    }

    // AC-8 (091)
    [Fact]
    public void Days_InvalidFolder_IsEmpty()
    {
        Assert.Empty(new DayStore("relative/folder").Days());
    }

    // AC-7 (091)
    [Theory]
    [InlineData("2026-11-01.json", true)]
    [InlineData("2028-02-29.json", true)]
    [InlineData("2026-02-29.json", false)]
    [InlineData("2026-13-01.json", false)]
    [InlineData("x2026-11-01.json", false)]
    [InlineData("2026-11-01.json\n", false)]
    [InlineData("２026-11-01.json", false)]
    [InlineData("settings.json", false)]
    public void TryParseName_MatchesExactly(string name, bool expected)
    {
        Assert.Equal(expected, DayStore.TryParseName(name, out _));
    }

    private const string OneArrival = "{\"entries\":[{\"kind\":\"arrival\",\"time\":\"08:00\"}]}";
    private const string OtherArrival = "{\"entries\":[{\"kind\":\"arrival\",\"time\":\"09:30\"}]}";

    private static DayRecord Arrival(int hour) => DayRecord.Empty.Add(new DayEntry(EntryKind.Arrival, new TimeOnly(hour, 0)));

    private static string[] TempFiles(string folder) =>
        Directory.GetFiles(folder).Where(f => f.EndsWith(".tmp", StringComparison.Ordinal)).ToArray();

    // AC-7 (117)
    [Fact]
    public void LoadWithStamp_MissingFile_GivesTheMissingStamp_AndCreatesNothing()
    {
        using TempFolder temp = new TempFolder(create: false);

        (DayRecord record, DayStamp stamp) = new DayStore(temp.Path).LoadWithStamp(Day);

        Assert.Empty(record.Entries);
        Assert.Same(DayStamp.Missing, stamp);
        Assert.True(stamp.IsMissing);
        Assert.False(Directory.Exists(temp.Path));
    }

    // AC-7 (117)
    [Fact]
    public void LoadWithStamp_File_GivesTheSha256OfItsBytes()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OneArrival);

        (DayRecord record, DayStamp stamp) = store.LoadWithStamp(Day);

        Assert.Single(record.Entries);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(store.PathFor(Day)))), stamp.Hash);
        Assert.Equal(stamp, store.LoadWithStamp(Day).Stamp);
        Assert.NotEqual(DayStamp.Missing, stamp);
    }

    // AC-7 (117)
    [Fact]
    public void SaveWithStamp_UnchangedFile_Writes()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OneArrival);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);

        store.Save(Day, Arrival(10), stamp);

        Assert.Equal(new TimeOnly(10, 0), Assert.Single(store.Load(Day).Entries).Time);
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117): the missing stamp writes when there is still no file, even into a missing folder.
    [Fact]
    public void SaveWithStamp_StillMissing_Writes()
    {
        using TempFolder temp = new TempFolder(create: false);
        DayStore store = new DayStore(temp.Path);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);

        store.Save(Day, Arrival(10), stamp);

        Assert.Single(store.Load(Day).Entries);
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117)
    [Fact]
    public void SaveWithStamp_FileChangedAfterLoad_Throws_AndKeepsItsBytes()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OneArrival);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);
        File.WriteAllText(store.PathFor(Day), OtherArrival);
        byte[] changed = File.ReadAllBytes(store.PathFor(Day));

        DayFileChangedException ex = Assert.Throws<DayFileChangedException>(() => store.Save(Day, Arrival(10), stamp));

        Assert.Equal(Day, ex.Day);
        Assert.IsAssignableFrom<IOException>(ex);
        Assert.Equal(changed, File.ReadAllBytes(store.PathFor(Day)));
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117)
    [Fact]
    public void SaveWithStamp_FileCreatedAfterLoad_Throws_AndKeepsItsBytes()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);
        File.WriteAllText(store.PathFor(Day), OtherArrival);

        Assert.Throws<DayFileChangedException>(() => store.Save(Day, Arrival(10), stamp));

        Assert.Equal(OtherArrival, File.ReadAllText(store.PathFor(Day)));
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117)
    [Fact]
    public void SaveWithStamp_FileDeletedAfterLoad_Throws_AndCreatesNoFile()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OneArrival);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);
        File.Delete(store.PathFor(Day));

        Assert.Throws<DayFileChangedException>(() => store.Save(Day, Arrival(10), stamp));

        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    // AC-7 (117): a file that turned unreadable (here a directory) matches no stamp.
    [Fact]
    public void SaveWithStamp_TargetNoLongerReadable_Throws()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);
        Directory.CreateDirectory(store.PathFor(Day));

        Assert.Throws<DayFileChangedException>(() => store.Save(Day, Arrival(10), stamp));

        Assert.True(Directory.Exists(store.PathFor(Day)));
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117): the check runs after the temp file is written, right before the move.
    [Fact]
    public void SaveWithStamp_ChangeJustBeforeTheMove_Throws_AndKeepsItsBytes()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OneArrival);
        (_, DayStamp stamp) = store.LoadWithStamp(Day);
        store.BeforeStampCheck = day =>
        {
            Assert.Single(TempFiles(temp.Path));
            File.WriteAllText(store.PathFor(day), OtherArrival);
        };

        Assert.Throws<DayFileChangedException>(() => store.Save(Day, Arrival(10), stamp));

        Assert.Equal(OtherArrival, File.ReadAllText(store.PathFor(Day)));
        Assert.Empty(TempFiles(temp.Path));
    }

    // AC-7 (117): the plain Save never checks.
    [Fact]
    public void Save_WithoutStamp_StillWritesOverAChange()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        File.WriteAllText(store.PathFor(Day), OtherArrival);
        store.BeforeStampCheck = _ => throw new InvalidOperationException("not called");

        store.Save(Day, Arrival(10));

        Assert.Equal(new TimeOnly(10, 0), Assert.Single(store.Load(Day).Entries).Time);
    }

    // True if the folder's file system ignores case: probe.json is found as PROBE.JSON.
    private static bool IgnoresCase(string folder)
    {
        string probe = Path.Combine(folder, "probe.json");
        File.WriteAllText(probe, "{}");
        bool ignores = File.Exists(Path.Combine(folder, "PROBE.JSON"));
        File.Delete(probe);
        return ignores;
    }

    // AC-3 (314) on a case-insensitive folder, AC-4 (314) on a case-sensitive one.
    [Fact]
    public void Days_UpperAndMixedCaseExtension_ListedOnlyWhereTheFileSystemIgnoresCase()
    {
        using TempFolder temp = new TempFolder();
        bool ignoresCase = IgnoresCase(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "2026-11-01.JSON"), "{}");
        File.WriteAllText(Path.Combine(temp.Path, "2026-11-02.Json"), "{}");
        File.WriteAllText(Path.Combine(temp.Path, "2026-11-03.json"), "{}");

        IReadOnlyList<DateOnly> days = new DayStore(temp.Path).Days();

        if (ignoresCase)
        {
            Assert.Equal([new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 3)], days);
        }
        else
        {
            Assert.Equal([new DateOnly(2026, 11, 3)], days);
        }
    }

    // AC-4 (314): with both spellings of one day (only possible where case matters), the day is listed once.
    [Fact]
    public void Days_BothLowerAndUpperCaseNames_ListTheDayOnce()
    {
        using TempFolder temp = new TempFolder();
        File.WriteAllText(Path.Combine(temp.Path, "2026-11-01.json"), "{}");
        File.WriteAllText(Path.Combine(temp.Path, "2026-11-01.JSON"), "{}");
        File.WriteAllText(Path.Combine(temp.Path, "2026-10-31.JSON"), "{}");

        IReadOnlyList<DateOnly> days = new DayStore(temp.Path).Days();

        if (Directory.GetFiles(temp.Path).Length == 3)
        {
            // Case-sensitive: 10-31 has no lower-case file, so it is not listed.
            Assert.Equal([new DateOnly(2026, 11, 1)], days);
        }
        else
        {
            Assert.Equal([new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 1)], days);
        }
    }

    // AC-5 (314): non-ASCII look-alikes, a trailing line break and a longer extension are still ignored.
    [Theory]
    [InlineData("2026-11-01.js\u00f3n")]
    [InlineData("2026-11-01.JSON\n")]
    [InlineData("2026-11-01.JSONX")]
    [InlineData("2026-11-01.\u0237son")]
    [InlineData("2026-11-01.j\u017fon")]
    [InlineData("2026-11-01.JSO\u0274")]
    [InlineData("2026-11-01.JSON ")]
    [InlineData("\u0662026-11-01.JSON")]
    public void Days_LookAlikeExtensions_AreIgnored(string name)
    {
        if (OperatingSystem.IsWindows() && (name.EndsWith('\n') || name.EndsWith(' ')))
        {
            return;
        }

        using TempFolder temp = new TempFolder();
        File.WriteAllText(Path.Combine(temp.Path, name), "{}");

        Assert.Empty(new DayStore(temp.Path).Days());
    }

    // AC-5 (314): the strict name check used by the old-data import does not change.
    [Theory]
    [InlineData("2026-11-01.JSON")]
    [InlineData("2026-11-01.Json")]
    public void TryParseName_UpperCaseExtension_StaysFalse(string name)
    {
        Assert.False(DayStore.TryParseName(name, out _));
    }

    // AC-8 (314): every Save bumps the day's save counter, and only that day's.
    [Fact]
    public void Save_BumpsTheDaysSaveCount()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        Assert.Equal(0, store.SaveCount(Day));

        store.Save(Day, Arrival(9));
        (DayRecord _, DayStamp stamp) = store.LoadWithStamp(Day);
        store.Save(Day, Arrival(10), stamp);

        Assert.Equal(2, store.SaveCount(Day));
        Assert.Equal(0, store.SaveCount(Day.AddDays(1)));
    }

    // AC-1, AC-2, AC-3 (496): an oversized day is refused with a clear message and the old file stays.
    [Fact]
    public void Save_OverTheCap_ThrowsAndLeavesOldFileUntouched()
    {
        using TempFolder temp = new TempFolder();
        DayStore store = new DayStore(temp.Path);
        store.Save(Day, Arrival(9));
        string before = File.ReadAllText(store.PathFor(Day));
        List<DayEntry> many = OversizedEntries();

        DayFileTooLargeException ex = Assert.Throws<DayFileTooLargeException>(() => store.Save(Day, new DayRecord(many)));

        Assert.Contains("too large", ex.Message);
        Assert.Contains("64 KiB", ex.Message);
        Assert.Equal(before, File.ReadAllText(store.PathFor(Day)));
        Assert.Single(Directory.GetFileSystemEntries(temp.Path));
        Assert.Equal(1, store.SaveCount(Day));
    }

    // AC-1 (496): an oversized day is refused on a missing folder without creating it.
    [Fact]
    public void Save_OverTheCap_CreatesNothing()
    {
        using TempFolder temp = new TempFolder(create: false);
        List<DayEntry> many = OversizedEntries();

        Assert.Throws<DayFileTooLargeException>(() => new DayStore(temp.Path).Save(Day, new DayRecord(many)));
        Assert.False(Directory.Exists(temp.Path));
    }

    private static List<DayEntry> OversizedEntries()
    {
        List<DayEntry> many = [];
        for (int i = 0; i < 4000; i++)
        {
            many.Add(Arrival(8, 0));
        }

        return many;
    }
}
