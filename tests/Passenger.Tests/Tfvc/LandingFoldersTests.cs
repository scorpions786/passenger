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

    private static void Move(string from, string to) => Directory.Move(from, to);

    /// <summary>What a disk had goes, as where it is unmounted, and an empty folder or none stands there.</summary>
    private static void Unmount(string folder, string away, bool isThere)
    {
        Move(folder, away);
        if (isThere)
        {
            Directory.CreateDirectory(folder);
        }
    }

    private static void Mount(string away, string folder, bool isThere)
    {
        Assert.Equal(isThere, Directory.Exists(folder));
        if (isThere)
        {
            // Fails where anything was landed in it.
            Directory.Delete(folder);
        }
        Move(away, folder);
    }

    /// <summary>A Get of a workspace that maps these, each with all that is in it.</summary>
    private static LandingGet Mapped(LandingRig rig, TfvcServer server, params (string Item, string Local)[] folders)
    {
        rig.Workspace.Folders = [.. folders.Select(one => new StandInFolder(one.Item, StandInTfvc.Wire(one.Local)))];
        return new LandingGet(server, rig.Name, rig.Folder) { Mapped = new Mappings([.. folders.Select(one => new WorkingFolder(one.Item, one.Local, WorkingFolderType.Map, RecursionType.Full))]) };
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
    [Fact]
    public async Task What_lies_on_two_disks_is_not_landed_as_one()
    {
        OtherDrive.Needed();
        string other = PathNames.Canonical(OtherDrive.Create("tfvc-"));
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
            OtherDrive.Forget(other);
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
