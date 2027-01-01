using System.Security.Cryptography;
using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What a look at the disk finds that a server workspace's server is not told, and how little it reads for it; and
/// the file a reading of a workspace is kept in for the next start.</summary>
public sealed class DiskLookTests : IDisposable
{
    private readonly string root = PathNames.Canonical(Directory.CreateTempSubdirectory("passenger-disk-").FullName);

    private static CancellationToken Ends => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Only_writable_files_with_no_change_pending_are_read_and_those_changed_or_gone_are_found()
    {
        WorkspaceReading reading = Reading(["src/kept.cs", "src/same.cs", "src/edited.cs", "src/out.cs", "src/gone.cs", "old/a.cs", "old/b.cs", "art/i.png"],
            Pending("src/out.cs", ChangeKinds.Edit), Pending("old", ChangeKinds.Delete, ItemType.Folder));
        Write("src/kept.cs", "src/kept.cs", readOnly: true);
        Write("src/same.cs", "src/same.cs");
        Write("src/edited.cs", "src/EDITED.cs");
        Write("src/out.cs", "something else");
        Write("src/new.cs", "not the server's");
        Write("art/i.png", "longer than what the workspace has");
        DiskLook look = new(reading, root);

        Assert.Equal([("art/i.png", false), ("src/edited.cs", false), ("src/gone.cs", true)], Found(look.Whole(Ends)));
        // One of another length is another without being read.
        Assert.Equal(2, look.Hashed);
        Assert.Empty(look.Behind);
    }

    [Fact]
    public void What_changes_afterwards_is_looked_at_by_itself_a_file_or_a_folder_at_a_time()
    {
        WorkspaceReading reading = Reading(["src/a.cs", "src/b.cs", "src/deep/c.cs", "other/d.cs"]);
        foreach (string file in new[] { "src/a.cs", "src/b.cs", "src/deep/c.cs", "other/d.cs" })
        {
            Write(file, file, readOnly: true);
        }
        DiskLook look = new(reading, root);
        IReadOnlyList<LooseItem> found = look.Whole(Ends);
        Assert.Empty(found);
        Assert.Equal(0, look.Hashed);

        void Then(string[] changed, params (string, bool)[] expected) =>
            Assert.Equal(expected, Found(found = look.Again(found, [.. changed.Select(Here)], Ends)));

        Write("src/a.cs", "src/A.cs");
        Write("src/new.cs", "new");
        Then(["src/a.cs", "src/new.cs"], ("src/a.cs", false));
        Assert.Equal(1, look.Hashed);
        Directory.Move(Path.Join(root, "src"), Path.Join(root, "moved"));
        Then(["src", "moved"], ("src/a.cs", true), ("src/b.cs", true), ("src/deep/c.cs", true));
        Directory.Move(Path.Join(root, "moved"), Path.Join(root, "src"));
        Then(["src", "moved"], ("src/a.cs", false));
        Write("src/a.cs", "src/a.cs");
        Then(["src/a.cs"]);
        Assert.Empty(look.Behind);
    }

    /// <summary>The server's folder src, one of its files mapped elsewhere by itself, and in it a folder of another project's.</summary>
    [Fact]
    public void Folders_mapped_into_the_one_looked_at_are_looked_at_with_it_and_a_file_mapped_by_itself_where_it_lies()
    {
        WorkspaceReading reading = Reading([Mapped("", "work/main"), Mapped("ext", "work/main/ext"), Mapped("src/app.config", "work/main/bin/app.config")],
            ["src/a.cs", "src/app.config", "ext/e.cs", "bin/b.cs"]);
        (string, string)[] files = [("work/main/src/a.cs", "src/A.cs"), ("work/main/bin/app.config", "src/APP.config"), ("work/main/ext/e.cs", "ext/E.cs"), ("work/main/bin/b.cs", "bin/B.cs")];
        (string, bool)[] all = [("work/main/bin/app.config", false), ("work/main/bin/b.cs", false), ("work/main/ext/e.cs", false), ("work/main/src/a.cs", false)];
        foreach ((string path, string content) in files)
        {
            Write(path, content);
        }
        DiskLook look = new(reading, root);
        Assert.Equal(all, Found(look.Whole(Ends)).Order());
        foreach ((string[] named, (string, bool)[] found) in ((string[], (string, bool)[])[])
        [
            (["work"], all),
            (["work/main"], all),
            (["work/main/bin"], all[..2]),
            (["work/main/bin", "work/main/bin/app.config", "work/main/bin/b.cs"], all[..2]),
            (["work/main/bin/app.config"], all[..1]),
            // What the server has in it is looked at too, wherever that lies.
            (["work/main/src"], [all[0], all[3]]),
        ])
        {
            Assert.Equal(found, Found(look.Again([], [.. named.Select(Here)], Ends)).Order());
        }

        WorkingFolder Mapped(string item, string to) => new(item.Length == 0 ? "$/Shop" : "$/Shop/" + item, Here(to), WorkingFolderType.Map, RecursionType.Full);
    }

    [Fact]
    public void A_file_another_program_got_anew_is_no_change_here_but_says_the_reading_is_behind()
    {
        WorkspaceReading reading = Reading(["a.cs", "b.cs"]);
        Write("a.cs", "a.cs", readOnly: true);
        Write("b.cs", "b.cs", readOnly: true);
        DiskLook look = new(reading, root);
        Assert.Empty(look.Whole(Ends));
        Write("a.cs", "A.cs", readOnly: true);

        Assert.Empty(look.Again([], [Path.Join(root, "a.cs")], Ends));
        Assert.Equal(["$/Shop/a.cs"], look.Behind);
        // At a start one of another length says it, with nothing read.
        Write("b.cs", "a later version", readOnly: true);
        DiskLook next = new(reading, root);
        Assert.Empty(next.Whole(Ends));
        Assert.Equal(["$/Shop/b.cs"], next.Behind);
        Assert.Equal(0, next.Hashed);
    }

    [Fact]
    public void A_reading_is_kept_for_the_next_start_and_a_file_that_is_none_is_no_reading()
    {
        WorkspaceReading reading = Reading(["src/a.cs", "src/b.cs"], Pending("src/a.cs", ChangeKinds.Edit | ChangeKinds.Rename));
        (Guid collection, string kept) = (Guid.NewGuid(), Path.Join(root, "kept"));
        KeptReadings readings = new(kept);
        readings.Keep(collection, root, reading);
        WorkspaceReading? read = readings.Read(collection, new WorkspaceName("desk", "JANE"), root);

        Assert.NotNull(read);
        Assert.True(read.ItemsKept && !reading.ItemsKept);
        Assert.Equal((reading.Name, reading.OwnerShown, reading.ReadAt), (read.Name, read.OwnerShown, read.ReadAt));
        Assert.Equal(reading.Folders, read.Folders);
        Assert.Equal(reading.Pending, read.Pending);
        Assert.Equal(reading.Items.Find("$/Shop/src/b.cs"), read.Items.Find("$/Shop/src/b.cs"));
        Assert.Equal(Path.Join(root, "src", "b.cs"), read.LocalOf("$/Shop/src/b.cs"));
        // What the workspace has is written again only once it is another's; the rest each time.
        string items = Directory.GetFiles(kept, "*.items").Single();
        File.SetLastWriteTimeUtc(items, DateTime.UnixEpoch);
        readings.Keep(collection, root, reading);
        Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(items));

        Assert.Null(readings.Read(Guid.NewGuid(), reading.Name, root));
        Assert.Null(readings.Read(collection, reading.Name, Path.Join(root, "src")));
        foreach (string file in Directory.GetFiles(kept))
        {
            byte[] whole = File.ReadAllBytes(file);
            foreach (byte[] damaged in Enumerable.Range(0, whole.Length / 7).Select(part => whole[..(part * 7)]).Append([.. whole[..^1]]).Append([1, .. whole[1..]]))
            {
                File.WriteAllBytes(file, damaged);
                Assert.Null(readings.Read(collection, reading.Name, root));
            }
            File.WriteAllBytes(file, whole);
        }
        // One of another writing's items beside it is not taken for its own.
        readings.Keep(collection, root, Reading(["src/a.cs"]));
        byte[] others = File.ReadAllBytes(items);
        readings.Keep(collection, root, reading);
        File.WriteAllBytes(items, others);
        Assert.Null(readings.Read(collection, reading.Name, root));
    }

    /// <summary>A path below the folder as this system writes it, which is how Passenger has every path.</summary>
    private string Here(string path) => Path.Combine([root, .. path.Split('/')]);

    private IEnumerable<(string, bool)> Found(IReadOnlyList<LooseItem> items) =>
        items.Select(item => (Path.GetRelativePath(root, item.Path).Replace('\\', '/'), item.Missing));

    /// <summary>A workspace mapped to the folder that has these files, each holding its own path.</summary>
    private WorkspaceReading Reading(string[] files, params PendingItem[] pending) =>
        Reading([new WorkingFolder("$/Shop", root, WorkingFolderType.Map, RecursionType.Full)], files, pending);

    private static WorkspaceReading Reading(WorkingFolder[] folders, string[] files, params PendingItem[] pending)
    {
        HeldItems.Gathering gathering = new();
        foreach (string file in files)
        {
            byte[] content = Encoding.UTF8.GetBytes(file);
            gathering.Add(new HeldItem("$/Shop/" + file, 3, Md5.Of(MD5.HashData(content)), content.Length));
        }
        return new WorkspaceReading(new WorkspaceName("DESK", "jane"), "Jane", false, folders, new Mappings(folders), gathering.Made(), pending, new DateTimeOffset(2026, 5, 4, 3, 2, 1, TimeSpan.Zero));
    }

    private static PendingItem Pending(string path, ChangeKinds change, ItemType type = ItemType.File) => new("$/Shop/" + path, null, type, change, LockLevel.None, 3, null, 0);

    private void Write(string path, string content, bool readOnly = false)
    {
        string file = Here(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (File.Exists(file))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        File.WriteAllText(file, content);
        if (readOnly)
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }
    }
}
