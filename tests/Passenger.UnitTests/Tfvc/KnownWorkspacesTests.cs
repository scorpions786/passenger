using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>The workspaces Visual Studio and Microsoft's client wrote down on this computer, by which a folder's server is
/// found with none asked: read as each version of them writes its list, and never written.</summary>
public sealed class KnownWorkspacesTests : IDisposable
{
    private const string Collection = "https://dev.azure.com/shop/";

    private readonly string root = PathNames.Canonical(Directory.CreateTempSubdirectory("passenger-unit-").FullName);

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void A_list_is_read_whole_with_what_an_older_program_left_out()
    {
        Guid id = Guid.NewGuid();
        Write("8.0", 0, $"""
            <ServerInfo uri="{Collection}" repositoryGuid="{id}">
              <WorkspaceInfo name="JANE-PC" ownerName="b1c2-id" ownerDisplayName="Jane Doe" computer="JANE-PC" comment="" isLocalWorkspace="true" options="0" unheardOf="1">
                <MappedPaths><MappedPath path="{Here("shop")}" /><MappedPath path="{Here("docs")}" /></MappedPaths>
                <OwnerAliases><OwnerAlias OwnerAlias="jane@example.com" /></OwnerAliases>
                <Later />
              </WorkspaceInfo>
              <WorkspaceInfo name="OLD" ownerName="SHOP\jane" computer="JANE-PC"><WorkingFolders><Map local="{Here("old")}" /></WorkingFolders></WorkspaceInfo>
            </ServerInfo>
            """);

        IReadOnlyList<KnownWorkspace> known = KnownWorkspaces.Read(root);

        Assert.Equal(["JANE-PC", "OLD"], known.Select(w => w.Name.Name));
        Assert.True(known[0] is { Id: { } read, Local: true, OwnerShown: "Jane Doe", Computer: "JANE-PC" } && read == id && known[0].Collection == new Uri(Collection), $"Read as {known[0]}");
        Assert.Equal([Here("shop"), Here("docs")], known[0].Folders);
        // One that says neither is a server workspace, its owner shown as requests name them.
        Assert.True(known[1] is { Local: false, OwnerShown: @"SHOP\jane" }, $"Read as {known[1]}");
        Assert.Equal([Here("old")], known[1].Folders);
    }

    [Fact]
    public void Of_several_programs_lists_the_one_written_last_says_and_one_that_cannot_be_read_says_nothing()
    {
        string id = Guid.NewGuid().ToString();
        Write("7.0", 2, Server(id, "jane-pc", Here("now")));
        Write("8.0", 1, Server(id, "JANE-PC", Here("before")));
        Write("9.0", 3, "<ServerInfo");
        Write("10.0", 4, $"""
            <ServerInfo uri="ftp://example.com/"><WorkspaceInfo name="A" ownerName="B" /></ServerInfo>
            <ServerInfo uri="nowhere"><WorkspaceInfo name="A" ownerName="B" /></ServerInfo>
            <ServerInfo uri="{Collection}"><WorkspaceInfo name="A" ownerName="B" isLocalWorkspace="partly" /><WorkspaceInfo name="A" /></ServerInfo>
            <Later>{Server(id, "HIDDEN", Here("hidden"))}</Later>
            """);
        Directory.CreateDirectory(Path.Combine(root, "11.0"));

        KnownWorkspace only = Assert.Single(KnownWorkspaces.Read(root));

        Assert.Equal([Here("now")], only.Folders);
        Assert.Empty(KnownWorkspaces.Read(Here("no such folder")));
    }

    [Fact]
    public void A_path_lies_in_the_workspace_of_the_deepest_folder_over_it_through_a_link_too()
    {
        Directory.CreateDirectory(Here("shop/tools"));
        string link = Here("link");
        bool linked = !OperatingSystem.IsWindows();
        if (linked)
        {
            Directory.CreateSymbolicLink(link, Here("shop/tools"));
        }
        Write("8.0", 0, Server(Guid.NewGuid().ToString(), "SHOP", Here("shop")) + Server(Guid.NewGuid().ToString(), "TOOLS", linked ? link : Here("shop/tools")));
        IReadOnlyList<KnownWorkspace> known = KnownWorkspaces.Read(root);

        Cases.Each<(string Path, string? Workspace)>(
        [
            ("shop", "SHOP"),
            ("shop/src/a.cs", "SHOP"),
            ("shop/tools", "TOOLS"),
            ("shop/tools/new/a.cs", "TOOLS"),
            ("shopping", null),
        ], row => Assert.Equal(row.Workspace, KnownWorkspaces.Holding(known, Here(row.Path))?.Name.Name));
    }

    private string Here(string path) => Path.Combine([root, .. path.Split('/')]);

    private static string Server(string id, string name, string folder) => $"""
        <ServerInfo uri="{Collection}" repositoryGuid="{id}"><WorkspaceInfo name="{name}" ownerName="jane"><MappedPaths><MappedPath path="{folder}" /></MappedPaths></WorkspaceInfo></ServerInfo>
        """;

    /// <summary>One version's list, written so many minutes after the first one.</summary>
    private void Write(string version, int minutes, string servers)
    {
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, version, "Cache")).FullName, "VersionControl.config");
        File.WriteAllText(file, $"""<?xml version="1.0" encoding="utf-8" standalone="no"?><VersionControlServer><Servers>{servers}</Servers></VersionControlServer>""");
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutes));
    }
}
