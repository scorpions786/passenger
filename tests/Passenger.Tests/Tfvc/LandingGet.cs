using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A Get as Passenger's own will be: what the server says is to be done to a workspace, landed by one operation.</summary>
internal sealed class LandingGet(TfvcServer server, WorkspaceName workspace, string folder)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>What is otherwise about a landing than the server says.</summary>
    public Func<Landing, Landing> As { get; init; } = landing => landing;

    public Mappings Mapped { get; init; } = new([new WorkingFolder(TfvcRig.Project, folder, WorkingFolderType.Map, RecursionType.Full)]);

    /// <summary>The folders with nothing in them that the person says are so by their own hand.</summary>
    public string[] Emptied { get; set; } = [];

    /// <summary>Those the last plan left as they may be disks that aren't mounted.</summary>
    public IReadOnlyList<string> Away { get; private set; } = [];

    /// <summary>What writes a file otherwise than by its download alone.</summary>
    public Func<ContentWriter, ContentWriter> Writes { get; init; } = contents => contents;

    public static TfvcConnection Connection(Uri collection) =>
        new(collection, TfvcCredentials.Token("not-a-real-token", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)), new TfvcSignIns(null), () => true, false);

    /// <summary>Brings the workspace to a version by one operation.</summary>
    /// <param name="planned">Done once all is asked and planned, before anything is landed.</param>
    /// <param name="plannedAgain">Whether the plan is then made anew, so that it sees what was done.</param>
    public async Task<LandingReport> GetAsync(WorkspaceOperations operations, int version = int.MaxValue, CancellationToken? cancel = null, Action? planned = null, bool plannedAgain = false)
    {
        await using WorkspaceOperation operation = await operations.BeginAsync(Cancel);
        (IReadOnlyList<Landing> landings, ContentWriter contents) = await WantedAsync(version);
        LandingPlan plan = await operation.PlanAsync(landings, Mapped, Cancel, Emptied);
        planned?.Invoke();
        if (plannedAgain)
        {
            plan = await operation.PlanAsync(landings, Mapped, Cancel, Emptied);
        }
        Away = plan.Away;
        return await operation.LandAsync(plan, Writes(contents), cancel ?? Cancel);
    }

    /// <summary>What the server would have done to the files here for a version, and what writes each.</summary>
    private async Task<(IReadOnlyList<Landing> Landings, ContentWriter Contents)> WantedAsync(int version)
    {
        Dictionary<int, VersionedItem> held = [];
        await server.WorkspaceItemsAsync(workspace, new ItemQuery([new ItemSpec("$/", RecursionType.Full)]), (_, item) =>
        {
            held[item.ItemId] = item;
            return ValueTask.CompletedTask;
        }, Cancel);
        List<GetOperation> operations = [];
        VersionSpec wanted = version == int.MaxValue ? VersionSpec.Newest : new VersionSpec.Changeset(version);
        await server.GetAsync(workspace, [new GetRequest(null, wanted)], GetOptions.None, (_, operation) =>
        {
            operations.Add(operation);
            return ValueTask.CompletedTask;
        }, Cancel);
        Dictionary<int, GetOperation> byItem = operations.ToDictionary(operation => operation.ItemId);
        return ([.. operations.Where(operation => !operation.Conflict).Select(operation => As(Of(operation, held.GetValueOrDefault(operation.ItemId))))], async (landing, into, cancel) =>
        {
            GetOperation operation = byItem[landing.ItemId];
            await server.DownloadAsync(operation.Download!, into, operation.Hash, cancel);
            return operation.Hash!.Value;
        });
    }

    private Landing Of(GetOperation operation, VersionedItem? held)
    {
        LandingPlace? from = operation is { SourceLocal: { } had, LocalVersion: > 0 } ? At(held!.CommittedServerItem ?? held.ServerItem, had, operation.LocalVersion) : null;
        LandingPlace? to = operation is { TargetLocal: { } goes, ServerVersion: > 0, DeletionId: 0 } ? At(operation.SourceServerItem ?? operation.TargetServerItem, goes, operation.ServerVersion) : null;
        return new Landing(operation.ItemId, operation.Type, from, to)
        {
            Stands = held?.Hash,
            Brings = operation.Hash,
            Carries = operation.Type == ItemType.File && to is not null && (operation.Download is null || (from is not null && operation.Hash is { } hash && hash == held!.Hash && File.Exists(from.Local))),
            ReadOnly = (operation.Change & ChangeKinds.Edit) == 0,
            Change = operation.Change,
        };
        LandingPlace At(string item, string told, int version) => new(item, Mapped.PlaceOf(item, told), version) { Told = told };
    }
}
