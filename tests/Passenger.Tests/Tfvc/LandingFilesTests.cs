using System.Collections.Immutable;
using System.Security.AccessControl;
using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>What a file landed is but its text: its marks, its mode and its moment, what the host is told of it, and what
/// becomes of the landing's own files where a folder is renamed under it; and the files kept as no server has them.</summary>
[Collection(Beside.Name)]
public sealed class LandingFilesTests : IDisposable
{
    private const UnixFileMode Group = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

    private readonly string folder = PathNames.Canonical(TestFolders.Create("landing-files-"));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => TestFolders.Delete(folder);

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static async Task GetAsync(LandingRig rig, int version, Func<Landing, Landing> how, LandingSeams? seams = null)
    {
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await new LandingGet(server, rig.Name, rig.Folder) { As = how }.GetAsync(await rig.OpenAsync(seams, server), version);
        Assert.Equal((null, 0), (report.Ended, report.Left.Count));
    }

    [Fact]
    public async Task A_file_has_the_mark_and_the_moment_it_is_landed_with()
    {
        DateTimeOffset checkedIn = new(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int second = rig.Server.Commit("Changed", Put("a", "a2"), Put("b", "b2"));
        int third = rig.Server.Commit("Renamed", StandInChange.Rename("$/Shop/a", "$/Shop/n/a"));
        DateTime began = DateTime.UtcNow.AddSeconds(-5);
        await GetAsync(rig, second, landing => landing with { ReadOnly = landing.To!.Item.EndsWith('a'), Written = landing.To.Item.EndsWith('a') ? checkedIn : null });
        (FileInfo a, FileInfo b) = (new(rig.PathOf("$/Shop/a")), new(rig.PathOf("$/Shop/b")));
        Assert.Equal((true, false), (a.IsReadOnly, b.IsReadOnly));
        Assert.Equal(checkedIn.UtcDateTime, a.LastWriteTimeUtc);
        Assert.True(b.LastWriteTimeUtc >= began, $"A file landed now says it was written {b.LastWriteTimeUtc:O}");

        await GetAsync(rig, third, landing => landing with { Carries = true });
        Assert.Equal(checkedIn.UtcDateTime, new FileInfo(rig.PathOf("$/Shop/n/a")).LastWriteTimeUtc);
    }

    [Fact]
    public async Task A_files_mode_stays_but_for_what_the_server_says_of_it()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows' files have no mode");
            return;
        }
        await using LandingRig rig = new(Put("kept", "1"), Put("run", "1"), Put("not", "1"));
        foreach (string name in new[] { "kept", "run", "not" })
        {
            File.SetUnixFileMode(rig.PathOf("$/Shop/" + name), Group | (name == "run" ? 0 : UnixFileMode.UserExecute));
        }
        int next = rig.Server.Commit("Changed", Put("kept", "2"), Put("run", "2"), Put("not", "2"));
        await GetAsync(rig, next, landing => landing with { ReadOnly = false, Executable = Path.GetFileName(landing.To!.Local) switch { "run" => true, "not" => false, _ => null } });
        Assert.Equal<UnixFileMode[]>(
            [Group | UnixFileMode.UserExecute, Group | UnixFileMode.UserExecute | UnixFileMode.GroupExecute, Group],
            [File.GetUnixFileMode(rig.PathOf("$/Shop/kept")), File.GetUnixFileMode(rig.PathOf("$/Shop/run")), File.GetUnixFileMode(rig.PathOf("$/Shop/not"))]);
    }

    /// <summary>A file that holds what it is to hold already is neither written again nor another file afterwards.</summary>
    [Fact]
    public async Task A_file_that_stands_right_is_only_marked()
    {
        await using LandingRig rig = new(Put("b", "b1"));
        int next = rig.Server.Commit("Added", Put("a", "a1"));
        string a = rig.PathOf("$/Shop/a");
        await File.WriteAllTextAsync(a, "a1", Cancel);
        FileNumber? was = FileIdentity.At(a);
        int before = rig.Server.Asked.Count;
        await GetAsync(rig, next, landing => landing with { Stands = landing.Brings });
        Assert.Equal((was, true), (FileIdentity.At(a), new FileInfo(a).IsReadOnly));
        Assert.DoesNotContain("Download", rig.Server.Asked.Skip(before).Select(one => one.Operation));
        rig.CheckAt(next);
    }

    [Fact]
    public async Task The_host_hears_of_a_file_before_it_changes_and_reads_what_it_held_after()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("c", "c1"));
        int next = rig.Server.Commit("All", Put("a", "a2"), StandInChange.Delete("$/Shop/b"), StandInChange.Rename("$/Shop/c", "$/Shop/d"), Put("e", "e1"));
        List<string> heard = [];
        string Said(string path) => $"{Path.GetFileName(path)}{(File.Exists(path) ? " " + File.ReadAllText(path) : string.Empty)}";
        await GetAsync(rig, next, landing => landing, new()
        {
            Writing = path =>
            {
                lock (heard)
                {
                    heard.Add("writing " + Said(path));
                }
            },
            Wrote = wrote =>
            {
                lock (heard)
                {
                    Assert.Equal(wrote.IsThere, File.Exists(wrote.Path));
                    heard.Add($"wrote {Said(wrote.Path)}, was {(wrote.Was is { } was ? File.ReadAllText(was) : "nothing")}");
                }
                return ValueTask.CompletedTask;
            },
        });
        Assert.Equal(["writing a a1", "writing b b1", "writing c c1", "writing d", "writing e"], heard.Where(one => one.StartsWith("writing", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal(["wrote a a2, was a1", "wrote b, was b1", "wrote c, was c1", "wrote d c1, was nothing", "wrote e e1, was nothing"],
            heard.Where(one => one.StartsWith("wrote", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.True(heard.FindLastIndex(one => one.StartsWith("writing", StringComparison.Ordinal)) < heard.FindIndex(one => one.StartsWith("wrote", StringComparison.Ordinal)),
            $"The host heard of a file changed before it heard of all that were to be: {string.Join("; ", heard)}");
    }

    /// <summary>The person renames the folder a file is about to be replaced in: the landing's own files are found where they
    /// went, and the person's are as they were.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Claiming))]
    [InlineData(nameof(LandingPhase.Clearing))]
    [InlineData(nameof(LandingPhase.Proving))]
    [InlineData(nameof(LandingPhase.Placing))]
    [InlineData(nameof(LandingPhase.Flushing))]
    [InlineData(nameof(LandingPhase.Cleaning))]
    public async Task A_folder_renamed_under_a_landing_keeps_none_of_its_files(string phase)
    {
        await using LandingRig rig = new(Put("d/a", "a1"), Put("d/b", "b1"));
        rig.Server.Commit("Changed", Put("d/a", "a2"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        bool isRenamed = false;
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) =>
        {
            if (run.Phase.ToString() == phase && !isRenamed)
            {
                Directory.Move(rig.PathOf("$/Shop/d"), rig.PathOf("$/Shop/mine"));
                isRenamed = true;
            }
            return act();
        });
        await rig.GetAsync(operations, server);
        await (await operations.BeginAsync(Cancel)).DisposeAsync();
        Assert.True(isRenamed, $"The landing never came to {phase}");
        rig.CheckSettled();
        Assert.Empty(Directory.GetFiles(rig.Folder, "*" + AtomicFile.Saving, SearchOption.AllDirectories));
        Assert.Equal("b1", await File.ReadAllTextAsync(rig.PathOf("$/Shop/mine/b"), Cancel));
        string a = Assert.Single(Directory.GetFiles(rig.Folder, "a", SearchOption.AllDirectories));
        Assert.Contains(await File.ReadAllTextAsync(a, Cancel), (string[])["a1", "a2"]);
    }

    /// <summary>A file that was taken to hold what it is to, and was changed since, is the person's to write to still.</summary>
    [Fact]
    public void A_file_changed_as_it_is_marked_keeps_its_mark()
    {
        string file = Path.Combine(folder, "a");
        File.WriteAllText(file, "mine");
        DiskGround ground = Ground(file, stands: true, new JournalAfter(LandingRig.HashOf("theirs"), ReadOnly: true));
        Assert.Equal(LandingSaid.Done, ground.Flush([false]).Said);
        Assert.False(new FileInfo(file).IsReadOnly, "The person's own text can't be saved, as its file was marked for the server's");
    }

    /// <summary>A text only the person has goes along from one file to another: until it is seen there, what was the first one
    /// is the only one, and a copy of it that stood where it goes is theirs too.</summary>
    [Fact]
    public void A_text_no_server_has_is_not_taken_for_one_that_can_be_brought_again()
    {
        string Made(string name, string text)
        {
            string file = Path.Combine(folder, name);
            File.WriteAllText(file, text);
            return file;
        }
        FileNumber home = FileIdentity.At(folder)!.Value;
        string to = Path.Combine(folder, "to");
        StageLine stage = new("batch", [folder], [new JournalHome(folder, home.Volume, home.Number)],
            [new JournalPath(Path.Combine(folder, "from"), 0, 0) { Before = new JournalBefore(LandingRig.HashOf("mine"), IsServers: false) },
                new JournalPath(to, 0, 0) { Before = new JournalBefore(LandingRig.HashOf("old"), IsServers: true), After = new JournalAfter(LandingRig.HashOf("mine"), ReadOnly: false) }], []);
        DiskGround ground = new(stage, new KeptFiles(Path.Combine(folder, "kept")));
        Made(DiskGround.NameOf("batch", 0, LandingName.Aside), "mine");
        Made("to", "mine");
        Assert.True(ground.Look(0, LandingName.Aside, LandingPhase.Cleaning, wentBack: false).Kept, "A text that went along is kept once more");
        Made("to", "other");
        Assert.False(ground.Look(0, LandingName.Aside, LandingPhase.Cleaning, wentBack: false).Kept, "A text that is nowhere else would be deleted");
        Made(DiskGround.NameOf("batch", 1, LandingName.Aside), "mine");
        Assert.Equal(LandingHolds.Other, ground.Look(1, LandingName.Aside, LandingPhase.Proving, wentBack: false).Holds);
    }

    /// <summary>A file that another program lets nobody read, to go along as it is or to be replaced, holds up itself alone.</summary>
    [Fact]
    public async Task A_file_another_program_holds_is_left_and_all_else_is_landed()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("c", "c1"));
        rig.Server.Commit("All", StandInChange.Rename("$/Shop/a", "$/Shop/n/a"), Put("b", "b2"), Put("c", "c2"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostWaiting = TimeSpan.Zero;
        FileStream[] held = [];
        LandingReport report = await rig.GetAsync(operations, server, planned: () => held = [.. ((string[])["a", "c"]).Select(file => new FileStream(rig.PathOf("$/Shop/" + file), FileMode.Open, FileAccess.Read, FileShare.None))]);
        foreach (FileStream one in held)
        {
            await one.DisposeAsync();
        }
        Assert.Null(report.Ended);
        Assert.Equal([(rig.PathOf("$/Shop/a"), LeftWhy.HeldByAnother), (rig.PathOf("$/Shop/c"), LeftWhy.HeldByAnother)], report.Left.Select(left => (left.Landing.From!.Local, left.Why)).Order());
        Assert.Equal(["a1", "b2", "c1"], ((string[])["a", "b", "c"]).Select(file => File.ReadAllText(rig.PathOf("$/Shop/" + file))));
        rig.CheckSettled();
        await rig.LandAsync();
    }

    /// <summary>A file held as the plan is made may be let go of by the time it is landed, and is waited for then.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_file_held_as_it_is_planned_is_waited_for_as_any_other(bool isHad, bool isLetGo)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"), Put("n", "n1"));
        string held = rig.PathOf(isHad ? "$/Shop/a" : "$/Shop/n");
        LandingRig.Write(held, isHad ? "a1" : "n1");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostWaiting = TimeSpan.Zero;
        await using (FileStream holds = new(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LandingReport report = await rig.GetAsync(operations, server, planned: isLetGo ? holds.Dispose : null);
            Assert.Null(report.Ended);
            // What stands where nothing of the workspace's was is known only by its text, so the plan leaves it.
            Assert.Equal(isHad && isLetGo ? [] : [(Path.GetFileName(held), LeftWhy.HeldByAnother)], report.Left.Select(left => (Path.GetFileName(left.Landing.To!.Local), left.Why)));
        }
        Assert.Equal((isHad && !isLetGo ? "a1" : "a2", "b2"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        rig.CheckSettled();
        await rig.LandAsync();
    }

    /// <summary>A file that is held, or refused, just as its unit goes back is tried once more with all of the wait; what
    /// ends the landing then is that file, and no disk that isn't there.</summary>
    /// <param name="isLetGo">Whether it is let go of by the second time.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_held_as_it_goes_back_is_tried_again_and_named(bool isLetGo)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        string a = rig.PathOf("$/Shop/a");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostWaiting = TimeSpan.Zero;
        int backs = 0;
        operations.Renames = DiskRenames.Real with
        {
            PutNew = (from, to) => to != a ? FileRenames.PutNew(from, to)
                : Path.GetFileName(from) == DiskGround.NameOf(Path.GetFileName(from)[..16], 0, LandingName.Staged) ? FileRenamed.Refused
                : backs++ == 0 || !isLetGo ? FileRenamed.Held : FileRenames.PutNew(from, to),
        };
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Equal(2, backs);
        if (isLetGo)
        {
            Assert.Null(report.Ended);
            Assert.Equal((a, LeftWhy.Refused), (Assert.Single(report.Left).Landing.To!.Local, report.Left[0].Why));
            Assert.Equal(("a1", "b2"), (File.ReadAllText(a), File.ReadAllText(rig.PathOf("$/Shop/b"))));
            rig.CheckSettled();
        }
        else
        {
            Assert.Contains(a, Assert.IsType<IOException>(report.Ended).Message, StringComparison.Ordinal);
            operations.Renames = DiskRenames.Real;
            await rig.SettleAsync(operations);
            Assert.Equal(("a1", "b1"), (File.ReadAllText(a), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        }
        await rig.LandAsync();
    }

    /// <summary>A file nobody could read is not marked for what it may hold: its editor would be told that nothing is changed.</summary>
    [Fact]
    public async Task A_held_file_that_was_changed_stays_one_to_write_to()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        rig.Server.Commit("The same again", Put("a", "a1"));
        string a = rig.PathOf("$/Shop/a");
        LandingRig.Write(a, "mine");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(a, Group | UnixFileMode.GroupWrite);
        }
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostWaiting = TimeSpan.Zero;
        await using (FileStream _ = new(a, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Single((await rig.GetAsync(operations, server)).Left);
        }
        Assert.Equal((false, "mine"), ((File.GetAttributes(a) & FileAttributes.ReadOnly) != 0, File.ReadAllText(a)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Group | UnixFileMode.GroupWrite, File.GetUnixFileMode(a));
        }
        rig.CheckSettled();
    }

    /// <summary>An access list that lets nobody read a file, or nobody delete it, is given on to the one that was to take its
    /// place, which goes all the same.</summary>
    /// <param name="isRead">Whether it is the deleting that the list refuses, or the reading.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_closed_to_all_leaves_nothing_of_the_landing_s_behind(bool isRead)
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux has no such lists");
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        string a = rig.PathOf("$/Shop/a");
        async Task ToldAsync(string program, params string[] arguments) =>
            Assert.True((await ChildProcesses.RunAsync(ChildProcesses.Command(program, arguments), cancel: Cancel)).Succeeded, $"{program} {string.Join(' ', arguments)} failed");
        if (OperatingSystem.IsWindows())
        {
            await ToldAsync("icacls.exe", a, "/deny", isRead ? "*S-1-1-0:(DE)" : "*S-1-1-0:(RD)");
        }
        else
        {
            await ToldAsync("/bin/chmod", "+a", isRead ? "everyone deny delete" : "everyone deny read", a);
        }
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostWaiting = TimeSpan.Zero;
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        Assert.Empty(rig.Own);
        rig.CheckSettled();
        // Where its folder lets a file go that lets nobody delete it, as on Windows, it is landed.
        Assert.Equal(OperatingSystem.IsWindows() && isRead ? [] : [a], report.Left.Select(left => left.Landing.To!.Local));
        if (OperatingSystem.IsWindows())
        {
            await ToldAsync("icacls.exe", a, "/reset");
        }
        else
        {
            await ToldAsync("/bin/chmod", "-N", a);
        }
        await rig.LandAsync();
    }

    /// <summary>A file system that has no rename which never replaces, and no links, can put nothing back.</summary>
    [Fact]
    public async Task Where_nothing_could_be_put_back_nothing_is_taken_out_of_its_place()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", StandInChange.Delete("$/Shop/a"), StandInChange.Delete("$/Shop/b"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Renames = DiskRenames.Real with { SetAside = (_, _) => FileRenamed.Unable };
        LandingReport report = await rig.GetAsync(operations, server);
        Assert.Null(report.Ended);
        Assert.Equal([LeftWhy.CannotHere, LeftWhy.CannotHere], report.Left.Select(left => left.Why));
        rig.CheckFiles();
        await rig.LandAsync();
    }

    /// <summary>What a person gave a Windows file beside its text stays: its streams, that it is hidden, and a list of its own,
    /// which may let nobody change or delete it and then keeps nothing of the landing's from being cleared away.</summary>
    [Fact]
    public async Task A_windows_file_keeps_its_streams_its_marks_and_its_list()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows' files have these");
            return;
        }
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), StandInChange.Rename("$/Shop/b", "$/Shop/c"));
        string a = rig.PathOf("$/Shop/a");
        string c = rig.PathOf("$/Shop/c");
        // The person's a has another name outside the workspace, where it stays as it was.
        string other = Path.Combine(rig.Journals, "a by another name");
        async Task ListedAsync(string file, params string[] arguments) =>
            Assert.True((await ChildProcesses.RunAsync(ChildProcesses.Command("icacls.exe", [file, .. arguments]), cancel: Cancel)).Succeeded, $"icacls gave {file} no list");
        try
        {
            foreach (string file in (string[])[a, rig.PathOf("$/Shop/b")])
            {
                LandingRig.Write(file, File.ReadAllText(file));
                File.WriteAllText(file + ":note", "the person's");
                if (file == a)
                {
                    File.CreateHardLink(other, a);
                }
                File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.ReadOnly);
                // Everyone may read it, and nobody write, mark or delete it: what it had of its own before is taken off first.
                await ListedAsync(file, "/reset");
                await ListedAsync(file, "/inheritance:r", "/grant:r", "*S-1-1-0:(RX)");
                Assert.Throws<UnauthorizedAccessException>(() => File.SetAttributes(file, FileAttributes.Normal));
            }
            // A stream another program has is no less the person's than the text beside it.
            await using (FileStream _ = new(a + ":note", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                TfvcServer server = await rig.ConnectAsync();
                LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
                Assert.Equal((null, a, LeftWhy.HeldByAnother), (report.Ended, Assert.Single(report.Left).Landing.To!.Local, report.Left[0].Why));
            }
            await rig.LandAsync();
            Assert.Equal(("a2", "a1"), (File.ReadAllText(a), File.ReadAllText(other)));
            foreach (string file in (string[])[a, c, other])
            {
                Assert.Equal("the person's", File.ReadAllText(file + ":note"));
                Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, File.GetAttributes(file) & (FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.System));
                RawSecurityDescriptor list = WindowsFileAccess.Of(file)!;
                Assert.Equal((true, 1), (list.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), list.DiscretionaryAcl!.Count));
                Assert.Equal("S-1-1-0", Assert.IsType<CommonAce>(list.DiscretionaryAcl[0]).SecurityIdentifier.Value);
            }
            Assert.Empty(rig.Own);
        }
        finally
        {
            // Else nobody can clear them away, and that is all the test would say.
            foreach (string file in ((string[])[a, rig.PathOf("$/Shop/b"), c, other]).Where(File.Exists))
            {
                await ListedAsync(file, "/reset");
            }
        }
    }

    /// <summary>A scanner that opens each new file keeps it from its next name for a moment.</summary>
    [Fact]
    public async Task A_file_held_as_it_was_written_gets_its_name_once_it_is_let_go()
    {
        string file = Path.Combine(folder, "a");
        FileNumber home = FileIdentity.At(folder)!.Value;
        int tries = 0;
        DiskGround ground = new(new StageLine("batch", [folder], [new JournalHome(folder, home.Volume, home.Number)], [new JournalPath(file, 0, 0) { After = new JournalAfter(null, ReadOnly: true) }], []), new KeptFiles(Path.Combine(folder, "kept")))
        {
            MostWaiting = TimeSpan.FromMinutes(1),
            Renames = DiskRenames.Real with { PutNew = (from, to) => tries++ == 0 ? FileRenamed.Held : FileRenames.PutNew(from, to) },
        };
        (LeftWhy? why, long length) = await ground.BringAsync(0, new Landing(1, ItemType.File, null, new LandingPlace("$/Shop/a", file, 1)), async (_, into, cancel) =>
        {
            await into.WriteAsync("a1"u8.ToArray(), cancel);
            return LandingRig.HashOf("a1");
        }, Cancel);
        Assert.Equal((null, 2L, 2), (why, length, tries));
        Assert.Equal("a1", File.ReadAllText(ground.Own(0, LandingName.Staged)!));
    }

    /// <summary>One of the workspace's folders may lie on a disk that is only read.</summary>
    [Fact]
    public async Task A_file_on_a_disk_that_is_only_read_is_left_and_all_else_is_landed()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await new LandingGet(server, rig.Name, rig.Folder)
        {
            Writes = contents => (landing, into, cancel) => landing.To!.Item == "$/Shop/a" ? throw new IOException("only read", OperatingSystem.IsWindows() ? unchecked((int)0x80070013) : 30) : contents(landing, into, cancel),
        }.GetAsync(await rig.OpenAsync(server: server));
        Assert.Null(report.Ended);
        Assert.Equal(("$/Shop/a", LeftWhy.Refused), (Assert.Single(report.Left).Landing.To!.Item, report.Left[0].Why));
        Assert.Equal(("a1", "b2"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        rig.CheckSettled();
    }

    /// <summary>Where a file is put in its place by a second name, a crash may leave it its first: that one goes, and the
    /// person's own file, which no such name leads to, makes nobody take what was staged for placed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_file_placed_by_a_link_loses_its_first_name_after_a_crash(bool isPlaced)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows renames without links");
        string file = Path.Combine(folder, "a");
        string staged = Path.Combine(folder, DiskGround.NameOf("a", 0, LandingName.Staged));
        File.WriteAllText(staged, "a1");
        if (isPlaced)
        {
            Assert.Equal(0, Libc.Link(staged, file));
        }
        else
        {
            File.WriteAllText(file, "a1");
        }
        DiskGround ground = Ground(file, stands: false, new JournalAfter(LandingRig.HashOf("a1"), ReadOnly: false));
        Assert.Equal(isPlaced ? LandingHolds.Nothing : LandingHolds.After, ground.Look(0, LandingName.Staged, LandingPhase.Finding, wentBack: false).Holds);
        Assert.Equal((!isPlaced, "a1"), (File.Exists(staged), File.ReadAllText(file)));
    }

    /// <summary>Windows has a disk mounted in a folder as a link, which it stands for here.</summary>
    [Fact]
    public void A_folder_is_made_in_one_of_the_workspaces_that_is_mounted_there()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows makes links for administrators alone");
        string disk = Path.Combine(folder, "disk");
        string top = Path.Combine(folder, "top");
        Directory.CreateDirectory(disk);
        Directory.CreateSymbolicLink(top, disk);
        FileNumber home = FileIdentity.At(disk)!.Value;
        LandingSaid Placed(string at, params string[] tops)
        {
            File.WriteAllText(Path.Combine(disk, DiskGround.NameOf("batch", 0, LandingName.Staged)), "a1");
            StageLine stage = new("batch", [.. tops], [new JournalHome(disk, home.Volume, home.Number)], [new JournalPath(at, 0, 0) { After = new JournalAfter(null, ReadOnly: false) }], []);
            return new DiskGround(stage, new KeptFiles(Path.Combine(folder, "kept"))).Move(0, LandingName.Staged, LandingName.Place).Said;
        }
        Assert.Equal(LandingSaid.Done, Placed(Path.Combine(top, "n", "a"), top));
        Assert.Equal("a1", File.ReadAllText(Path.Combine(disk, "n", "a")));
        Assert.Equal(LandingSaid.Taken, Placed(Path.Combine(top, "m", "a"), disk));
        Assert.False(Directory.Exists(Path.Combine(disk, "m")), "A folder was made where a link led out of the workspace");
    }

    /// <summary>What a machine that loses its power still has is what it was asked to keep: the journal's line before any file
    /// is renamed by it, the renames before the line that rests on them, and a person's text before its only file goes.</summary>
    [Fact]
    public async Task Each_step_is_on_the_disk_before_the_next_rests_on_it()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("d/b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), StandInChange.Rename("$/Shop/d/b", "$/Shop/n/m/b"));
        LandingRig.Write(rig.PathOf("$/Shop/a"), "mine");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        List<string> flushed = [];
        operations.Flushes = new DiskFlushes(file =>
        {
            flushed.Add(Path.GetFileName(file.Name) == "journal" ? "journal" : Path.GetFileName(Path.GetDirectoryName(file.Name))!);
            DiskFlushes.Real.File(file);
        }, made =>
        {
            flushed.Add((PathNames.Relative(made, rig.Folder) ?? Path.GetFileName(made)).Replace('\\', '/') + "/");
            DiskFlushes.Real.Folder(made);
        });
        Dictionary<LandingPhase, string[]> during = [];
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            flushed.Clear();
            LandingAnswer answer = await act();
            during[run.Phase] = [.. flushed.Order(StringComparer.Ordinal)];
            return answer;
        });
        Md5 mine = LandingRig.HashOf("mine");
        LandingReport report = await new LandingGet(server, rig.Name, rig.Folder) { As = landing => landing.To!.Local == rig.PathOf("$/Shop/a") ? landing with { Stands = mine, StandsIsServers = false } : landing }.GetAsync(operations);
        Assert.Equal((null, 0), (report.Ended, report.Left.Count));
        Assert.All((LandingPhase[])[LandingPhase.Claiming, LandingPhase.Deciding, LandingPhase.Closing], phase => Assert.Equal(["journal"], during[phase]));
        // The journal's folder too, as the file was just made there.
        Assert.Equal([Path.GetFileName(Path.GetDirectoryName(rig.Journal)) + "/", "journal"], during[LandingPhase.Staging].Order(StringComparer.Ordinal));
        Assert.Equal(["./", "d/", "n/", "n/m/"], during[LandingPhase.Flushing]);
        Assert.Equal(["kept", "kept/"], during[LandingPhase.Keeping]);
        Assert.Equal(["./", "d/"], during[LandingPhase.Swept]);
        Assert.Equal(["mine"], rig.Kept);
    }

    [Fact]
    public void Bytes_are_kept_once_with_each_place_they_lay_in()
    {
        string store = Path.Combine(folder, "kept");
        string file = Path.Combine(folder, "a");
        File.WriteAllText(file, "mine");
        KeptFiles kept = new(store);
        Md5 hash = kept.Keep(file, "first");
        string at = Assert.Single(Directory.GetFiles(store), one => !one.EndsWith(".from", StringComparison.Ordinal));
        // As a failing disk leaves it: what is kept again makes it whole.
        File.WriteAllText(at, "mi");
        Assert.Equal(hash, kept.Keep(file, "second"));
        Assert.Equal("mine", File.ReadAllText(at));
        Assert.Equal(2, Directory.GetFiles(store).Length);
        Assert.Equal(["first", "second"], File.ReadAllLines(at + ".from").Select(line => line.Split(' ', 2)[1]));
    }

    /// <summary>A file is read, hashed, copied and kept a piece at a time, whatever its size.</summary>
    [Fact]
    public async Task A_large_file_costs_no_more_memory_than_a_small_one()
    {
        long small = await CostAsync("small", 1);
        long large = await CostAsync("large", 48);
        Assert.True(large <= small * 2 + 200_000, $"A file of 48 MB allocated {large:N0} bytes and one of 1 MB {small:N0}");
    }

    private async Task<long> CostAsync(string name, int megabytes)
    {
        string file = Path.Combine(folder, name);
        byte[] piece = new byte[1 << 20];
        await using (FileStream into = File.Create(file))
        {
            for (int at = 0; at < megabytes; at++)
            {
                piece[0] = (byte)at;
                into.Write(piece);
            }
        }
        DiskGround ground = Ground(file, stands: false, new JournalAfter(null, ReadOnly: true));
        Landing carried = new(1, ItemType.File, new LandingPlace("$/a", file, 1), new LandingPlace("$/a", file, 2)) { Carries = true };
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(LandingHolds.Other, ground.Look(0, LandingName.Place, LandingPhase.Finding, wentBack: false).Holds);
        new KeptFiles(Path.Combine(folder, "kept-" + name)).Keep(file, file);
        ValueTask<(LeftWhy? Why, long Length)> bringing = new(ground.BringAsync(0, carried, (_, _, _) => throw new InvalidOperationException(), Cancel));
        long cost = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal((null, (long)megabytes << 20), await bringing);
        return cost;
    }

    /// <summary>The disk's side of a batch of one file.</summary>
    private DiskGround Ground(string file, bool stands, JournalAfter after)
    {
        FileNumber home = FileIdentity.At(folder) ?? default;
        return new DiskGround(new StageLine(Path.GetFileName(file), [folder], [new JournalHome(folder, home.Volume, home.Number)], [new JournalPath(file, 0, 0) { Stands = stands, After = after }], []),
            new KeptFiles(Path.Combine(folder, "kept")));
    }
}
