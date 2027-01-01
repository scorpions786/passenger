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
