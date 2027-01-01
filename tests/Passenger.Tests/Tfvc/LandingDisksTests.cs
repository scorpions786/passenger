using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>What becomes of a landing as the folders it lies in aren't where they were: a drive that is away or comes back by
/// another number, a folder renamed or copied. A drive is another by the number the journal has of it, as a test can't take
/// one out.</summary>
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

    /// <summary>By the landing's own files, wherever they lie, as not each folder is known for the one it was.</summary>
    [Fact]
    public Task A_drive_with_another_number_is_known_by_the_landings_own_files() => Cases.EachAsync<(string Named, string[] Files, bool IsNew, bool IsRenamed, Func<JournalHome, JournalHome> Now)>(
    [
        ("its one folder renamed", ["d/a"], false, true, home => home with { Device = home.Device + 1 }),
        ("one of two renamed", ["d/a", "e/b"], false, true, home => home with { Device = home.Device + 1 }),
        ("the same, and all it brought is in its place", ["d/a", "e/b"], true, true, home => home with { Device = home.Device + 1 }),
        ("each folder by another number too", ["d/a", "e/b"], false, false, home => home with { Device = home.Device + 1, File = ulong.MaxValue - home.File }),
        ("the same, and one renamed", ["d/a", "e/b"], false, true, home => home with { Device = home.Device + 1, File = ulong.MaxValue - home.File }),
    ], async one =>
    {
        await using LandingRig rig = new([.. one.Files.Select(file => Put(one.IsNew ? file + "0" : file, "1"))]);
        rig.Server.Commit("All", [.. one.Files.Select(file => Put(file, "2"))]);
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, one.IsNew ? LandingPhase.Deciding : LandingPhase.Placing);
        rig.Retell(stage => stage with { Homes = [.. stage.Homes.Select(one.Now)] });
        if (one.IsRenamed)
        {
            Move(rig.PathOf("$/Shop/d"), rig.PathOf("$/Shop/mine"));
        }
        await using (WorkspaceOperation operation = await (await rig.OpenAsync(server: server)).BeginAsync(Cancel))
        {
            Assert.Empty(operation.Unsettled);
        }
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        Assert.All(one.Files, file => Assert.Single(Directory.GetFiles(rig.Folder, Path.GetFileName(file), SearchOption.AllDirectories)));
    });

    /// <summary>The top of every disk has the same number, and a folder of the same name proves nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_disk_is_not_taken_for_the_one_that_is_away(bool isTop)
    {
        await using LandingRig rig = new(Put("other", "1"));
        string home = isTop ? Path.GetPathRoot(rig.Folder)! : rig.Folder;
        FileNumber number = FileIdentity.At(home)!.Value;
        StageLine stage = new("batch", [rig.Folder], [new JournalHome(home, number.Volume + 1, isTop ? number.Number : number.Number + 1)], [new JournalPath(Path.Combine(home, "new"), 0, 0) { After = new JournalAfter(null, ReadOnly: false) }], []);
        Assert.Null(new DiskGround(stage, new KeptFiles(rig.Folder + "-kept")).Own(0, LandingName.Staged));
    }

    /// <summary>Another of the workspace's folders is where it was, so the disk is there: of the one that isn't, or that was
    /// made anew with nothing in it, it says nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_that_is_gone_is_away_though_its_disk_is_there(bool isThere)
    {
        await using LandingRig rig = new(Put("there/a", "1"));
        string there = rig.PathOf("$/Shop/there"), gone = rig.PathOf("$/Shop/gone");
        if (isThere)
        {
            Directory.CreateDirectory(gone);
        }
        FileNumber number = FileIdentity.At(there)!.Value;
        StageLine stage = new("batch", [there, gone], [new JournalHome(there, number.Volume, number.Number), new JournalHome(gone, number.Volume, ulong.MaxValue)],
            [new JournalPath(Path.Combine(there, "new"), 0, 0) { After = new JournalAfter(null, ReadOnly: false) }, new JournalPath(Path.Combine(gone, "new"), 1, 1) { After = new JournalAfter(null, ReadOnly: false) }], []);
        DiskGround ground = new(stage, new KeptFiles(rig.Folder + "-kept"));
        Assert.NotNull(ground.Own(0, LandingName.Staged));
        Assert.Null(ground.Own(1, LandingName.Staged));
    }

    /// <summary>The disk above has the number the landing knew: the folder was renamed for a while, or what is mounted there
    /// isn't. What the person wrote lies aside there, which nobody else would find.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_workspaces_folder_that_is_gone_is_not_taken_for_one_whose_files_are(bool isThere)
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", Put("a", "a2"));
        string a = rig.PathOf("$/Shop/a");
        LandingRig.Write(a, "mine");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        await EndsAsync(new LandingGet(server, rig.Name, rig.Folder) { As = landing => landing with { Stands = Mine, StandsIsServers = false } }, operations, LandingPhase.Placing);
        Assert.False(File.Exists(a), "The person's text was to lie aside by now");
        string away = rig.Folder + "-away";
        Move(rig.Folder, away);
        if (isThere)
        {
            Directory.CreateDirectory(rig.Folder);
        }
        operations = await rig.OpenAsync(server: server);
        await using (WorkspaceOperation operation = await operations.BeginAsync(Cancel))
        {
            Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(Assert.Single(operation.Unsettled).Why).Kind);
        }
        if (isThere)
        {
            Directory.Delete(rig.Folder);
        }
        Move(away, rig.Folder);
        await rig.SettleAsync(operations);
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        Assert.Contains("mine", (string[])[File.ReadAllText(a), .. rig.Kept]);
    }

    /// <summary>The phase a process ended at, and whether the folder was deleted or went out of the workspace since.</summary>
    public static MatrixTheoryData<string, bool> Carried => new([nameof(LandingPhase.Clearing), nameof(LandingPhase.Placing), nameof(LandingPhase.Flushing), nameof(LandingPhase.Cleaning), nameof(LandingPhase.Deleting)], [false, true]);

    /// <summary>What the person wrote goes along with its file's rename, a copy of it still set aside in the folder it came
    /// from, which looks as if nothing of theirs were in it.</summary>
    [Theory]
    [MemberData(nameof(Carried))]
    public async Task What_was_changed_is_not_lost_with_the_folder_it_was_set_aside_in(string phase, bool isMoved)
    {
        await using LandingRig rig = new(Put("d/x", "x1"), Put("d/y", "y1"), Put("b", "b1"));
        rig.Server.Commit("Moved", StandInChange.Rename("$/Shop/d/x", "$/Shop/e"));
        LandingRig.Write(rig.PathOf("$/Shop/d/x"), "mine");
        TfvcServer server = await rig.ConnectAsync();
        await EndsAsync(new LandingGet(server, rig.Name, rig.Folder) { As = Along }, await rig.OpenAsync(server: server), Enum.Parse<LandingPhase>(phase));
        string d = rig.PathOf("$/Shop/d"), away = rig.Folder + "-away";
        Move(d, away);
        if (!isMoved)
        {
            TestFolders.Delete(away);
        }
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        Assert.Contains("mine", Texts(rig));
        rig.CheckSettled();
    }

    /// <summary>The folder with what was set aside goes to another of the workspace's folders, or elsewhere in the same.</summary>
    [Theory]
    [InlineData("other/d")]
    [InlineData("its/e")]
    public async Task What_was_set_aside_is_found_in_whichever_of_the_workspaces_folders_it_went_to(string to)
    {
        await using LandingRig rig = new(Put("its/d/x", "x1"), Put("its/d/y", "y1"), Put("other/b", "b1"));
        rig.Server.Commit("Moved", StandInChange.Rename("$/Shop/its/d/x", "$/Shop/its/x"));
        LandingRig.Write(rig.PathOf("$/Shop/its/d/x"), "mine");
        (string Item, string Local)[] folders = [("$/Shop/its", rig.PathOf("$/Shop/its")), ("$/Shop/other", rig.PathOf("$/Shop/other"))];
        rig.Workspace.Folders = [.. folders.Select(one => new StandInFolder(one.Item, StandInTfvc.Wire(one.Local)))];
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = new(server, rig.Name, rig.Folder) { As = Along, Mapped = new Mappings([.. folders.Select(one => new WorkingFolder(one.Item, one.Local, WorkingFolderType.Map, RecursionType.Full))]) };
        await EndsAsync(get, await rig.OpenAsync(server: server), LandingPhase.Placing);
        Move(rig.PathOf("$/Shop/its/d"), rig.PathOf("$/Shop/" + to));
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        Assert.Contains("mine", Texts(rig));
    }

    /// <summary>A file the person changed goes along, by their word.</summary>
    private static Landing Along(Landing landing) => landing.From is { } from && Path.GetFileName(from.Local) == "x"
        ? landing with { Stands = Mine, StandsIsServers = false, Carries = true, Brings = Mine } : landing;

    private static Md5 Mine { get; } = LandingRig.HashOf("mine");

    private static async Task EndsAsync(LandingGet get, WorkspaceOperations operations, LandingPhase phase)
    {
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) => run.Phase == phase ? throw new LandingStopsTests.Stopped() : act());
        await Assert.ThrowsAsync<LandingStopsTests.Stopped>(() => get.GetAsync(operations));
    }

    private static IEnumerable<string> Texts(LandingRig rig) => Directory.GetFiles(rig.Folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Concat(rig.Kept);

    /// <summary>Each start looks back at it, for what a power cut took back: once it is found away, that holds for the whole of
    /// it, however many folders its files lay in.</summary>
    [Fact]
    public async Task What_was_landed_on_a_drive_since_gone_costs_each_start_no_more_the_more_there_is()
    {
        await using LandingRig rig = new();
        string away = rig.Folder + "-away";
        FileNumber home = FileIdentity.At(rig.Folder)!.Value;
        long Cost(int folders)
        {
            string[] homes = [.. Enumerable.Range(0, folders).Select(at => Path.Combine(away, Guid.NewGuid().ToString("N")))];
            StageLine stage = new("batch", [away], [.. homes.Select((at, number) => new JournalHome(at, home.Volume + 1, (ulong)number + 1))],
                [.. homes.Select((at, path) => new JournalPath(Path.Combine(at, "file"), path, path) { After = new JournalAfter(null, ReadOnly: false) })], []);
            DiskGround ground = new(stage, new KeptFiles(rig.Folder + "-kept")) { IsDone = true };
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int path = 0; path < folders; path++)
            {
                Assert.Null(ground.IsLost(path));
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        _ = Cost(8);
        (long small, long large) = (Cost(50), Cost(200));
        Assert.True(large < small * 6, $"Looking back at files in 200 folders allocated {large:N0} bytes and at some in 50 {small:N0}");
    }

    /// <summary>What a power cut took back is looked for once a process, but not where it couldn't be.</summary>
    [Fact]
    public async Task What_was_undone_on_a_drive_that_is_away_is_looked_for_once_it_is_back()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", Put("a", "a2"));
        await rig.LandAsync();
        string a = rig.PathOf("$/Shop/a");
        JournalBatch done = rig.JournalOf().Batches.Last();
        int path = done.Paths.Index().Single(one => one.Item.At == a).Index;
        string Own(LandingName name) => Path.Join(rig.Folder, DiskGround.NameOf(done.Id, path, name));
        File.Move(a, Own(LandingName.Staged));
        File.WriteAllText(Own(LandingName.Aside), "a1");
        rig.Retell(OnAnotherDisk);
        string away = rig.Folder + "-away";
        Move(rig.Folder, away);
        WorkspaceOperations operations = await rig.OpenAsync();
        await rig.SettleAsync(operations);
        Move(away, rig.Folder);
        await rig.SettleAsync(operations);
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        Assert.True(File.Exists(a), "What the server has the workspace hold isn't there, and nobody looks for it");
        await rig.GetAsync(operations, await rig.ConnectAsync());
        Assert.Equal("a2", File.ReadAllText(a));
    }

    /// <summary>Of a landing long done or cut short, whose other folder isn't where it was.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_that_can_not_be_read_keeps_no_operation_from_beginning(bool isDone)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no mode that keeps a folder from being read");
            return;
        }
        await using LandingRig rig = new(Put("d/a", "a1"), Put("e/b", "b1"));
        rig.Server.Commit("All", Put("d/a", "a2"), Put("e/b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        await (isDone ? rig.LandAsync() : rig.StopAtAsync(server, LandingPhase.Placing));
        Move(rig.PathOf("$/Shop/d"), rig.PathOf("$/Shop/mine"));
        string e = rig.PathOf("$/Shop/e");
        UnixFileMode mode = File.GetUnixFileMode(e);
        File.SetUnixFileMode(e, UnixFileMode.None);
        try
        {
            Assert.SkipWhen(Record.Exception(() => Directory.GetFiles(e)) is null, "Root may read every folder");
            await (await (await rig.OpenAsync(server: server)).BeginAsync(Cancel)).DisposeAsync();
        }
        finally
        {
            File.SetUnixFileMode(e, mode);
        }
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        rig.CheckSettled();
        Assert.Empty(rig.Own);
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

    /// <summary>A drive pulled out once the server was told, as all is looked at again: its files aren't gone.</summary>
    [Fact]
    public async Task A_drive_that_goes_as_its_files_are_looked_at_again_leaves_the_landing_open()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) => run.Phase == LandingPhase.SeeingAgain ? ValueTask.FromResult(new LandingAnswer(LandingSaid.Away)) : act());
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(report.Ended).Kind);
        Assert.NotEmpty(rig.JournalOf().Open);
        operations.Through = hands => hands;
        await rig.SettleAsync(operations);
        Assert.Equal(["$/Shop", "$/Shop/a", "$/Shop/b"], rig.Workspace.Held.Select(held => held.ServerPath).Order(StringComparer.Ordinal));
        rig.CheckAt();
    }

    /// <summary>The second time is once the landing's own files were looked for already, as a folder had gone.</summary>
    /// <param name="isSame">Whether the same folder is renamed again, or another.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Folders_renamed_twice_under_a_landing_keep_none_of_its_files(bool isSame)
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
                    Move(rig.PathOf(step == first ? "$/Shop/d" : isSame ? "$/Shop/mine" : "$/Shop/e"), rig.PathOf(step == first ? "$/Shop/mine" : "$/Shop/too"));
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
                Assert.Equal(("d", "e"), (File.ReadAllText(rig.PathOf(isSame ? "$/Shop/too/own" : "$/Shop/mine/own")), File.ReadAllText(rig.PathOf(isSame ? "$/Shop/e/own" : "$/Shop/too/own"))));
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
}
