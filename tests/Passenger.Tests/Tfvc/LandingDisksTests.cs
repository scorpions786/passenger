using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>What becomes of a landing as the folders it lies in aren't where they were: a drive that is away or comes back by
/// another number, a folder renamed or copied, one of the workspace's that isn't mounted, and a file mapped by itself. A
/// drive is another by the number the journal has of it, as a test can't take one out.</summary>
[Collection(Beside.Name)]
public sealed class LandingDisksTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Delete(string path) => StandInChange.Delete("$/Shop/" + path);

    private static StageLine OnAnotherDisk(StageLine stage) => stage with { Homes = [.. stage.Homes.Select(home => home with { Device = home.Device + 1 })] };

    private static void Move(string from, string to) => Directory.Move(from, to);

    /// <summary>It keeps its files held, and everything else goes on.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Placing), true)]
    [InlineData(nameof(LandingPhase.Placing), false)]
    [InlineData(nameof(LandingPhase.Cleaning), true)]
    [InlineData(nameof(LandingPhase.Deleting), true)]
    [InlineData(nameof(LandingPhase.Closing), true)]
    public async Task What_lies_on_a_drive_that_is_away_waits_for_it_or_is_given_up(string phase, bool comesBack)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, Enum.Parse<LandingPhase>(phase));
        StandInHeld[] held = [.. rig.Workspace.Held];
        rig.Retell(OnAnotherDisk);
        string away = rig.Folder + "-away";
        Move(rig.Folder, away);

        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        await using (WorkspaceOperation operation = await operations.BeginAsync(Cancel))
        {
            Assert.Equal(["a", "b"], operation.Unsettled.Select(one => Path.GetFileName(one.Path.At)).Order(StringComparer.Ordinal));
            Assert.All(operation.Unsettled, one => Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(one.Why).Kind));
        }
        HeldPath kept = (await operations.HeldAsync())[0];
        Assert.Equal(phase == nameof(LandingPhase.Placing) ? HeldWhy.Landing : HeldWhy.Untold, kept.Why);
        Assert.Equal(held, rig.Workspace.Held);
        if (!comesBack)
        {
            await operations.ForgetAsync(kept.Operation!, Cancel);
            Assert.Empty(await operations.HeldAsync());
            rig.CheckSettled();
        }
        Move(away, rig.Folder);
        await rig.SettleAsync(operations);
        rig.CheckSettled();
        if (comesBack)
        {
            Assert.Empty(rig.Own);
            rig.CheckFiles();
            await rig.LandAsync();
        }
        else
        {
            Assert.NotEmpty(rig.Own);
        }
    }

    /// <summary>As some have at every start of the machine: the files are there, and one of the folders holds nothing of the
    /// landing's own.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Clearing))]
    [InlineData(nameof(LandingPhase.Placing))]
    [InlineData(nameof(LandingPhase.Cleaning))]
    public async Task A_drive_with_another_number_is_the_same_drive(string phase)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/b", "b1"), Put("d/c", "c1"));
        int next = rig.Server.Commit("All", Put("a", "a2"), Delete("d/b"));
        TfvcServer server = await rig.ConnectAsync();
        EditedPath a = new(rig.PathOf("$/Shop/a"), "$/Shop/a", rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/a").ItemId, next, null);
        await rig.StopAtAsync(server, Enum.Parse<LandingPhase>(phase));
        rig.Retell(OnAnotherDisk);
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        int version = Assert.Single(await operations.EditAsync([a], Cancel)).Version;
        Assert.Equal(version == next ? "a2" : "a1", File.ReadAllText(a.At));
        await operations.FreeAsync([a.At]);
        await using (WorkspaceOperation operation = await operations.BeginAsync(Cancel))
        {
            Assert.Empty(operation.Unsettled);
        }
        Assert.Empty(rig.Own);
        rig.CheckFiles();
        await rig.LandAsync();
    }

    /// <summary>Nothing on it is the landing's any more, and no file the landing knows by its number.</summary>
    [Fact]
    public async Task A_drive_with_another_number_is_the_same_drive_once_all_is_taken_away()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Delete("a"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Closing);
        rig.Retell(OnAnotherDisk);
        await using (WorkspaceOperation operation = await (await rig.OpenAsync(server: server)).BeginAsync(Cancel))
        {
            Assert.Empty(operation.Unsettled);
        }
        rig.CheckSettled();
    }

    /// <summary>A folder made where the drive is to be would hide it, or be hidden by it.</summary>
    [Fact]
    public async Task A_folder_is_not_made_on_a_drive_that_is_away()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", StandInChange.Folder("$/Shop/new"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Flushing);
        rig.Retell(OnAnotherDisk);
        string away = rig.Folder + "-away";
        Move(rig.Folder, away);
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        await using (WorkspaceOperation operation = await operations.BeginAsync(Cancel))
        {
            Assert.NotEmpty(operation.Unsettled);
        }
        Assert.False(Directory.Exists(rig.Folder), "A folder was made where the drive was");
        Move(away, rig.Folder);
        await rig.SettleAsync(operations);
        await rig.LandAsync();
    }

    /// <summary>A drive pulled out once all was placed: nothing can be said to be on it for good.</summary>
    [Fact]
    public async Task What_was_placed_on_a_drive_since_gone_is_not_told_to_be_kept()
    {
        await using LandingRig rig = new();
        FileNumber home = FileIdentity.At(rig.Folder)!.Value;
        string folder = Path.Combine(rig.Folder, "drive");
        DiskGround ground = new(new StageLine("batch", [folder], [new JournalHome(folder, home.Volume + 1, home.Number)], [new JournalPath(Path.Combine(folder, "new"), 0, 0) { Folder = true }], []), new KeptFiles(rig.Folder + "-kept"));
        Assert.Equal((LandingSaid.Away, LandingSaid.Away), (ground.Flush([false]).Said, ground.FlushHomes().Said));
        Assert.False(Directory.Exists(folder), "A folder was made where the drive was");
    }

    /// <summary>The second goes once the landing's own files were looked for already, as the first had gone.</summary>
    [Fact]
    public async Task Two_folders_renamed_under_a_landing_keep_none_of_its_files()
    {
        bool isOver = false;
        for (int first = 0; !isOver; first++)
        {
            await using LandingRig rig = new(Put("d/a", "a1"), Put("d/own", "d"), Put("e/b", "b1"), Put("e/own", "e"));
            rig.Server.Commit("All", Put("d/a", "a2"), Put("e/b", "b2"));
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            (int step, int second) = (0, first + 1 + first % 5);
            operations.Through = hands => new LandingStopsTests.Hands(hands, (_, _, act) =>
            {
                if (step == first || step == second)
                {
                    Move(rig.PathOf(step == first ? "$/Shop/d" : "$/Shop/e"), rig.PathOf(step == first ? "$/Shop/mine" : "$/Shop/too"));
                }
                step++;
                return act();
            });
            await rig.GetAsync(operations, server);
            isOver = step <= second;
            operations.Through = hands => hands;
            await rig.SettleAsync(operations);
            rig.CheckSettled();
            Assert.Empty(rig.Own);
            if (!isOver)
            {
                Assert.Equal(("d", "e"), (File.ReadAllText(rig.PathOf("$/Shop/mine/own")), File.ReadAllText(rig.PathOf("$/Shop/too/own"))));
            }
            foreach (string name in (string[])["a", "b"])
            {
                string file = Assert.Single(Directory.GetFiles(rig.Folder, name, SearchOption.AllDirectories));
                Assert.Contains(File.ReadAllText(file), (string[])[name + "1", name + "2"]);
            }
        }
    }

    /// <summary>The copy has the landing's own files too, by the same names.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Clearing))]
    [InlineData(nameof(LandingPhase.Placing))]
    [InlineData(nameof(LandingPhase.Cleaning))]
    public async Task A_folder_copied_and_renamed_under_a_landing_is_settled_where_it_went(string phase)
    {
        await using LandingRig rig = new(Put("d/a", "a1"), Put("d/b", "b1"));
        rig.Server.Commit("All", Put("d/a", "a2"), Put("d/b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, Enum.Parse<LandingPhase>(phase));
        string copy = rig.PathOf("$/Shop/copy");
        Directory.CreateDirectory(copy);
        foreach (string file in Directory.GetFiles(rig.PathOf("$/Shop/d")))
        {
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }
        Move(rig.PathOf("$/Shop/d"), rig.PathOf("$/Shop/mine"));
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        await rig.SettleAsync(operations);
        rig.CheckSettled();
        Assert.All(rig.Own, own => Assert.Equal(copy, Path.GetDirectoryName(own)));
        string[] left = [.. Directory.GetFiles(rig.Folder, "*", SearchOption.AllDirectories).Where(file => Path.GetDirectoryName(file) != copy).Select(file => Path.GetFileName(file) + " " + File.ReadAllText(file))];
        Assert.Equal(["a", "b"], left.Select(file => file[..1]).Order(StringComparer.Ordinal));
        Assert.All(left, file => Assert.Equal(file[0], file[2]));
    }

    /// <summary>A disk not mounted leaves an empty folder, or none: nothing is landed beneath it, nor is the server told. Once
    /// the person says that they emptied it, all is brought.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task A_folder_with_nothing_in_it_that_had_items_is_taken_for_away(bool isThere, bool isNewOnly, bool isEmptied)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/x", "x1"));
        rig.Server.Commit("All", isNewOnly ? [Put("n/new", "n1")] : [Put("a", "a2"), Put("n/new", "n1")]);
        StandInHeld[] held = [.. rig.Workspace.Held];
        string away = rig.Folder + "-away";
        Move(rig.Folder, away);
        if (isThere)
        {
            Directory.CreateDirectory(rig.Folder);
        }
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await new LandingGet(server, rig.Name, rig.Folder) { IsEmptied = isEmptied }.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        if (isEmptied)
        {
            Assert.Empty(report.Left);
            Assert.Equal(("a2", "n1"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/n/new"))));
            TestFolders.Delete(away);
            return;
        }
        Assert.Empty(report.Landed);
        Assert.All(report.Left, left => Assert.Equal(LeftWhy.Away, left.Why));
        Assert.Equal(held, rig.Workspace.Held);
        Assert.Equal(isThere, Directory.Exists(rig.Folder));
        if (isThere)
        {
            Directory.Delete(rig.Folder);
        }
        Move(away, rig.Folder);
        await rig.LandAsync();
    }

    /// <summary>A disk unmounted between the plan and the landing.</summary>
    [Fact]
    public async Task A_folder_gone_since_the_plan_is_not_made_again()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", Put("n/new", "n1"));
        TfvcServer server = await rig.ConnectAsync();
        string away = rig.Folder + "-away";
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server, planned: () => Move(rig.Folder, away));
        Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(report.Ended).Kind);
        Assert.False(Directory.Exists(rig.Folder), "A folder was made where a disk was to be");
        Move(away, rig.Folder);
        await rig.LandAsync();
    }

    /// <summary>A workspace's first files, in a folder that is empty or not there yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_workspace_that_has_nothing_yet_is_brought_into_its_folder(bool isThere)
    {
        await using LandingRig rig = new();
        rig.Server.Commit("All", Put("a", "a1"), Put("n/new", "n1"));
        if (!isThere)
        {
            Directory.Delete(rig.Folder);
        }
        await rig.LandAsync();
    }

    /// <summary>The folder it lies in isn't the workspace's: nothing is made there but the file.</summary>
    [Fact]
    public Task A_file_mapped_by_itself_is_brought_changed_and_taken_away() => Cases.EachAsync<(string Named, Action<string> Before)>(
    [
        ("as it was", _ => { }),
        ("deleted here", file =>
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }),
    ], async one =>
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int[] versions = [rig.Server.Latest, rig.Server.Commit("Changed", Put("a", "a2")), rig.Server.Commit("Gone", Delete("a")), rig.Server.Commit("Again", Put("a", "a4"))];
        string folder = Path.Combine(rig.Folder, "apart");
        string file = Path.Combine(folder, "a");
        Directory.CreateDirectory(folder);
        string own = Path.Combine(folder, "own");
        File.WriteAllText(own, "the person's");
        rig.Workspace.Folders = [new StandInFolder("$/Shop/a", StandInTfvc.Wire(file))];
        foreach (StandInHeld held in rig.Workspace.Held)
        {
            rig.Workspace.Get(held.ServerPath, versions[0]);
        }
        File.Copy(rig.PathOf("$/Shop/a"), file);
        one.Before(file);
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = new(server, rig.Name, rig.Folder) { Mapped = new Mappings([new WorkingFolder("$/Shop/a", file, WorkingFolderType.Map, RecursionType.Full)]) };
        foreach ((int version, string? text) in new[] { (versions[1], "a2"), (versions[2], null), (versions[3], "a4"), (versions[0], "a1") })
        {
            LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server), version);
            Assert.Null(report.Ended);
            Assert.Empty(report.Left);
            Assert.Equal(text, File.Exists(file) ? File.ReadAllText(file) : null);
            Assert.Equal(text is null ? [own] : [file, own], Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal));
            rig.CheckSettled();
        }
    });
}
