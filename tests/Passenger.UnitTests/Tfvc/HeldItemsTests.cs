using System.Text;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What a workspace has of its server's files, held in arrays: found by path whatever its case, walked by folder,
/// and written to a file and back.</summary>
public class HeldItemsTests
{
    private static readonly Md5 Hash = Md5.Read("1B2M2Y8AsgTpgAmY7PhCfg==")!.Value;

    /// <summary>In no order, one folder's name the beginning of another's, and one item told twice.</summary>
    private static readonly HeldItems Items = Held(
        ("$/Shop/src/main.cs", null), ("$/Shop/Read.md", null), ("$/top.txt", null), ("$/Shop-old/a.cs", null), ("$/Shop/src/deep/b.cs", null),
        ("$/Shop/src/New.cs", "$/Shop/src/Old.cs"), ("$/Shop/src/MAIN.cs", null), ("$/Shop/src/a.cs", null));

    [Fact]
    public void A_file_is_found_as_the_server_spells_it_whatever_case_it_is_asked_for_in() => Cases.Each<(string Asked, string? Found)>(
    [
        ("$/Shop/src/main.cs", "$/Shop/src/main.cs"),
        ("$/SHOP/SRC/MAIN.CS", "$/Shop/src/main.cs"),
        ("$/Shop/src/a.cs", "$/Shop/src/a.cs"),
        ("$/Shop/src/new.cs", "$/Shop/src/New.cs"),
        ("$/shop/read.md", "$/Shop/Read.md"),
        ("$/top.txt", "$/top.txt"),
        ("$/Shop/src/deep/b.cs", "$/Shop/src/deep/b.cs"),
        ("$/Shop-old/a.cs", "$/Shop-old/a.cs"),
        ("$/Shop/src/Old.cs", null),
        ("$/Shop/src", null),
        ("$/Shop/src/zz.cs", null),
        ("$/Nowhere/a.cs", null),
        ("$/", null),
        ("", null),
    ], row => Assert.Equal(row.Found, Items.Find(row.Asked)?.Path));

    [Fact]
    public void A_folders_files_are_its_own_and_those_below_it_and_no_neighbours() => Cases.Each<(string Folder, string[] Files)>(
    [
        ("$/shop", ["$/Shop/Read.md", "$/Shop/src/a.cs", "$/Shop/src/main.cs", "$/Shop/src/New.cs", "$/Shop/src/deep/b.cs"]),
        ("$/Shop/src/deep", ["$/Shop/src/deep/b.cs"]),
        ("$/Sho", []),
        ("$/", ["$/top.txt", "$/Shop/Read.md", "$/Shop-old/a.cs", "$/Shop/src/a.cs", "$/Shop/src/main.cs", "$/Shop/src/New.cs", "$/Shop/src/deep/b.cs"]),
    ], row => Assert.Equal(row.Files.Order(StringComparer.Ordinal), Items.FoldersWithin(row.Folder).SelectMany(Items.FilesOf).Select(file => file.Path).Order(StringComparer.Ordinal)));

    [Fact]
    public void What_was_written_is_read_back_the_same_and_a_file_cut_short_or_filled_with_something_else_is_refused()
    {
        byte[] written = Written(Items);
        HeldItems read = Read(written);

        Assert.Equal(7, read.Count);
        Assert.Equal(All(Items), All(read));
        Assert.Equal("$/Shop/src/Old.cs", read.CommittedOf("$/shop/src/new.cs"));
        Assert.Equal("$/Shop/src/a.cs", read.CommittedOf("$/Shop/src/a.cs"));
        for (int length = 0; length < written.Length; length++)
        {
            Exception refused = Assert.ThrowsAny<Exception>(() => Read(written[..length]));
            Assert.True(refused is InvalidDataException or IOException or FormatException or ArgumentException, $"Cut to {length}: {refused.GetType().Name}");
        }
        // How many it holds, said to be more than there is room for, is never made room for.
        Assert.Throws<InvalidDataException>(() => Read([.. written[..16], 255, 255, 255, 127, .. written[20..]]));
        Assert.Empty(All(Read(Written(HeldItems.None))));
    }

    [Fact]
    public void Items_asked_for_again_are_as_the_answer_has_them_and_the_rest_as_they_were()
    {
        HeldItems.Gathering answered = new();
        answered.Add(new HeldItem("$/Shop/src/main.cs", 9, Hash, 13));
        answered.Add(new HeldItem("$/Shop/lib/b.cs", 7, Hash, 12), place: "/elsewhere/b.cs");
        HeldItems now = Items.With([new ItemSpec("$/shop/SRC/main.cs"), new ItemSpec("$/top.txt"), new ItemSpec("$/Shop/src/deep", RecursionType.Full), new ItemSpec("$/Shop/lib", RecursionType.Full)], answered);

        Assert.Equal(["$/Shop/Read.md 7", "$/Shop/lib/b.cs 7", "$/Shop/src/New.cs 7", "$/Shop/src/a.cs 7", "$/Shop/src/main.cs 9", "$/Shop-old/a.cs 7"],
            All(now).Select(item => $"{item.Path} {item.Version}").OrderBy(item => item.StartsWith("$/Shop-old", StringComparison.Ordinal)).ThenBy(item => item, StringComparer.Ordinal));
        Assert.Equal(("$/Shop/src/Old.cs", "/elsewhere/b.cs", null), (now.CommittedOf("$/Shop/src/New.cs"), now.PlaceOf("$/Shop/lib/b.cs"), now.PlaceOf("$/Shop/src/a.cs")));
        Assert.True(now.Same(Read(Written(now))) && !now.Same(Items));
    }

    /// <summary>A large project's files are held for as long as its folder is open.</summary>
    [Fact]
    public void A_hundred_thousand_files_take_about_a_hundred_bytes_each()
    {
        const int count = 100_000;
        byte[] written = Written(Held([.. Enumerable.Range(0, count).Select(i => ($"$/Shop/Sources/Component{i / 50:0000}/Implementation{i:000000}.cs", (string?)null))]));
        long before = GC.GetAllocatedBytesForCurrentThread();
        HeldItems held = Read(written);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(count, held.Count);
        Assert.True(allocated < 120L * count, $"{allocated / count} bytes for each file");
    }

    internal static HeldItems Held(params (string Item, string? Committed)[] files)
    {
        HeldItems.Gathering gathering = new();
        foreach ((string item, string? committed) in files)
        {
            gathering.Add(new HeldItem(item, 7, Hash, 12), committed);
        }
        return gathering.Made();
    }

    private static HeldItem[] All(HeldItems items) => [.. Enumerable.Range(0, items.FolderCount).SelectMany(items.FilesOf)];

    private static byte[] Written(HeldItems items)
    {
        using MemoryStream stream = new();
        using (BinaryWriter to = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            items.Write(to);
        }
        return stream.ToArray();
    }

    private static HeldItems Read(byte[] written)
    {
        using BinaryReader from = new(new MemoryStream(written), Encoding.UTF8);
        return HeldItems.Read(from);
    }
}
