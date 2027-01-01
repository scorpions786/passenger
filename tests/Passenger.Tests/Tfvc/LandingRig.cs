using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A workspace (<see cref="TfvcRig"/>) whose files are landed by Passenger's own engine, as a Get asks: what each
/// operation leaves on the disk, at the server and in the journal, and nothing of a window.</summary>
internal sealed class LandingRig : IAsyncDisposable
{
    private readonly TfvcRig rig;
    private readonly string state = TestFolders.Create("tfvc-journals-");
    private readonly List<TfvcConnection> connections = [];

    public LandingRig(params StandInChange[] files) => rig = new TfvcRig(files);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public StandInTfvc Server => rig.Server;

    public StandInWorkspace Workspace => rig.Workspace;

    public string Folder => rig.Folder;

    public WorkspaceName Name => new(Workspace.Name, Workspace.Owner);

    /// <summary>Everything kept as no server had it.</summary>
    public string[] Kept => [.. Files(state).Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "kept" && !file.EndsWith(".from", StringComparison.Ordinal)).Select(File.ReadAllText).Order(StringComparer.Ordinal)];

    private Mappings Mapped => new([new WorkingFolder(TfvcRig.Project, Folder, WorkingFolderType.Map, RecursionType.Full)]);

    public string PathOf(string serverPath) => rig.PathOf(serverPath);

    public async Task<TfvcServer> ConnectAsync()
    {
        TfvcConnection connection = new(Server.Collection, TfvcCredentials.Token("not-a-real-token", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)), new TfvcSignIns(null), () => true, false);
        lock (connections)
        {
            connections.Add(connection);
        }
        return await TfvcServer.ConnectAsync(connection, Cancel);
    }

    /// <summary>A Passenger's operations on the workspace, with a connection of its own.</summary>
    public async Task<WorkspaceOperations> OpenAsync(LandingSeams? seams = null, TfvcServer? server = null) => new(state, server ?? await ConnectAsync(), Name, seams ?? new LandingSeams());

    /// <summary>What the server would have done to the files here for a version, and what writes each.</summary>
    public async Task<(IReadOnlyList<Landing> Landings, ContentWriter Contents)> WantedAsync(TfvcServer server, int version = int.MaxValue)
    {
        Dictionary<int, VersionedItem> held = [];
        await server.WorkspaceItemsAsync(Name, new ItemQuery([new ItemSpec("$/", RecursionType.Full)]), (_, item) =>
        {
            held[item.ItemId] = item;
            return ValueTask.CompletedTask;
        }, Cancel);
        List<GetOperation> operations = [];
        VersionSpec wanted = version == int.MaxValue ? VersionSpec.Newest : new VersionSpec.Changeset(version);
        await server.GetAsync(Name, [new GetRequest(null, wanted)], GetOptions.None, (_, operation) =>
        {
            operations.Add(operation);
            return ValueTask.CompletedTask;
        }, Cancel);
        Dictionary<int, GetOperation> byItem = operations.ToDictionary(operation => operation.ItemId);
        return ([.. operations.Where(operation => !operation.Conflict).Select(operation => Of(operation, held.GetValueOrDefault(operation.ItemId)))], async (landing, into, cancel) =>
        {
            GetOperation operation = byItem[landing.ItemId];
            await server.DownloadAsync(operation.Download!, into, operation.Hash, cancel);
            return operation.Hash!.Value;
        });
    }

    private static Landing Of(GetOperation operation, VersionedItem? held)
    {
        LandingPlace? from = operation is { SourceLocal: { } had, LocalVersion: > 0 } ? new(held!.CommittedServerItem ?? held.ServerItem, had, operation.LocalVersion) : null;
        LandingPlace? to = operation is { TargetLocal: { } goes, ServerVersion: > 0, DeletionId: 0 } ? new(operation.SourceServerItem ?? operation.TargetServerItem, goes, operation.ServerVersion) : null;
        return new Landing(operation.ItemId, operation.Type, from, to)
        {
            Stands = held?.Hash,
            Brings = operation.Hash,
            Carries = operation.Type == ItemType.File && to is not null && operation.Download is null,
            ReadOnly = (operation.Change & ChangeKinds.Edit) == 0,
            Change = operation.Change,
        };
    }

    /// <summary>Brings the workspace to a version by one operation.</summary>
    /// <param name="planned">Done once all is asked and planned, before anything is landed.</param>
    /// <param name="plannedAgain">Whether the plan is then made anew, so that it sees what was done.</param>
    public async Task<LandingReport> GetAsync(WorkspaceOperations operations, TfvcServer server, int version = int.MaxValue, CancellationToken? cancel = null, Action? planned = null, bool plannedAgain = false)
    {
        await using WorkspaceOperation operation = await operations.BeginAsync(Cancel);
        (IReadOnlyList<Landing> landings, ContentWriter contents) = await WantedAsync(server, version);
        LandingPlan plan = await operation.PlanAsync(landings, Mapped, Cancel);
        planned?.Invoke();
        if (plannedAgain)
        {
            plan = await operation.PlanAsync(landings, Mapped, Cancel);
        }
        return await operation.LandAsync(plan, contents, cancel ?? Cancel);
    }

    /// <summary>Brings it to a version, all of it, and checks that it did.</summary>
    public async Task LandAsync(int version = int.MaxValue)
    {
        TfvcServer server = await ConnectAsync();
        LandingReport report = await GetAsync(await OpenAsync(server: server), server, version);
        Assert.Null(report.Ended);
        Assert.Empty(report.Left);
        CheckAt(version);
    }

    /// <summary>The disk has what the server says the workspace holds, and that is the version.</summary>
    public void CheckAt(int version = int.MaxValue)
    {
        CheckFiles();
        StandInHeld[] held = [.. Workspace.Held];
        Workspace.Get(version);
        Assert.Equal(Workspace.Held, held);
    }

    /// <summary>The disk has exactly the files and folders the server says the workspace holds, each marked as it is to be,
    /// and the journal is settled.</summary>
    public void CheckFiles()
    {
        Assert.Equal(Workspace.Standing.Select(one => $"{PathNames.Relative(one.Path, Folder)} {(one.Bytes is { } bytes ? $"{(one.IsWritable ? "written" : "marked")} {Encoding.UTF8.GetString(bytes)}" : "folder")}").Order(StringComparer.Ordinal), Shown());
        CheckSettled();
    }

    public void CheckSettled() => Assert.Empty(JournalOf().Open);

    /// <summary>The journal's own file, once there is one.</summary>
    public string Journal => Files(state).Single(file => Path.GetFileName(file) == "journal");

    public JournalState JournalOf() => new JournalFile(Path.GetDirectoryName(Journal)!, Server.InstanceId, Name).Read();

    /// <summary>What is on the disk, a line for each file and folder.</summary>
    public IEnumerable<string> Shown() => new DirectoryInfo(Folder).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
        .Select(one => $"{PathNames.Relative(one.FullName, Folder)} {(one is FileInfo file ? $"{(file.IsReadOnly ? "marked" : "written")} {File.ReadAllText(file.FullName)}" : "folder")}").Append(". folder").Order(StringComparer.Ordinal);

    /// <summary>A file as the person leaves it, its mark taken off where it has one.</summary>
    public static void Write(string path, string text)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        File.WriteAllText(path, text);
    }

    private static string[] Files(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

    public async ValueTask DisposeAsync()
    {
        foreach (TfvcConnection connection in connections)
        {
            connection.Dispose();
        }
        await rig.DisposeAsync();
        TestFolders.Delete(state);
    }
}
