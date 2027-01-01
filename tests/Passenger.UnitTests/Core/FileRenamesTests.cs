using Passenger.Core;

namespace Passenger.UnitTests.Core;

/// <summary>A rename that never replaces: what stands under the new name stays, byte for byte, a file, a folder or a link;
/// the same where the file system has no such rename and links do for it.</summary>
public sealed class FileRenamesTests : IDisposable
{
    private readonly string root = PathNames.Canonical(Directory.CreateTempSubdirectory("passenger-unit-").FullName);

    public void Dispose()
    {
        (FileRenames.ByLinks, FileRenames.ByNothing) = (false, false);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void A_rename_replaces_nothing_by_either_way() => Cases.AllApart<FileRenamesTests>(
        ("By the system's own rename", test => test.Replaces_nothing(byLinks: false)),
        ("By links, as where the file system has no such rename", test => test.Replaces_nothing(byLinks: !OperatingSystem.IsWindows())));

    private void Replaces_nothing(bool byLinks)
    {
        FileRenames.ByLinks = byLinks;
        string made = Write("made", "new");
        Assert.Equal(FileRenamed.Done, FileRenames.PutNew(made, At("free")));
        Assert.Equal(("new", false), (File.ReadAllText(At("free")), File.Exists(made)));

        made = Write("made", "newer");
        Assert.Equal(FileRenamed.Taken, FileRenames.PutNew(made, At("free")));
        Assert.Equal(("new", "newer"), (File.ReadAllText(At("free")), File.ReadAllText(made)));
        Directory.CreateDirectory(At("folder"));
        Assert.Equal(FileRenamed.Taken, FileRenames.PutNew(made, At("folder")));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(At("link"), At("nowhere"));
            Assert.Equal(FileRenamed.Taken, FileRenames.PutNew(made, At("link")));
        }

        Assert.Equal(FileRenamed.Gone, FileRenames.PutNew(At("none"), At("other")));
        Assert.Equal(FileRenamed.Refused, FileRenames.PutNew(made, At(Path.Join("no folder", "other"))));
        Assert.Equal("newer", File.ReadAllText(made));

        Assert.Equal(FileRenamed.Done, FileRenames.SetAside(made, At("aside")));
        Assert.Equal(FileRenamed.Taken, FileRenames.SetAside(At("free"), At("aside")));
        Assert.Equal(FileRenamed.Gone, FileRenames.SetAside(made, At("another")));
        Assert.Equal(("newer", "new"), (File.ReadAllText(At("aside")), File.ReadAllText(At("free"))));
        FileRenames.Flush(root);
    }

    /// <summary>Where a file system has neither such a rename nor links, nothing that is set aside could be put back.</summary>
    [Fact]
    public void A_file_stays_in_its_place_where_nothing_could_put_it_back()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has such a rename on every file system");
        string file = Write("one", "only");
        (FileRenames.ByLinks, FileRenames.ByNothing) = (true, true);
        Assert.Equal(FileRenamed.Unable, FileRenames.SetAside(file, At("aside")));
        Assert.Contains(file, FileRenames.Refusal(file).Message, StringComparison.Ordinal);
        Assert.Equal(FileRenamed.Unable, FileRenames.PutNew(file, At("aside")));
        Assert.Equal([file], Directory.GetFiles(root));
    }

    /// <summary>Another spelling is another name on some disks, and on others the folder's own.</summary>
    [Fact]
    public void A_folder_gets_another_spelling_of_its_name()
    {
        foreach ((string was, string now) in ((string, string)[])[("caf\u00e9", "cafe\u0301"), ("lib", "Lib")])
        {
            Directory.CreateDirectory(At(was));
            Write(Path.Join(was, "in"), "1");
            Assert.Equal(FileRenamed.Done, FileRenames.Respell(At(was), At(now)));
            Assert.Equal([At(now)], Directory.GetDirectories(root));
            Assert.Equal("1", File.ReadAllText(At(Path.Join(now, "in"))));
            Directory.Delete(At(now), recursive: true);
        }
        Assert.Equal(FileRenamed.Gone, FileRenames.Respell(At("none"), At("None")));
    }

    /// <summary>A disk that numbers nothing gives every file the same number, which says nothing of them.</summary>
    [Fact]
    public void Two_paths_are_one_file_only_where_its_number_says_so()
    {
        static bool AreOne(ulong one, ulong other) => FileIdentity.AreOne(new FileNumber(7, one), new FileNumber(7, other));
        Assert.Equal((true, false, false, false), (AreOne(5, 5), AreOne(5, 6), AreOne(0, 0), AreOne(ulong.MaxValue, ulong.MaxValue)));
        Assert.False(FileIdentity.AreOne((FileNumber?)null, null));
        (string one, string two) = (Write("caf\u00e9", "1"), At("cafe\u0301"));
        Assert.Equal((File.Exists(two), File.Exists(two)), (FileIdentity.AreOne(one, two), FileIdentity.AreOneEntry(one, two)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0, Libc.Link(one, At("linked")));
            Assert.Equal((true, false), (FileIdentity.AreOne(one, At("linked")), FileIdentity.AreOneEntry(one, At("linked"))));
        }
    }

    /// <summary>What nothing can be renamed out of: where a disk or another folder is mounted.</summary>
    [Fact]
    public void A_folder_something_is_mounted_at_is_told_from_any_other()
    {
        Assert.False(FileIdentity.IsMounted(root));
        Assert.False(FileIdentity.IsMounted(At("none")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(FileIdentity.IsMounted(OperatingSystem.IsMacOS() ? "/dev" : "/proc"));
        }
    }

    /// <summary>Linux says when a file was made only where its file system keeps it: its last change then tells it from one
    /// copied over its number.</summary>
    [Fact]
    public void A_file_is_as_old_as_its_file_system_says()
    {
        const uint changed = 0x80, born = 0x800;
        DateTime? Of(uint known)
        {
            byte[] status = new byte[256];
            BitConverter.TryWriteBytes(status, known);
            BitConverter.TryWriteBytes(status.AsSpan(80), 10L);
            BitConverter.TryWriteBytes(status.AsSpan(96), 20L);
            BitConverter.TryWriteBytes(status.AsSpan(104), 500u);
            return UnixFileMetadata.BornOf(status);
        }
        DateTime epoch = DateTime.UnixEpoch;
        Assert.Equal((epoch.AddSeconds(10), epoch.AddSeconds(10), epoch.AddSeconds(20).AddTicks(5), null), (Of(born), Of(born | changed), Of(changed), Of(0)));
    }

    /// <summary>A file is known again by its number under another name, and another file with the same bytes is told from it.</summary>
    [Fact]
    public void A_file_keeps_its_number_through_a_rename()
    {
        string file = Write("one", "same");
        FileNumber? number = FileIdentity.At(file);
        Assert.NotNull(number);
        Assert.Equal(FileRenamed.Done, FileRenames.PutNew(file, At("two")));
        Assert.Equal(number, FileIdentity.At(At("two")));
        Assert.NotEqual(number, FileIdentity.At(Write("one", "same")));
        Assert.Equal(number.Value.Volume, FileIdentity.At(root)?.Volume);
        Assert.Null(FileIdentity.At(At("none")));
    }

    private string At(string name) => Path.Join(root, name);

    private string Write(string name, string text)
    {
        File.WriteAllText(At(name), text);
        return At(name);
    }
}
