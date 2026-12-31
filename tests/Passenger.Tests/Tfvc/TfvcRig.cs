using System.Xml.Linq;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A TFVC server of the test's own (<see cref="StandInTfvc"/>) with a workspace of this computer on a folder of its
/// own, as Visual Studio leaves both: the files as a Get writes them, read-only until they are checked out, and the workspace
/// written down in the run's VersionControl.config, where Passenger finds the folder's server. For a test with no window
/// and for one with (<see cref="Ui.OpenFolder"/>), which closes the window and lets go of what it holds before this is
/// disposed: the stand-in fails a test for an answer still under way.</summary>
public sealed class TfvcRig : IDisposable, IAsyncDisposable
{
    /// <summary>The server's folder that is mapped.</summary>
    public const string Project = "$/Shop";

    /// <summary>Held by whoever changes <see cref="Live"/> or writes the list of it: classes beside each other have rigs at once.</summary>
    private static readonly Lock Listing = new();
    private static readonly List<TfvcRig> Live = [];

    /// <summary>The list as it was written last: written again only where it says something else, as its writers do.</summary>
    private static byte[] listed = [];

    private readonly StandInTfvcOptions options;
    private Dictionary<string, StandInStanding> written = new(StringComparer.Ordinal);

    /// <summary>A server with files checked in, "$/Shop/src/a.cs", and the workspace holding them.</summary>
    public TfvcRig(params StandInChange[] files)
        : this(new StandInTfvcOptions(), files)
    {
    }

    /// <inheritdoc cref="TfvcRig(StandInChange[])"/>
    public TfvcRig(StandInTfvcOptions options, params StandInChange[] files)
    {
        // A collection of its own: two rigs with one id would be one server to who reads the list.
        this.options = options with { InstanceId = Guid.NewGuid() };
        Server = new StandInTfvc(this.options);
        Server.Commit("Starts", [StandInChange.Folder(Project), .. files]);
        Workspace = Server.AddWorkspace("WORK", options.User, TfvcServer.Computer, (Project, Folder));
        lock (Listing)
        {
            Live.Add(this);
        }
        Change(workspace => workspace.Get());
    }

    public StandInTfvc Server { get; }

    /// <summary>The workspace at the server. What a test changes there itself its files here don't follow: <see cref="Change"/>.</summary>
    public StandInWorkspace Workspace { get; }

    /// <summary>The folder <see cref="Project"/> is mapped to.</summary>
    public string Folder { get; } = PathNames.Canonical(TestFolders.Create("tfvc-"));

    /// <summary>Where a file of the project's stands here.</summary>
    public string PathOf(string serverPath) => Path.Combine([Folder, .. serverPath[Project.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries)]);

    /// <summary>Pends changes at the server, and does to the files here what the client that pended them would.</summary>
    public void Pend(params StandInChange[] changes) => Change(workspace => workspace.Pend(changes));

    /// <summary>Changes the workspace at the server, a Get, a lock or what it maps, and then the files here that stand
    /// otherwise by it, and what is written down of it: what the test wrote to any other file stays.</summary>
    public void Change(Action<StandInWorkspace> change)
    {
        change(Workspace);
        Dictionary<string, StandInStanding> now = Workspace.Standing.ToDictionary(one => one.Path, StringComparer.Ordinal);
        foreach (string gone in written.Keys.Except(now.Keys).OrderByDescending(path => path.Length))
        {
            Remove(gone);
        }
        StandInStanding[] changed = [.. now.Values.Except(written.Values)];
        foreach (string folder in changed.Select(one => one.Bytes is null ? one.Path : Path.GetDirectoryName(one.Path)!).Distinct(StringComparer.Ordinal))
        {
            Directory.CreateDirectory(folder);
        }
        // Several at once: Windows scans each file as it is made, which thousands in turn would wait out.
        ApartScheduler.ForEach("TFVC rig", [.. changed.Where(one => one.Bytes is not null)], 0, CancellationToken.None, Write);
        written = now;
        lock (Listing)
        {
            WriteList();
        }
    }

    /// <summary>The operations asked while a window does something and until it is quiet again, in order, a request refused
    /// among them. What was under way before ends first, so no answer may be held.</summary>
    public string[] Requests(Action act)
    {
        Ui.Settle();
        int before = Server.Asked.Count;
        act();
        Ui.Settle();
        return Since(before);
    }

    /// <summary>The operations asked during something awaited, in order, with no window or whatever one does beside.</summary>
    public async Task<string[]> RequestsAsync(Func<Task> act)
    {
        int before = Server.Asked.Count;
        await act();
        return Since(before);
    }

    /// <summary>For a test on the window's thread, whose loop runs meanwhile.</summary>
    public void Dispose() => Ui.AwaitPumped(DisposeAsync().AsTask(), "the TFVC server of the test to stop");

    public async ValueTask DisposeAsync()
    {
        lock (Listing)
        {
            Live.Remove(this);
            WriteList();
        }
        try
        {
            await Server.DisposeAsync();
        }
        finally
        {
            TestFolders.Delete(Folder);
        }
    }

    private string[] Since(int count) => [.. Server.AskedSince(count).Select(asked => asked.Operation)];

    private static void Write(StandInStanding file)
    {
        if (File.Exists(file.Path))
        {
            File.SetAttributes(file.Path, File.GetAttributes(file.Path) & ~FileAttributes.ReadOnly);
        }
        File.WriteAllBytes(file.Path, file.Bytes!);
        if (!file.IsWritable)
        {
            File.SetAttributes(file.Path, File.GetAttributes(file.Path) | FileAttributes.ReadOnly);
        }
    }

    /// <summary>Takes away a file, or a folder unless something of the test's own is in it.</summary>
    private static void Remove(string path)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
        else if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }

    /// <summary>Writes the rigs' workspaces down as TEE does (WorkspaceInfo.java, InternalCache.java), whole at once as a window
    /// may be reading them; no rig left, the list goes.</summary>
    private static void WriteList()
    {
        string list = Path.Combine(Environment.GetEnvironmentVariable(KnownWorkspaces.Variable)!, "8.0", "Cache", "VersionControl.config");
        if (Live.Count == 0)
        {
            File.Delete(list);
            listed = [];
            return;
        }
        using MemoryStream stream = new();
        new XDocument(new XElement("VersionControlServer", new XElement("Servers", Live.Select(rig => rig.Row())))).Save(stream);
        byte[] now = stream.ToArray();
        if (!now.AsSpan().SequenceEqual(listed))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(list)!);
            AtomicFile.Write(list, now);
            listed = now;
        }
    }

    private XElement Row() => new("ServerInfo", new XAttribute("uri", Server.Collection.AbsoluteUri), new XAttribute("repositoryGuid", Server.InstanceId),
        new XElement("WorkspaceInfo", new XAttribute("name", Workspace.Name), new XAttribute("ownerName", Workspace.Owner), new XAttribute("ownerDisplayName", options.UserDisplay),
            new XAttribute("computer", Workspace.Computer), new XAttribute("comment", string.Empty), new XAttribute("isLocalWorkspace", Workspace.IsLocal ? "true" : "false"),
            new XElement("MappedPaths", Workspace.Folders.Where(folder => folder.Local is not null).Select(folder => new XElement("MappedPath", new XAttribute("path", StandInPaths.Native(folder.Local!)))))));
}
