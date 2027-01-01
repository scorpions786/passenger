using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>What a landing takes the folders a workspace maps for: each may be a disk of its own, which isn't mounted, or a
/// folder the person emptied, one lies in another, and a file is mapped by itself. Nothing is landed where a disk is to be,
/// nor is the server told of it.</summary>
[Collection(Beside.Name)]
public sealed class LandingFoldersTests
{
    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Delete(string path) => StandInChange.Delete("$/Shop/" + path);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    private static void Move(string from, string to) => Directory.Move(from, to);

    /// <summary>What a disk had goes, as where it is unmounted, and an empty folder or none stands there: one that Finder
    /// showed, as it leaves a file of its own wherever it does.</summary>
    private static void Unmount(string folder, string away, bool isThere)
    {
        Move(folder, away);
        if (isThere)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Join(folder, ".DS_Store"), "Finder's");
        }
    }

    private static void Mount(string away, string folder, bool isThere)
    {
        Assert.Equal(isThere, Directory.Exists(folder));
        if (isThere)
        {
            // Fails where anything was landed in it.
            File.Delete(Path.Join(folder, ".DS_Store"));
            Directory.Delete(folder);
        }
        Move(away, folder);
    }

    /// <summary>A Get of a workspace that maps these, each with all that is in it, and cloaks those with no folder.</summary>
    private static LandingGet Mapped(LandingRig rig, TfvcServer server, params (string Item, string? Local)[] folders)
    {
        rig.Workspace.Folders = [.. folders.Select(one => new StandInFolder(one.Item, one.Local is { } local ? StandInTfvc.Wire(local) : null))];
        return new LandingGet(server, rig.Name, rig.Folder) { Mapped = new Mappings([.. folders.Select(one => new WorkingFolder(one.Item, one.Local, one.Local is null ? WorkingFolderType.Cloak : WorkingFolderType.Map, RecursionType.Full))]) };
    }

    /// <summary>Has the server take these for not here, as where only what is below them was brought.</summary>
    private static void Forget(LandingRig rig, params string[] items)
    {
        foreach (StandInHeldRow row in rig.Workspace.Rows.Values.Where(row => items.Contains(row.Path)).ToArray())
        {
            rig.Workspace.Rows.Remove(row.Item.Id);
        }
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
        LandingReport report = await new LandingGet(server, rig.Name, rig.Folder) { Emptied = isEmptied ? [rig.Folder] : [] }.GetAsync(await rig.OpenAsync(server: server));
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

    /// <summary>A disk unmounted between the plan and the landing: its folder isn't there, or is another one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_gone_since_the_plan_is_not_landed_in(bool isThere)
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", Put("n/new", "n1"));
        TfvcServer server = await rig.ConnectAsync();
        string away = rig.Folder + "-away";
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server, planned: () => Unmount(rig.Folder, away, isThere));
        Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(report.Ended).Kind);
        Mount(away, rig.Folder, isThere);
        await rig.LandAsync();
    }

    /// <summary>One of the workspace's folders lies in another, which has files of its own: it may be a disk all the same.</summary>
    /// <param name="isThere">Whether an empty folder is left of it.</param>
    /// <param name="isPlanned">Whether it goes only once all is planned.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_folder_mapped_in_another_is_taken_for_away_by_itself(bool isThere, bool isPlanned)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/x", "x1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("d/x", "x2"), Put("d/n/new", "n1"));
        TfvcServer server = await rig.ConnectAsync();
        string d = rig.PathOf("$/Shop/d");
        string away = rig.Folder + "-away";
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/d", d));
        StandInHeld[] Held() => [.. rig.Workspace.Held.Where(held => held.ServerPath.StartsWith("$/Shop/d", StringComparison.Ordinal))];
        StandInHeld[] held = Held();
        if (!isPlanned)
        {
            Unmount(d, away, isThere);
        }
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server), planned: isPlanned ? () => Unmount(d, away, isThere) : null);
        if (isPlanned)
        {
            Assert.Equal(TfvcJournalFailureKind.Away, Assert.IsType<TfvcJournalFailure>(report.Ended).Kind);
        }
        else
        {
            Assert.Null(report.Ended);
            Assert.Equal([d], get.Away);
            Assert.Equal(["d/n", "d/n/new", "d/x"], report.Left.Where(left => left.Why == LeftWhy.Away).Select(left => left.Landing.To!.Item["$/Shop/".Length..]).Order(StringComparer.Ordinal));
            Assert.Equal("a2", File.ReadAllText(rig.PathOf("$/Shop/a")));
        }
        Assert.Equal(held, Held());
        Mount(away, d, isThere);
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        rig.CheckAt();
    }

    /// <summary>All the workspace has lies in a folder it maps inside another, which has nothing of its own: that one isn't a
    /// disk that is away, though the items lie in it too.</summary>
    [Fact]
    public async Task A_folder_with_all_it_has_in_another_of_the_workspaces_is_there()
    {
        await using LandingRig rig = new(Put("d/x", "x1"));
        rig.Server.Commit("All", Put("d/x", "x2"), Put("new", "n1"));
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/d", rig.PathOf("$/Shop/d")));
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Empty(get.Away);
        Assert.Empty(report.Left);
        rig.CheckAt();
    }

    /// <summary>The disk the workspace is on isn't mounted, and where it was stands nothing but another of its folders, which
    /// may be a disk that is, or a folder that leads there.</summary>
    [Theory]
    [InlineData("d", true)]
    [InlineData("d", false)]
    [InlineData("d/n", true)]
    public async Task A_folder_that_holds_only_another_of_the_workspaces_is_taken_for_away(string inner, bool isThere)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/n/x", "x1"));
        rig.Server.Commit("All", Put("new", "n1"), Put("d/n/x", "x2"));
        TfvcServer server = await rig.ConnectAsync();
        (string at, string x, string a) = (rig.PathOf("$/Shop/" + inner), rig.PathOf("$/Shop/d/n/x"), rig.PathOf("$/Shop/a"));
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/" + inner, at));
        string away = rig.Folder + "-away";
        string its = Path.Join(away, PathNames.Relative(at, rig.Folder));
        Move(rig.Folder, away);
        Directory.CreateDirectory(Path.GetDirectoryName(at)!);
        if (isThere)
        {
            Move(its, at);
        }
        else
        {
            Directory.CreateDirectory(at);
        }
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Landed);
        Assert.Equal(isThere ? [rig.Folder] : [rig.Folder, at], get.Away.Order(StringComparer.Ordinal));
        // Nor in the other one, which goes once what it lies in is mounted over it.
        Assert.Equal(isThere, File.Exists(x));
        Assert.Contains("$/Shop/a", rig.Workspace.Held.Select(held => held.ServerPath));
        Assert.DoesNotContain("$/Shop/new", rig.Workspace.Held.Select(held => held.ServerPath));
        if (isThere)
        {
            Move(at, its);
        }
        for (string gone = isThere ? Path.GetDirectoryName(at)! : at; PathNames.IsUnder(gone, Path.GetDirectoryName(rig.Folder)!); gone = Path.GetDirectoryName(gone)!)
        {
            // Fails where anything was landed in it.
            Directory.Delete(gone);
            if (PathNames.Same(gone, rig.Folder))
            {
                break;
            }
        }
        Move(away, rig.Folder);
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal("a1", File.ReadAllText(a));
        rig.CheckAt();
    }

    /// <summary>All that the workspace has lies deep in it: one file was brought by itself, or what is between is cloaked.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_whose_items_lie_deep_in_it_is_taken_for_away(bool isCloaked)
    {
        await using LandingRig rig = new(Put("lib/win/x", "x1"));
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = isCloaked ? Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/lib", null), ("$/Shop/lib/win", rig.PathOf("$/Shop/lib/win"))) : Mapped(rig, server, ("$/Shop", rig.Folder));
        Forget(rig, isCloaked ? ["$/Shop/lib"] : ["$/Shop", "$/Shop/lib", "$/Shop/lib/win"]);
        rig.Server.Commit("All", Put("new", "n1"));
        string away = rig.Folder + "-away";
        Unmount(rig.Folder, away, isThere: true);
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Landed);
        Assert.Equal([rig.Folder], get.Away);
        Mount(away, rig.Folder, isThere: true);
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal(("n1", "x1"), (File.ReadAllText(rig.PathOf("$/Shop/new")), File.ReadAllText(rig.PathOf("$/Shop/lib/win/x"))));
    }

    /// <summary>It is to be where nothing can be made, as where a drive isn't there and its place is the system's own; here
    /// another program puts a file there once all is planned.</summary>
    [Fact]
    public async Task A_folder_that_can_not_be_made_holds_up_only_what_goes_there()
    {
        await using LandingRig rig = new(Put("m", "m1"), Put("z", "z1"));
        rig.Server.Commit("All", Put("m", "m2"), Put("assets/p", "p1"), Rename("z", "assets/z"));
        string blocked = rig.Folder + "-blocked";
        string assets = Path.Join(blocked, "assets");
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/assets", assets));
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server), planned: () => File.WriteAllText(blocked, "no folder"));
        Assert.Null(report.Ended);
        Assert.Equal([("$/Shop/assets", LeftWhy.Refused), ("$/Shop/assets/p", LeftWhy.Refused), ("$/Shop/assets/z", LeftWhy.Refused)], report.Left.Select(left => (left.Landing.To!.Item, left.Why)).Order());
        Assert.Equal(("m2", "z1"), (File.ReadAllText(rig.PathOf("$/Shop/m")), File.ReadAllText(rig.PathOf("$/Shop/z"))));
        rig.CheckSettled();
        File.Delete(blocked);
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal(("p1", "z1"), (File.ReadAllText(Path.Join(assets, "p")), File.ReadAllText(Path.Join(assets, "z"))));
        rig.CheckSettled();
        TestFolders.Delete(blocked);
    }

    /// <summary>A folder where a disk is mounted, or another folder, can't be removed while it is, nor a file in it be renamed
    /// out of it: the landing's own files lie in it, though it is to go.</summary>
    [Fact]
    public async Task What_goes_with_a_folder_mounted_in_the_workspace_stays_in_it_until_then()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("big/f", "f1"), Put("big/s/g", "g1"));
        rig.Server.Commit("Goes", Delete("big"));
        string big = rig.PathOf("$/Shop/big");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Mounts = folder => PathNames.Same(folder, big);
        Dictionary<string, string> homes = [];
        operations.Through = hands => new LandingStopsTests.Hands(hands, (_, _, act) =>
        {
            StageLine stage = ((LandingBatch)hands).Stage;
            foreach (JournalPath path in stage.Paths)
            {
                homes[PathNames.Slashed(PathNames.Relative(path.At, rig.Folder)!)] = PathNames.Relative(stage.Homes[path.Home].At, rig.Folder)!;
            }
            return act();
        });
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal([("big/f", "big"), ("big/s/g", "big")], homes.Where(one => one.Key is "big/f" or "big/s/g").Select(one => (one.Key, one.Value)).Order());
        rig.CheckAt();
    }

    /// <summary>What is between is cloaked, so that nobody says of that folder that it goes; but it lies in one that does.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_goes_with_a_cloaked_one_in_it(bool isFile)
    {
        await using LandingRig rig = new(Put("a/x/y/f", "f1"), Put("b", "b1"));
        string y = rig.PathOf("$/Shop/a/x/y");
        TfvcServer server = await rig.ConnectAsync();
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/a/x", null), ("$/Shop/a/x/y", y));
        Forget(rig, "$/Shop/a/x");
        rig.Server.Commit("Goes", Delete("a"));
        if (isFile)
        {
            rig.Server.Commit("Comes", Put("a", "a file"));
        }
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Empty(rig.Own);
        Assert.False(File.Exists(Path.Join(y, "f")), "A file the server took away is still there");
        Assert.Equal(isFile, File.Exists(rig.PathOf("$/Shop/a")));
        rig.CheckSettled();
    }

    /// <summary>The server has nothing there, so that it can't be a disk with files on it.</summary>
    [Fact]
    public async Task A_folder_mapped_in_another_that_had_nothing_is_made()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("All", Put("n/m/new", "n1"));
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/n/m", rig.PathOf("$/Shop/n/m"))).GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        rig.CheckAt();
    }

    /// <summary>The person emptied one, and is asked of each: what they say of it says nothing of the other.</summary>
    [Fact]
    public async Task Only_the_folders_the_person_emptied_are_believed_to_be()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/x", "x1"), Put("e/y", "y1"));
        rig.Server.Commit("All", Put("d/x", "x2"), Put("e/y", "y2"));
        TfvcServer server = await rig.ConnectAsync();
        (string d, string e) = (rig.PathOf("$/Shop/d"), rig.PathOf("$/Shop/e"));
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/d", d), ("$/Shop/e", e));
        string away = rig.Folder + "-away";
        Unmount(e, away, isThere: true);
        File.SetAttributes(Path.Combine(d, "x"), FileAttributes.Normal);
        File.Delete(Path.Combine(d, "x"));
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Empty(report.Landed);
        Assert.Equal([d, e], get.Away.Order(StringComparer.Ordinal));
        get.Emptied = [d];
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Equal([e], get.Away);
        Assert.Equal(("x2", LeftWhy.Away), (File.ReadAllText(Path.Combine(d, "x")), Assert.Single(report.Left).Why));
        Mount(away, e, isThere: true);
        report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Empty(report.Left);
        rig.CheckAt();
    }

    /// <summary>One that goes away holds up what is landed on it, and a file moved from one to the other waits for both.</summary>
    /// <param name="isThere">Whether the folder on the other is made already, or as the landing begins.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_lies_on_two_disks_is_not_landed_as_one(bool isThere)
    {
        OtherDrive.Needed();
        string drive = PathNames.Canonical(OtherDrive.Create("tfvc-"));
        string other = isThere ? drive : Path.Join(drive, "n", "other");
        try
        {
            await using LandingRig rig = new(Put("a", "a1"), Put("z", "z1"));
            rig.Server.Commit("All", Put("a", "a2"), Put("other/x", "x2"), Put("c", "c2"), StandInChange.Rename("$/Shop/z", "$/Shop/other/z"));
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            List<string> landed = [];
            operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) =>
            {
                StageLine stage = ((LandingBatch)hands).Stage;
                if (run.Phase == LandingPhase.Staging)
                {
                    landed.Add(string.Join(' ', stage.Paths.Where(path => path.Folder is null).Select(path => Path.GetFileName(path.At)).Distinct().Order(StringComparer.Ordinal)));
                }
                return act();
            });
            LandingReport report = await Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/other", other)).GetAsync(operations);
            Assert.Null(report.Ended);
            Assert.Empty(report.Left);
            Assert.Equal(["a c", "x", "z"], landed.Order(StringComparer.Ordinal));
            Assert.Equal(["a2", "c2", "x2", "z1"], rig.Workspace.Standing.Where(held => held.Bytes is not null).Select(held => File.ReadAllText(held.Path)).Order(StringComparer.Ordinal));
            rig.CheckSettled();
        }
        finally
        {
            OtherDrive.Forget(drive);
        }
    }

    /// <summary>A file goes from a folder mapped by itself into another, and a new one comes to its place, as one: stopped at
    /// any step, with the folder's disk away for a while, it ends as if neither had been.</summary>
    [Fact]
    public async Task What_goes_out_of_a_folder_that_is_then_away_is_brought_nowhere_else()
    {
        bool isOver = false;
        for (int stop = 0; !isOver; stop++)
        {
            await using LandingRig rig = new(Put("x/s/f", "f1"), Put("x/keep", "k"), Put("d/keep", "k"));
            rig.Server.Commit("Moved", Rename("x/s/f", "d/f"));
            rig.Server.Commit("Another", Put("x/s/f", "f2"));
            TfvcServer server = await rig.ConnectAsync();
            string x = rig.PathOf("$/Shop/x"), away = rig.Folder + "-away";
            LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/x", x));
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            int step = 0;
            operations.Through = hands => new LandingStopsTests.Hands(hands, (_, _, act) => step++ == stop ? throw new LandingStopsTests.Stopped() : act());
            isOver = await Record.ExceptionAsync(() => get.GetAsync(operations)) is null;
            Unmount(x, away, isThere: true);
            Assert.Null((await get.GetAsync(await rig.OpenAsync(server: server))).Ended);
            Mount(away, x, isThere: true);
            for (int operation = 0; operation < 2; operation++)
            {
                Assert.Null((await get.GetAsync(await rig.OpenAsync(server: server))).Ended);
            }
            Assert.Empty(rig.Kept);
            rig.CheckAt();
        }
    }

    /// <summary>Windows has a disk mounted in a folder as a link, which it stands for here: the folder is the workspace's,
    /// and the server hears once that it is there.</summary>
    [Fact]
    public async Task A_folder_a_disk_is_mounted_in_is_a_folder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows makes links for administrators alone");
        await using LandingRig rig = new();
        rig.Server.Commit("All", StandInChange.Folder("$/Shop/n"));
        TfvcServer server = await rig.ConnectAsync();
        string n = rig.PathOf("$/Shop/n");
        LandingGet get = Mapped(rig, server, ("$/Shop", rig.Folder), ("$/Shop/n", n));
        string disk = rig.PathOf("$/Shop/disk");
        Directory.CreateDirectory(disk);
        Directory.CreateSymbolicLink(n, disk);
        LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        Assert.Equal("$/Shop/n", Assert.Single(report.Landed).To!.Item);
        Assert.Contains("$/Shop/n", rig.Workspace.Held.Select(held => held.ServerPath));
        Assert.Empty((await get.GetAsync(await rig.OpenAsync(server: server))).Landed);
    }

    /// <summary>The workspace names its folder otherwise than the disk does, by a letter Windows has for it or by a link: its
    /// server hears that name of each file.</summary>
    [Fact]
    public async Task A_workspace_with_a_name_of_its_own_for_its_folder_tells_the_server_by_it()
    {
        // Got before it was mapped by that name, as the server says of them still.
        await using LandingRig rig = new(Put("a", "a0"), Put("e", "e0"), Put("k", "k0"));
        string named = rig.Folder + "-link";
        string letter = "QRSTUVWXYZ".Select(one => one + ":").First(one => !Directory.Exists(one + Path.DirectorySeparatorChar));
        async Task LetteredAsync(params string[] arguments) =>
            Assert.True((await ChildProcesses.RunAsync(ChildProcesses.Command("subst.exe", arguments), cancel: TestContext.Current.CancellationToken)).Succeeded, $"Windows refused subst {string.Join(' ', arguments)}");
        if (OperatingSystem.IsWindows())
        {
            await LetteredAsync(letter, rig.Folder);
            named = letter + Path.DirectorySeparatorChar;
        }
        else
        {
            Directory.CreateSymbolicLink(named, rig.Folder);
        }
        try
        {
            int first = rig.Server.Commit("Added", Put("a", "a1"), Put("n/b", "b1"), Put("c", "c1"), Delete("e"));
            rig.Server.Commit("All", Put("a", "a2"), Rename("n/b", "m/b"), Delete("c"));
            TfvcServer server = await rig.ConnectAsync();
            LandingGet get = Mapped(rig, server, ("$/Shop", named));
            foreach (int version in (int[])[first, int.MaxValue])
            {
                LandingReport report = await get.GetAsync(await rig.OpenAsync(server: server), version);
                Assert.Null(report.Ended);
                Assert.True(report.Left.Count == 0, $"To {version}, these were left: {string.Join(", ", report.Left.Select(left => $"{left.Landing.From?.Local} to {left.Landing.To?.Local}: {left.Why}"))}");
                Assert.All(rig.Workspace.Held, held => Assert.Equal(StandInTfvc.Wire(Path.Join([named, .. held.ServerPath.Split('/')[2..]])), held.Local));
            }
            Assert.False(File.Exists(rig.PathOf("$/Shop/e")), "What is gone at the server stands here still");
            Assert.Equal(("a2", "b1"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/m/b"))));
            rig.CheckSettled();
        }
        finally
        {
            if (OperatingSystem.IsWindows())
            {
                await LetteredAsync(letter, "/D");
            }
            else
            {
                File.Delete(named);
            }
        }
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
