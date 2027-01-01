using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A name may be written in two ways that only some disks take for one, as é and e with its accent are on a Mac's:
/// a server has both, and a rename between them is none there. Another disk, as some Macs' sticks are, writes every name
/// its own way, or can't be landed on at all, and then is left as it is.</summary>
[AboutMacOS]
[Collection(Beside.Name)]
public sealed class LandingSpellingsTests
{
    private const string One = "caf\u00e9";
    private const string Two = "cafe\u0301";

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    /// <summary>The files there, as their folder spells them or all in one way, each with its text.</summary>
    private static string[] Shown(LandingRig rig, bool isSpelled) => [.. Directory.GetDirectories(rig.Folder).Where(one => !Path.GetFileName(one).StartsWith('.')).Append(rig.Folder)
        .SelectMany(Directory.GetFiles).Select(file => (Name: PathNames.Relative(file, rig.Folder)!, At: file)).Where(file => !file.Name.StartsWith('.'))
        .Select(file => $"{(isSpelled ? file.Name : file.Name.Normalize())} {File.ReadAllText(file.At)}").Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(null)]
    [InlineData("HFS+")]
    public async Task What_is_spelled_anew_keeps_its_file(string? system)
    {
        await using LandingRig rig = new();
        await using IAsyncDisposable? volume = system is null ? null : await TestVolumes.MountAsync(system, rig.Folder, rig.Journals + ".dmg");
        string probe = rig.PathOf($"$/Shop/{One}");
        LandingRig.Write(probe, "1");
        bool isSpelled = Directory.GetFiles(rig.Folder).Contains(probe);
        File.Delete(probe);
        int first = rig.Server.Commit("Added", Put($"{One}/x", "x1"), Put($"{One}/y", "y1"), Put($"{One}.txt", "t1"), Put("z", "z1"));
        int second = rig.Server.Commit("The file spelled anew", Rename($"{One}.txt", $"{Two}.txt"));
        int third = rig.Server.Commit("Changed in the folder", Put($"{One}/x", "x2"), Put($"{Two}.txt", "t2"));
        int fourth = rig.Server.Commit("The folder spelled anew", Rename(One, Two));
        int fifth = rig.Server.Commit("Changed again", Put($"{Two}/y", "y2"));
        int sixth = rig.Server.Commit("Spelled as at first", Rename($"{Two}.txt", $"{One}.txt"));
        int seventh = rig.Server.Commit("Gone", StandInChange.Delete($"$/Shop/{Two}/x"), StandInChange.Delete($"$/Shop/{One}.txt"));
        (int Version, string[] Files)[] versions =
        [
            (first, [$"{One}.txt t1", $"{One}/x x1", $"{One}/y y1", "z z1"]),
            (second, [$"{Two}.txt t1", $"{One}/x x1", $"{One}/y y1", "z z1"]),
            (third, [$"{Two}.txt t2", $"{One}/x x2", $"{One}/y y1", "z z1"]),
            (fourth, [$"{Two}.txt t2", $"{Two}/x x2", $"{Two}/y y1", "z z1"]),
            (fifth, [$"{Two}.txt t2", $"{Two}/x x2", $"{Two}/y y2", "z z1"]),
            (sixth, [$"{One}.txt t2", $"{Two}/x x2", $"{Two}/y y2", "z z1"]),
            (seventh, [$"{Two}/y y2", "z z1"]),
        ];
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        // One after the other, then from the last to the first and back to the middle: several changes come at once.
        foreach (int at in (int[])[0, 1, 2, 3, 4, 5, 6, 5, 2, 4, 1, 3, 0, 3, 0])
        {
            (int version, string[] files) = versions[at];
            LandingReport report = await rig.GetAsync(operations, server, version);
            Assert.Null(report.Ended);
            Assert.True(report.Left.Count == 0, $"To {version}, these were left: {string.Join(", ", report.Left.Select(left => $"{left.Landing.To?.Item} {left.Why}"))}");
            Assert.Equal(files.Select(file => isSpelled ? file : file.Normalize()).Order(StringComparer.Ordinal), Shown(rig, isSpelled));
            StandInHeld[] held = [.. rig.Workspace.Held];
            rig.Workspace.Get(version);
            Assert.Equal(rig.Workspace.Held, held);
            rig.CheckSettled();
        }
        Assert.Empty(rig.Own);
    }

    /// <summary>A person's own text under the one name is theirs, by whichever it is asked for.</summary>
    [Fact]
    public async Task What_is_spelled_anew_and_was_changed_or_checked_out_stays()
    {
        await using LandingRig rig = new(Put($"{One}.txt", "t1"), Put($"{One}/x", "x1"));
        rig.Server.Commit("Spelled anew", Rename($"{One}.txt", $"{Two}.txt"), Rename(One, Two));
        string text = rig.PathOf($"$/Shop/{One}.txt");
        LandingRig.Write(text, "mine");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        string x = rig.PathOf($"$/Shop/{One}/x");
        StandInHeld had = rig.Workspace.Held.Single(one => one.ServerPath == $"$/Shop/{One}/x");
        EditedPath[] edits = [new(x, had.ServerPath, had.ItemId, had.Version, LandingRig.HashOf("x1"))];
        await operations.EditAsync(edits, TestContext.Current.CancellationToken);
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        Assert.Equal([(text, LeftWhy.EditedHere), (x, LeftWhy.CheckedOut)], report.Left.Where(left => left.Landing.Type == ItemType.File).Select(left => (left.Landing.From!.Local, left.Why)).OrderByDescending(left => left.Local.Length));
        Assert.Equal(("mine", "x1"), (File.ReadAllText(text), File.ReadAllText(x)));
    }

    /// <summary>A checkout names the file as the window that shows it does, which may be as it was spelled before.</summary>
    /// <param name="isOver">Whether the landing that spelled it anew is over, or about to begin.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_spelled_anew_is_checked_out_by_either_name(bool isOver)
    {
        await using LandingRig rig = new(Put(One, "1"));
        int next = rig.Server.Commit("Spelled anew", Put(One, "2"), Rename(One, Two));
        string was = rig.PathOf("$/Shop/" + One);
        StandInHeld had = rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/" + One);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        IReadOnlyList<EditedPath> edits = [];
        async Task Edits() => edits = await operations.EditAsync([new(was, had.ServerPath, had.ItemId, had.Version, LandingRig.HashOf("1"))], TestContext.Current.CancellationToken);
        if (!isOver)
        {
            operations.Through = LandingCheckoutsTests.At(LandingPhase.Staging, Edits);
        }
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        if (!isOver)
        {
            Assert.Equal(LeftWhy.CheckedOut, Assert.Single(report.Left).Why);
            Assert.Equal((had.Version, "1"), (Assert.Single(edits).Version, File.ReadAllText(was)));
            return;
        }
        Assert.Empty(report.Left);
        // Where the disk takes both for one it is the file landed, and else one that is gone.
        bool isOne = File.Exists(was);
        await Edits();
        Assert.Equal(isOne ? [next] : [], edits.Select(edit => edit.Version));
        // It is the person's in every landing after, until it is free again by either name.
        rig.Server.Commit("Changed", Put(Two, "3"));
        report = await rig.GetAsync(operations, server);
        Assert.Equal(isOne ? [LeftWhy.CheckedOut] : [], report.Left.Select(left => left.Why));
        string now = rig.PathOf("$/Shop/" + Two);
        Assert.Equal(isOne ? "2" : "3", File.ReadAllText(now));
        await operations.FreeAsync([now]);
        Assert.Empty((await rig.GetAsync(operations, server)).Left);
        Assert.Equal("3", File.ReadAllText(now));
    }

    /// <summary>A file with unsaved changes is left, by whichever name its editor has it.</summary>
    [Fact]
    public async Task A_file_in_an_editor_by_its_old_name_is_left()
    {
        await using LandingRig rig = new(Put(One, "1"), Put("b", "1"));
        rig.Server.Commit("Spelled anew", Put(One, "2"), Rename(One, Two), Put("b", "2"));
        string was = rig.PathOf("$/Shop/" + One);
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(new LandingSeams { InHand = _ => ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>([was])) }, server), server);
        Assert.Equal((null, LeftWhy.InHand), (report.Ended, Assert.Single(report.Left).Why));
        Assert.Equal(("1", "2"), (File.ReadAllText(was), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        await rig.LandAsync();
    }

    /// <summary>Files that go to each other's places while their folder is spelled anew stand in nobody's way.</summary>
    [Fact]
    public async Task Files_change_places_in_a_folder_that_is_spelled_anew()
    {
        await using LandingRig rig = new(Put($"{One}/a", "1"), Put($"{One}/b", "2"), Put($"{One}/c", "3"));
        rig.Server.Commit("Aside", Rename($"{One}/a", $"{One}/t"));
        rig.Server.Commit("The one", Rename($"{One}/b", $"{One}/a"));
        rig.Server.Commit("The other", Rename($"{One}/t", $"{One}/b"));
        rig.Server.Commit("The folder", Rename(One, Two));
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal(["2", "1", "3"], ((string[])["a", "b", "c"]).Select(file => File.ReadAllText(rig.PathOf($"$/Shop/{Two}/{file}"))));
        rig.CheckSettled();
    }

    /// <summary>A folder that goes, but for the person's own text in it, is still one the server has to know of.</summary>
    [Fact]
    public async Task A_folder_that_keeps_a_file_by_its_old_name_is_told_of()
    {
        await using LandingRig rig = new(Put($"{One}/x", "x1"), Put($"{One}/y", "y1"));
        LandingRig.Write(rig.PathOf($"$/Shop/{One}/x"), "mine");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        rig.Server.Commit("Spelled anew", Rename(One, Two));
        Assert.Contains(LeftWhy.EditedHere, (await rig.GetAsync(operations, server)).Left.Select(left => left.Why));
        rig.Server.Commit("Gone", StandInChange.Delete("$/Shop/" + Two));
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        Assert.Equal("mine", File.ReadAllText(rig.PathOf($"$/Shop/{One}/x")));
        // By the one name or the other, whichever the folder has.
        Assert.Contains(rig.Workspace.Held, held => held.ServerPath.Count('/') == 2 && File.Exists(Path.Join(rig.PathOf(held.ServerPath), "x")));
        rig.CheckSettled();
    }

    /// <summary>A folder that only gets other letters, in one the person deleted, is made as any other, and holds nothing else up.</summary>
    [Theory]
    [InlineData(One, Two)]
    [InlineData("sub", "Sub")]
    public async Task A_folder_spelled_anew_in_one_that_is_gone_is_made(string was, string now)
    {
        await using LandingRig rig = new(Put("a", "a1"), StandInChange.Folder($"$/Shop/Lib/{was}"));
        rig.Server.Commit("Spelled anew", Rename($"Lib/{was}", $"Lib/{now}"), Put("a", "a2"));
        Directory.Delete(rig.PathOf("$/Shop/Lib"), recursive: true);
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal([rig.PathOf($"$/Shop/Lib/{now}")], Directory.GetDirectories(rig.PathOf("$/Shop/Lib")));
        rig.CheckSettled();
    }

    /// <summary>A server may have two files by names that are one to the disk: the one that is there is kept up, and the other
    /// left, not both, and not told of though it holds the same.</summary>
    /// <param name="isHad">Whether the workspace has the one before the other comes.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_items_with_names_that_are_one_only_one_is_there(bool isHad)
    {
        await using LandingRig rig = new(isHad ? [Put(One, "1")] : [Put("b", "1")]);
        rig.Server.Commit("Another", isHad ? [Put(Two, "other")] : [Put(One, "1"), Put(Two, "1")]);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        LandingReport first = await rig.GetAsync(operations, server);
        bool isOne = Directory.GetFiles(rig.Folder).Count(file => Path.GetFileName(file).StartsWith("caf", StringComparison.Ordinal)) == 1;
        Assert.Equal((null, isOne ? 1 : 0), (first.Ended, first.Left.Count));
        string[] here = [.. rig.Workspace.Held.Select(held => held.ServerPath).Where(path => path is "$/Shop/" + One or "$/Shop/" + Two)];
        Assert.Equal(isOne ? 1 : 2, here.Length);
        foreach (string text in (string[])["1", "2", "3"])
        {
            rig.Server.Commit("Both", Put(One, One + text), Put(Two, Two + text));
            LandingReport report = await rig.GetAsync(operations, server);
            Assert.Null(report.Ended);
            Assert.Equal(isOne ? [LeftWhy.InTheWay] : [], report.Left.Select(left => left.Why));
            Assert.DoesNotContain(report.Left, left => here.Contains(left.Landing.To!.Item));
            Assert.All(here, item => Assert.Equal(Path.GetFileName(item) + text, File.ReadAllText(rig.PathOf(item))));
        }
        rig.CheckSettled();
    }

    /// <summary>A server may have two folders by names that are one to the disk: they are one folder there, which has what
    /// either has, and goes with both.</summary>
    /// <param name="then">What becomes of both.</param>
    /// <param name="isOneHad">Whether the workspace has one before the other comes.</param>
    [Theory]
    [InlineData("deleted", false)]
    [InlineData("deleted", true)]
    [InlineData("renamed", false)]
    [InlineData("a file", false)]
    [InlineData("a file", true)]
    public async Task Two_folders_with_names_that_are_one_are_one_folder(string then, bool isOneHad)
    {
        await using LandingRig rig = new(isOneHad ? [Put($"Lib/{One}/a", "1")] : [Put("b", "1")]);
        rig.Server.Commit("Both", isOneHad ? [Put($"Lib/{Two}/c", "3")] : [Put($"Lib/{One}/a", "1"), Put($"Lib/{Two}/c", "3")]);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        async Task Lands(params (string Name, string? Text)[] files)
        {
            LandingReport report = await rig.GetAsync(operations, server);
            Assert.Null(report.Ended);
            Assert.True(report.Left.Count == 0, $"These were left: {string.Join(", ", report.Left.Select(left => $"{(left.Landing.To ?? left.Landing.From)!.Item} {left.Why}"))}");
            Assert.Equal(files, files.Select(file => (file.Name, File.Exists(rig.PathOf("$/Shop/" + file.Name)) ? File.ReadAllText(rig.PathOf("$/Shop/" + file.Name)) : null)));
            StandInHeld[] held = [.. rig.Workspace.Held];
            rig.Workspace.Get();
            Assert.Equal(rig.Workspace.Held, held);
            rig.CheckSettled();
        }
        await Lands(($"Lib/{One}/a", "1"), ($"Lib/{Two}/c", "3"));
        rig.Server.Commit("Changed", Put($"Lib/{One}/a", "2"), Put($"Lib/{Two}/d", "4"));
        await Lands(($"Lib/{One}/a", "2"), ($"Lib/{Two}/c", "3"), ($"Lib/{Two}/d", "4"));
        rig.Server.Commit("Then", then switch
        {
            "deleted" => [StandInChange.Delete("$/Shop/Lib")],
            "renamed" => [Rename("Lib", "Lob")],
            _ => [StandInChange.Delete($"$/Shop/Lib/{One}"), StandInChange.Delete($"$/Shop/Lib/{Two}"), Put($"Lib/{One}", "a file")],
        });
        await Lands(then switch
        {
            "deleted" => [($"Lib/{One}/a", null), ($"Lib/{Two}/c", null)],
            "renamed" => [($"Lob/{One}/a", "2"), ($"Lob/{Two}/c", "3"), ($"Lob/{Two}/d", "4"), ($"Lib/{One}/a", null)],
            _ => [($"Lib/{One}", "a file")],
        });
        Assert.Equal(then == "a file", Directory.Exists(rig.PathOf("$/Shop/Lib")));
    }

    /// <summary>A file that only gets another name for its place is kept up, whoever takes its old name at the server.</summary>
    [Fact]
    public async Task A_file_spelled_anew_is_kept_up_where_another_takes_its_old_name()
    {
        await using LandingRig rig = new(Put(One, "1"));
        rig.Server.Commit("Spelled anew", Rename(One, Two));
        rig.Server.Commit("Another by the old name", Put(One, "other"), Put(Two, "2"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        LandingReport report = await rig.GetAsync(operations, server);
        bool isOne = Directory.GetFiles(rig.Folder).Count(file => Path.GetFileName(file).StartsWith("caf", StringComparison.Ordinal)) == 1;
        Assert.Null(report.Ended);
        Assert.Equal(isOne ? [("$/Shop/" + One, LeftWhy.InTheWay)] : [], report.Left.Select(left => (left.Landing.To!.Item, left.Why)));
        Assert.Equal("2", File.ReadAllText(rig.PathOf("$/Shop/" + Two)));
        rig.CheckSettled();
    }

    /// <summary>Two items may both be told to be at what is one place on the disk, as one came where the person had deleted
    /// the other. The one that is there is kept up, and the other is told of as soon as it goes.</summary>
    /// <param name="isFirst">Whether the first is there again after the second was.</param>
    /// <param name="doBothGo">Whether the server deletes both at the end, and not only the one that isn't there.</param>
    [Theory]
    [InlineData(One, Two, false, false)]
    [InlineData(Two, One, false, false)]
    [InlineData(One, Two, true, false)]
    [InlineData(Two, One, true, false)]
    [InlineData(One, Two, false, true)]
    [InlineData(One, Two, true, true)]
    public async Task Of_two_items_told_to_be_at_one_place_the_one_that_is_there_is_kept_up(string first, string second, bool isFirst, bool doBothGo)
    {
        await using LandingRig rig = new(Put(first, "1"), Put("b", "b1"));
        rig.Server.Commit("Another", Put(second, "other"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        string At(string name) => rig.PathOf("$/Shop/" + name);
        void Deletes(string name)
        {
            File.SetAttributes(At(name), FileAttributes.Normal);
            File.Delete(At(name));
        }
        async Task<IReadOnlyList<LandingLeft>> Gets(params StandInChange[] changes)
        {
            if (changes.Length > 0)
            {
                rig.Server.Commit("Next", changes);
            }
            LandingReport report = await rig.GetAsync(operations, server);
            Assert.Null(report.Ended);
            Assert.All(report.Left, left => Assert.Equal(LeftWhy.InTheWay, left.Why));
            return report.Left;
        }
        bool isOne = (await Gets()).Count == 1;
        Deletes(first);
        Assert.Empty(await Gets());
        if (isFirst)
        {
            Deletes(second);
            Assert.Empty(await Gets(Put(first, "2")));
        }
        (string here, string gone) = isFirst ? (first, second) : (second, first);
        Assert.Equal(isOne ? ["$/Shop/" + gone] : [], (await Gets(Put(here, "here"), Put(gone, "gone"))).Select(left => left.Landing.To!.Item));
        Assert.Equal("here", File.ReadAllText(At(here)));
        if (doBothGo)
        {
            Assert.Empty(await Gets(StandInChange.Delete("$/Shop/" + here), StandInChange.Delete("$/Shop/" + gone)));
            Assert.Equal((false, false), (File.Exists(At(here)), File.Exists(At(gone))));
            rig.CheckSettled();
            return;
        }
        // With the file deleted neither is there, and either may come.
        Deletes(here);
        Assert.Equal(isOne ? 1 : 0, (await Gets(Put(here, here), Put(gone, gone))).Count);
        (here, gone) = File.ReadAllText(At(here)) == here ? (here, gone) : (gone, here);
        Assert.Empty(await Gets(StandInChange.Delete("$/Shop/" + gone), Put(here, "the last")));
        Assert.Equal("the last", File.ReadAllText(At(here)));
        Assert.DoesNotContain(rig.Workspace.Held, held => held.ServerPath == "$/Shop/" + gone);
        rig.CheckSettled();
    }

    /// <summary>A file the person gave a second name is two files to a landing, as any two that hold the same.</summary>
    /// <param name="isHad">Whether the second name is an item's too.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_names_of_one_file_are_not_one_name_spelled_twice(bool isHad)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Passenger makes no such names on Windows");
        await using LandingRig rig = new(Put("a", "1"), Put("b", "1"));
        rig.Server.Commit("Renamed", isHad ? [Rename("b", "c"), Rename("a", "b"), Put("c", "3")] : [Rename("a", "d"), Put("d", "2")]);
        string second = rig.PathOf("$/Shop/" + (isHad ? "b" : "d"));
        File.Delete(second);
        Assert.Equal(0, Libc.Link(rig.PathOf("$/Shop/a"), second));
        if (isHad)
        {
            await rig.LandAsync();
            return;
        }
        // What stands where the file is to go is the person's: it isn't the file's own name.
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Equal((null, LeftWhy.InTheWay), (report.Ended, Assert.Single(report.Left).Why));
        rig.CheckSettled();
    }

    /// <summary>Whatever such a disk lacks, nothing on it is lost, nor the server told of what isn't so.</summary>
    [Theory]
    [InlineData("MS-DOS FAT32")]
    [InlineData("ExFAT")]
    public async Task A_disk_that_can_not_put_a_file_back_is_landed_on_whole_or_not_at_all(string system)
    {
        await using LandingRig rig = new();
        await using IAsyncDisposable volume = await TestVolumes.MountAsync(system, rig.Folder, rig.Journals + ".dmg");
        int first = rig.Server.Commit("Added", Put("a", "a1"), Put("b", "b1"), Put("n/c", "c1"));
        rig.Server.Commit("Changed", Put("a", "a2"), StandInChange.Delete("$/Shop/b"), Rename("n/c", "n/d"));
        rig.Workspace.Get(first);
        foreach ((string name, string text) in ((string, string)[])[("a", "a1"), ("b", "b1"), ("n/c", "c1")])
        {
            Directory.CreateDirectory(Path.GetDirectoryName(rig.PathOf("$/Shop/" + name))!);
            await File.WriteAllTextAsync(rig.PathOf("$/Shop/" + name), text, TestContext.Current.CancellationToken);
        }
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Null(report.Ended);
        Assert.All(report.Left, left => Assert.Equal(LeftWhy.CannotHere, left.Why));
        Assert.Equal(report.Left.Count == 0 ? ["a a2", "n/d c1"] : ["a a1", "b b1", "n/c c1"], Shown(rig, isSpelled: false));
        Assert.Empty(rig.Own);
        rig.CheckSettled();
    }
}
