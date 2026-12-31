using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>Which item of a server a file is, by the folders its workspace maps, and back: as Microsoft's client has it, but
/// that a file lying where another folder's items belong is no item.</summary>
public class MappingsTests
{
    /// <summary>A workspace of every kind of mapping: a folder inside another put elsewhere, one with its own files alone,
    /// and two kept off this machine, one of them with a folder of it mapped all the same.</summary>
    private static readonly Mappings Workspace = new(
    [
        new WorkingFolder("$/Shop", Here("shop"), WorkingFolderType.Map, RecursionType.Full),
        new WorkingFolder("$/Shop/lib", Here("shared/lib"), WorkingFolderType.Map, RecursionType.Full),
        new WorkingFolder("$/Shop/art", null, WorkingFolderType.Cloak, RecursionType.Full),
        new WorkingFolder("$/Shop/art/icons", Here("shop/art/icons"), WorkingFolderType.Map, RecursionType.Full),
        new WorkingFolder("$/Docs", Here("docs"), WorkingFolderType.Map, RecursionType.OneLevel),
    ]);

    [Fact]
    public void A_file_is_the_item_its_deepest_mapping_says_and_none_where_that_is_another_files() => Cases.Each<(string File, string? Item)>(
    [
        ("shop", "$/Shop"),
        ("shop/a.cs", "$/Shop/a.cs"),
        ("shop/src/main.cs", "$/Shop/src/main.cs"),
        ("shared/lib/b.cs", "$/Shop/lib/b.cs"),
        ("shop/art/icons/i.png", "$/Shop/art/icons/i.png"),
        ("docs/read.md", "$/Docs/read.md"),
        // Kept off, unmapped, where another folder's items go, below one mapped with its own files alone, beside a mapped one.
        ("shop/art/big.psd", null),
        ("elsewhere/a.cs", null),
        ("shop/lib/b.cs", null),
        ("docs/old/read.md", null),
        ("shopping/a.cs", null),
        // Names no server takes.
        ("shop/$cache/a.cs", null),
        ("shop/a.", null),
        ("shop/nul", null),
        ("shop/a*b.cs", null),
    ], row => Assert.Equal(row.Item, Workspace.ServerOf(Here(row.File))));

    [Fact]
    public void An_item_is_where_the_workspace_has_it_and_nowhere_where_it_has_not() => Cases.Each<(string Item, string? File)>(
    [
        ("$/Shop/src/main.cs", "shop/src/main.cs"),
        // A server tells no case apart, and gives back the name as it is asked for it.
        ("$/SHOP/src/Main.cs", "shop/src/Main.cs"),
        ("$/Shop/lib/b.cs", "shared/lib/b.cs"),
        ("$/Shop/art/icons/i.png", "shop/art/icons/i.png"),
        ("$/Docs/read.md", "docs/read.md"),
        ("$/Shop/art/big.psd", null),
        ("$/Docs/old/read.md", null),
        ("$/Shopping/a.cs", null),
        ("$/", null),
        // A path that climbs leads out of no folder.
        ("$/Shop/../../secret", null),
        ("$/Shop/a\\..\\..\\secret", null),
    ], row => Assert.Equal(row.File is null ? null : Here(row.File), Workspace.LocalOf(row.Item)));

    [Fact]
    public void A_workspace_is_in_its_topmost_folders() =>
        Assert.Equal([Here("shop"), Here("shared/lib"), Here("docs")], Workspace.Tops);

    [Fact]
    public void What_a_folder_holds_is_under_its_own_item_and_each_folder_mapped_below_it() => Cases.Each<(string Folder, string? Top, string[] Items)>(
    [
        ("shop", "shop", ["$/Shop", "$/Shop/art/icons"]),
        ("shop/src", "shop", ["$/Shop/src"]),
        ("shared", null, ["$/Shop/lib"]),
        ("shop/art", null, ["$/Shop/art/icons"]),
        ("elsewhere", null, []),
    ], row =>
    {
        Assert.Equal(row.Top is null ? null : Here(row.Top), Workspace.TopOf(Here(row.Folder)));
        Assert.Equal(row.Items, Workspace.Under(Here(row.Folder)));
    });

    [Fact]
    public void A_workspace_of_the_whole_server_maps_it_from_its_root()
    {
        Mappings whole = new([new WorkingFolder(ServerPaths.Root, Here("all"), WorkingFolderType.Map, RecursionType.Full)]);

        Assert.Equal("$/Shop/a.cs", whole.ServerOf(Here("all/Shop/a.cs")));
        Assert.Equal(Here("all/Shop/a.cs"), whole.LocalOf("$/Shop/a.cs"));
        Assert.Equal(ServerPaths.Root, whole.ServerOf(Here("all")));
    }

    private static string Here(string path) => OperatingSystem.IsWindows() ? $@"C:\work of jane\{path.Replace('/', '\\')}" : $"/work of jane/{path}";
}
