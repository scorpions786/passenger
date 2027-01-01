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

    /// <summary>The folder of all workspaces' journals.</summary>
    public string Journals => state;

    public WorkspaceName Name => new(Workspace.Name, Workspace.Owner);

    /// <summary>Everything kept as no server had it.</summary>
    public string[] Kept => [.. Files(state).Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "kept" && !file.EndsWith(".from", StringComparison.Ordinal)).Select(File.ReadAllText).Order(StringComparer.Ordinal)];

    public string PathOf(string serverPath) => rig.PathOf(serverPath);

    public async Task<TfvcServer> ConnectAsync()
    {
        TfvcConnection connection = LandingGet.Connection(Server.Collection);
        lock (connections)
        {
            connections.Add(connection);
        }
        return await TfvcServer.ConnectAsync(connection, Cancel);
    }

    /// <summary>A Passenger's operations on the workspace, with a connection of its own.</summary>
    public async Task<WorkspaceOperations> OpenAsync(LandingSeams? seams = null, TfvcServer? server = null) => new(state, server ?? await ConnectAsync(), Name, seams ?? new LandingSeams());

    /// <summary>Brings the workspace to a version by one operation.</summary>
    /// <param name="planned">Done once all is asked and planned, before anything is landed.</param>
    /// <param name="plannedAgain">Whether the plan is then made anew, so that it sees what was done.</param>
    public Task<LandingReport> GetAsync(WorkspaceOperations operations, TfvcServer server, int version = int.MaxValue, CancellationToken? cancel = null, Action? planned = null, bool plannedAgain = false) =>
        new LandingGet(server, Name, Folder).GetAsync(operations, version, cancel, planned, plannedAgain);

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
        Assert.Equal(Held, Shown());
        CheckSettled();
    }

    /// <summary>As <see cref="CheckFiles"/>, but for folders with nothing in them that the server doesn't know: one made for
    /// files that were landed, before an operation ended that was to tell of the folder last.</summary>
    /// <returns>Those folders.</returns>
    public string[] CheckAfterAnEnd()
    {
        string[] shown = [.. Shown()];
        string[] more = [.. shown.Except(Held)];
        Assert.Empty(Held.Except(shown));
        Assert.All(more, one => Assert.EndsWith(" folder", one, StringComparison.Ordinal));
        CheckSettled();
        return more;
    }

    /// <summary>What the server says the workspace holds, as <see cref="Shown"/> writes it.</summary>
    public IEnumerable<string> Held => Workspace.Standing
        .Select(one => $"{PathNames.Relative(one.Path, Folder)} {(one.Bytes is { } bytes ? $"{(one.IsWritable ? "written" : "marked")} {Encoding.UTF8.GetString(bytes)}" : "folder")}").Order(StringComparer.Ordinal);

    public void CheckSettled() => Assert.Empty(JournalOf().Open);

    /// <summary>The journal's own file, once there is one.</summary>
    public string Journal => Files(state).Single(file => Path.GetFileName(file) == "journal");

    public JournalState JournalOf() => new JournalFile(Path.GetDirectoryName(Journal)!, Server.InstanceId, Name).Read();

    /// <summary>What is on the disk, a line for each file and folder.</summary>
    public IEnumerable<string> Shown() => new DirectoryInfo(Folder).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
        .Select(one => $"{PathNames.Relative(one.FullName, Folder)} {(one is FileInfo file ? $"{(file.IsReadOnly ? "marked" : "written")} {File.ReadAllText(file.FullName)}" : "folder")}").Append(". folder").Order(StringComparer.Ordinal);

    public static Md5 HashOf(string text) => Md5.Of(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    /// <summary>A file as the person leaves it, its mark taken off where it has one.</summary>
    public static void Write(string path, string text)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        File.WriteAllText(path, text);
    }

    /// <summary>Has the journal say otherwise of each batch, as no test can give a disk another number or cut the power.</summary>
    public void Retell(Func<StageLine, StageLine> otherwise)
    {
        JournalState journal = JournalOf();
        File.WriteAllBytes(Journal, [.. ((IEnumerable<JournalLine>)[journal.Begun!, .. journal.Lines]).Select(line => line is StageLine stage ? otherwise(stage) : line).SelectMany(JournalText.Written)]);
    }

    /// <summary>What a landing left that is its own, which nobody else knows by name.</summary>
    public string[] Own => [.. Directory.GetFiles(Folder, "*" + AtomicFile.Saving, SearchOption.AllDirectories)];

    /// <summary>Lands a version until a phase, and ends there as its process would.</summary>
    public async Task StopAtAsync(TfvcServer server, LandingPhase phase, int version = int.MaxValue)
    {
        WorkspaceOperations operations = await OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) => run.Phase == phase ? throw new LandingStopsTests.Stopped() : act());
        await Assert.ThrowsAsync<LandingStopsTests.Stopped>(() => GetAsync(operations, server, version));
    }

    /// <summary>The next operation, which settles what was left and does nothing else.</summary>
    public async Task SettleAsync(WorkspaceOperations operations) => await (await operations.BeginAsync(Cancel)).DisposeAsync();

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
