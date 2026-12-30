namespace Passenger.Tfvc;

/// <summary>A workspace as requests name it: its name and whose it is, which only together are one.</summary>
public sealed record WorkspaceName(string Name, string Owner);

/// <summary>Which items a query answers with, beside the ones it names.</summary>
public sealed record ItemQuery(IReadOnlyList<ItemSpec> Items)
{
    public DeletedState Deleted { get; init; } = DeletedState.NonDeleted;

    public ItemType Type { get; init; } = ItemType.Any;

    /// <summary>Whether each file comes with what <see cref="TfvcServer.DownloadAsync"/> brings it by, which a server signs
    /// one at a time: only where they are to be brought.</summary>
    public bool Downloads { get; init; }
}

/// <summary>What a history asks for: an item's changesets, newest first.</summary>
public sealed record HistoryQuery(ItemSpec Item)
{
    public VersionSpec Version { get; init; } = VersionSpec.Newest;

    /// <summary>Whose changesets, or null for everyone's.</summary>
    public string? User { get; init; }

    public VersionSpec? From { get; init; }

    public VersionSpec? To { get; init; }

    /// <summary>How many at most; a server gives 256 and no more at once.</summary>
    public int Most { get; init; } = 256;

    public bool Changes { get; init; }

    /// <summary>Whether what stood at the item's path before it counts too, rather than the item wherever it was.</summary>
    public bool ByPath { get; init; }

    public bool OldestFirst { get; init; }
}

public sealed partial class TfvcServer
{
    /// <summary>What Microsoft's client says it knows as it pends: without the first, a server never brings the newest
    /// version for a check-out.</summary>
    private const int Features = 1919;
    private const int NewestOnCheckOut = 1;

    /// <summary>What a server says once it changed a workspace's own folders as it pended or undid.</summary>
    private const int FoldersUpdated = 2;

    /// <summary>Where a server says a workspace is kept by default.</summary>
    private const int KeptHere = 1;

    /// <summary>What Microsoft's client says beside asking for its items' downloads.</summary>
    private const int WithDownloads = 1;

    /// <summary>How many operations a Get asks for at once: Microsoft's client's own number, past which a server may take
    /// longer over one answer than it lets itself.</summary>
    internal int MostOperations { get; set; } = 250_000;

    public async Task<ServerSettings> SettingsAsync(CancellationToken cancel)
    {
        (int location, int longest, bool asynchronous, IReadOnlyList<string> exclusions) = (0, LongestPath, false, []);
        await AskAsync(addresses.Fourth, "GetServerSettings", Asks.Reads, _ => { }, async soap =>
        {
            SoapReader.Place here = soap.Here();
            while (await soap.ChildAsync(here).ConfigureAwait(false))
            {
                switch (soap.Name)
                {
                    case "DefaultWorkspaceLocation":
                        location = await soap.NumberAsync().ConfigureAwait(false);
                        break;
                    case "MaxAllowedServerPathLength":
                        longest = await soap.NumberAsync().ConfigureAwait(false);
                        break;
                    case "AllowAsynchronousCheckoutInServerWorkspaces":
                        asynchronous = await soap.FlagAsync().ConfigureAwait(false);
                        break;
                    case "DefaultLocalItemExclusionSet":
                        SoapReader.Place set = soap.Here();
                        while (await soap.ChildAsync(set).ConfigureAwait(false))
                        {
                            exclusions = soap.Name == "Exclusions" ? await soap.ListAsync("string", each => each.TextAsync()).ConfigureAwait(false) : exclusions;
                        }
                        break;
                }
            }
        }, cancel).ConfigureAwait(false);
        return new ServerSettings(location == KeptHere, longest, asynchronous, exclusions);
    }

    /// <summary>The workspaces of a person on a computer; everybody's or every computer's where one is null.</summary>
    public Task<List<WorkspaceInfo>> WorkspacesAsync(string? owner, string? computer, CancellationToken cancel) =>
        ListAsync(addresses.Fourth, "QueryWorkspaces", soap =>
        {
            soap.Text("ownerName", owner);
            soap.Text("computer", computer);
            soap.Number("permissionsFilter", 0);
        }, "Workspace", WorkspaceInfo.ReadAsync, cancel);

    public async Task<WorkspaceInfo> WorkspaceAsync(WorkspaceName workspace, CancellationToken cancel)
    {
        WorkspaceInfo? read = null;
        await AskAsync(addresses.Fourth, "QueryWorkspace", Asks.Reads, soap => Named(soap, workspace, "ownerName"),
            async soap => read = await WorkspaceInfo.ReadAsync(soap).ConfigureAwait(false), cancel).ConfigureAwait(false);
        return read ?? throw NotUnderstood(connection, "QueryWorkspace", SoapReader.Without("QueryWorkspaceResult"), Asks.Reads);
    }

    /// <summary>What a workspace holds, pending changes and all: each item handed on as it comes, with which of the query's
    /// items it answers. Here as wherever rows are handed on, what <paramref name="row"/> throws ends the reading and is
    /// thrown as it is.</summary>
    public Task WorkspaceItemsAsync(WorkspaceName workspace, ItemQuery query, Func<int, VersionedItem, ValueTask> row, CancellationToken cancel) =>
        SetsAsync(addresses.Fourth, "QueryWorkspaceItems", soap =>
        {
            Named(soap, workspace, "workspaceOwner");
            soap.Items("items", query.Items);
            Which(soap, query);
            soap.Flag("generateDownloadUrls", query.Downloads);
            soap.Number("options", 0);
        }, "WorkspaceItemSet", "WorkspaceItem", row, cancel);

    /// <summary>The server's items at a version: each handed on as it comes, with which of the query's items it answers. A
    /// workspace is named where the query names items on this machine.</summary>
    public Task ItemsAsync(WorkspaceName? workspace, ItemQuery query, VersionSpec version, Func<int, VersionedItem, ValueTask> row, CancellationToken cancel) =>
        SetsAsync(addresses.Fourth, "QueryItems", soap =>
        {
            Named(soap, workspace, "workspaceOwner");
            soap.Items("items", query.Items);
            soap.Version("version", version);
            Which(soap, query);
            soap.Flag("generateDownloadUrls", query.Downloads);
            soap.Number("options", query.Downloads ? WithDownloads : 0);
        }, "ItemSet", "Item", row, cancel);

    /// <summary>Items against a workspace: what it has, what is newest, who holds what.</summary>
    public Task ItemStatesAsync(WorkspaceName workspace, ItemQuery query, Func<int, ExtendedItem, ValueTask> row, CancellationToken cancel) =>
        AskAsync(addresses.Fourth, "QueryItemsExtended", Asks.Reads, soap =>
        {
            Named(soap, workspace, "workspaceOwner");
            soap.Items("items", query.Items);
            Which(soap, query);
            soap.Number("options", 0);
        }, soap => NestedAsync(soap, "ArrayOfExtendedItem", "ExtendedItem", one => ValueTask.FromResult(ExtendedItem.Read(one)), row), cancel, MostAnswer);

    /// <summary>A changeset, its notes and comment with it, and its changes where asked for.</summary>
    public async Task<ChangesetInfo> ChangesetAsync(int number, bool changes, bool downloads, CancellationToken cancel)
    {
        ChangesetInfo? read = null;
        await AskAsync(addresses.Fourth, "QueryChangesetExtended", Asks.Reads, soap =>
        {
            soap.Number("changesetId", number);
            soap.Flag("includeChanges", changes);
            soap.Flag("generateDownloadUrls", downloads);
        }, async soap => read = await ChangesetInfo.ReadAsync(soap).ConfigureAwait(false), cancel).ConfigureAwait(false);
        return read ?? throw NotUnderstood(connection, "QueryChangesetExtended", SoapReader.Without("QueryChangesetExtendedResult"), Asks.Reads);
    }

    /// <summary>A changeset's changes, <paramref name="most"/> at a time: those after <paramref name="last"/>, the last item
    /// given before, or the first where that is null.</summary>
    public Task<List<ChangesetChange>> ChangesAsync(int number, bool downloads, int most, ItemSpec? last, CancellationToken cancel) =>
        ListAsync(addresses.Fourth, "QueryChangesForChangeset", soap =>
        {
            soap.Number("changesetId", number);
            soap.Flag("generateDownloadUrls", downloads);
            soap.Number("pageSize", most);
            soap.Item("lastItem", last);
            soap.Flag("includeMergeSourceInfo", false);
        }, "Change", ChangesetChange.ReadAsync, cancel);

    public Task<List<ChangesetInfo>> HistoryAsync(WorkspaceName? workspace, HistoryQuery query, CancellationToken cancel) =>
        ListAsync(addresses.First, "QueryHistory", soap =>
        {
            Named(soap, workspace, "workspaceOwner");
            soap.Item("itemSpec", query.Item);
            soap.Version("versionItem", query.Version);
            soap.Text("user", query.User);
            soap.Version("versionFrom", query.From);
            soap.Version("versionTo", query.To);
            soap.Number("maxCount", query.Most);
            soap.Flag("includeFiles", query.Changes);
            soap.Flag("generateDownloadUrls", false);
            soap.Flag("slotMode", query.ByPath);
            soap.Flag("sortAscending", query.OldestFirst);
        }, "Changeset", ChangesetInfo.ReadAsync, cancel);

    public Task<List<ConflictInfo>> ConflictsAsync(WorkspaceName workspace, IReadOnlyList<ItemSpec>? items, CancellationToken cancel) =>
        ListAsync(addresses.First, "QueryConflicts", soap =>
        {
            Named(soap, workspace, "ownerName");
            if (items is not null)
            {
                soap.Items("items", items);
            }
        }, "Conflict", soap => ValueTask.FromResult(ConflictInfo.Read(soap)), cancel);

    /// <summary>The changes pending in a workspace, or in everyone's where that is null: each handed on as it comes, with
    /// what holds it. <paramref name="mine"/> is the workspace items on this machine are named by.</summary>
    public async Task<IReadOnlyList<ItemFailure>> PendingAsync(WorkspaceName? mine, WorkspaceName? held, IReadOnlyList<ItemSpec> items, bool downloads, Func<PendingSet, PendingChange, ValueTask> row, CancellationToken cancel) =>
        (await PassedOverAsync(addresses.Fifth, "QueryPendingSets", Asks.Reads, soap =>
        {
            soap.Text("localWorkspaceName", mine?.Name);
            soap.Text("localWorkspaceOwner", mine?.Owner);
            soap.Text("queryWorkspaceName", held?.Name);
            soap.Text("ownerName", held?.Owner);
            soap.Items("itemSpecs", items);
            soap.Flag("generateDownloadUrls", downloads);
        }, soap => soap.EachAsync("PendingSet", async set =>
        {
            SoapReader.Place here = set.Here();
            PendingSet holding = PendingSet.Read(set);
            while (await set.ChildAsync(here).ConfigureAwait(false))
            {
                if (set.Name == "PendingChanges")
                {
                    await set.EachAsync("PendingChange", change => change.HandAsync(row, holding, PendingChange.Read(change))).ConfigureAwait(false);
                }
            }
        }), cancel).ConfigureAwait(false)).Failures;

    /// <summary>Pends changes in a workspace: what it is to do on this machine for them handed on as it comes, and what was
    /// passed over given back. The server did it all before the first is handed on, whatever <paramref name="row"/> then
    /// throws.</summary>
    public Task<PendResult> PendAsync(WorkspaceName workspace, IReadOnlyList<ChangeRequest> changes, PendChangesOptions options, Func<GetOperation, ValueTask> row, CancellationToken cancel) =>
        PassedOverAsync(addresses.Fifth, "PendChanges", Asks.Changes, soap =>
        {
            Named(soap, workspace, "ownerName");
            soap.Each("changes", changes, change => Write(soap, change));
            soap.Number("pendChangesOptions", (int)options);
            soap.Number("supportedFeatures", options.HasFlag(PendChangesOptions.ForceCheckOutLocalVersion) ? Features & ~NewestOnCheckOut : Features);
        }, soap => OperationsAsync(soap, row), cancel);

    /// <summary>Undoes changes pending in a workspace, told as <see cref="PendAsync"/> tells it.</summary>
    public Task<PendResult> UndoAsync(WorkspaceName workspace, IReadOnlyList<ItemSpec> items, Func<GetOperation, ValueTask> row, CancellationToken cancel) =>
        PassedOverAsync(addresses.Fifth, "UndoPendingChanges", Asks.Changes, soap =>
        {
            Named(soap, workspace, "ownerName");
            soap.Items("items", items);
        }, soap => OperationsAsync(soap, row), cancel);

    /// <summary>What a workspace is to do on this machine to have the versions asked for: each handed on as it comes, with
    /// which request it answers. The server takes nothing for done until <see cref="HaveAsync"/> says so; it notes a
    /// conflict met, so one that is no preview changes something, before the first is handed on.</summary>
    /// <returns>Whether there may be more, as it gave the most it gives at once: a preview is cut there, and another Get
    /// brings the rest once the server was told of these. Asked for everything, it gives it all.</returns>
    public async Task<bool> GetAsync(WorkspaceName workspace, IReadOnlyList<GetRequest> requests, GetOptions options, Func<int, GetOperation, ValueTask> row, CancellationToken cancel)
    {
        int most = options.HasFlag(GetOptions.GetAll) ? 0 : MostOperations;
        int given = 0;
        await AskAsync(addresses.Fifth, "Get", options.HasFlag(GetOptions.Preview) ? Asks.Reads : Asks.Changes, soap =>
        {
            Named(soap, workspace, "ownerName");
            soap.Each("requests", requests, request =>
            {
                soap.Begin("GetRequest");
                soap.Item("ItemSpec", request.Item);
                soap.Version("VersionSpec", request.Version);
                soap.End();
            });
            soap.Number("maxResults", most);
            soap.Number("options", (int)options);
            soap.Number("maxClientPathLength", LongestPath);
        }, soap => NestedAsync(soap, "ArrayOfGetOperation", "GetOperation", GetOperation.ReadAsync, (at, operation) =>
        {
            given++;
            return row(at, operation);
        }), cancel, MostAnswer).ConfigureAwait(false);
        return most > 0 && given >= most;
    }

    /// <summary>Tells the server what a workspace now has; until it is told, it brings the same again.</summary>
    public Task HaveAsync(WorkspaceName workspace, IReadOnlyList<LocalVersionUpdate> updates, CancellationToken cancel) =>
        AskAsync(addresses.Fifth, "UpdateLocalVersion", Asks.Changes, soap =>
        {
            Named(soap, workspace, "ownerName");
            soap.Each("updates", updates, update =>
            {
                soap.Begin("ServerItemLocalVersionUpdate");
                soap.Kind("ServerItemLocalVersionUpdate");
                soap.Attribute("tlocal", update.Local is { } local ? LocalPaths.ToServer(local) : null);
                soap.Attribute("lver", update.Version);
                soap.Attribute("sitem", update.ServerItem);
                soap.Attribute("itemid", update.ItemId);
                soap.End();
            });
            soap.Number("maxClientPathLength", LongestPath);
        }, _ => ValueTask.CompletedTask, cancel);

    /// <summary>Checks in the changes pending on items, their contents sent before (<see cref="UploadAsync"/>): all of them
    /// or none, so with a conflict or an error among what is given back nothing was checked in, and no changeset is named.</summary>
    public async Task<(CheckinResult Made, List<ItemFailure> Conflicts, List<ItemFailure> Failures)> CheckInAsync(WorkspaceName workspace, IReadOnlyList<string> items, CheckinInfo info, CancellationToken cancel)
    {
        (CheckinResult? made, List<ItemFailure> conflicts, List<ItemFailure> failures) = (null, [], []);
        await AskAsync(addresses.Fifth, "CheckIn", Asks.Changes, soap =>
        {
            Named(soap, workspace, "ownerName");
            soap.Each("serverItems", items, item => soap.Text("string", item));
            Write(soap, info);
            soap.Number("checkinOptions", (int)info.Flags);
            soap.Flag("deferCheckIn", false);
            soap.Number("checkInTicket", 0);
            soap.Number("maxClientPathLength", LongestPath);
        }, async soap =>
        {
            switch (soap.Name)
            {
                case "CheckInResult":
                    made = await ResultAsync(soap).ConfigureAwait(false);
                    break;
                case "conflicts":
                    conflicts = await soap.ListAsync("Failure", ItemFailure.ReadAsync).ConfigureAwait(false);
                    break;
                case "failures":
                    failures = await soap.ListAsync("Failure", ItemFailure.ReadAsync).ConfigureAwait(false);
                    break;
            }
        }, cancel).ConfigureAwait(false);
        return made is null && conflicts.Count == 0 && !failures.Exists(failure => failure.Severity == SeverityType.Error) ? throw NotUnderstood(connection, "CheckIn", SoapReader.Without("CheckInResult"), Asks.Changes)
            : (made ?? new CheckinResult(null, default, [], []), conflicts, failures);
    }

    private static void Named(SoapWriter soap, WorkspaceName? workspace, string owner)
    {
        soap.Text("workspaceName", workspace?.Name);
        soap.Text(owner, workspace?.Owner);
    }

    private static void Which(SoapWriter soap, ItemQuery query)
    {
        soap.Text("deletedState", WireNames<DeletedState>.Of(query.Deleted));
        soap.Text("itemType", WireNames<ItemType>.Of(query.Type));
    }

    private static void Write(SoapWriter soap, ChangeRequest change)
    {
        soap.Begin("ChangeRequest");
        soap.Attribute("req", WireNames<RequestType>.Of(change.Request));
        soap.Attribute("did", change.DeletionId);
        soap.Attribute("enc", change.Encoding);
        soap.Attribute("type", WireNames<ItemType>.Of(change.Type));
        soap.Attribute("lock", WireNames<LockLevel>.Of(change.Lock));
        soap.Attribute("target", change.Target is { } target ? SoapWriter.PathOf(target) : null);
        soap.Attribute("targettype", WireNames<ItemType>.Of(change.TargetType));
        soap.Item("item", change.Item);
        soap.Version("vspec", change.Version);
        soap.End();
    }

    /// <summary>A check-in's own words. It says no date of its own, which only an administrator may.</summary>
    private static void Write(SoapWriter soap, CheckinInfo info)
    {
        soap.Begin("info");
        soap.Attribute("cset", -1);
        soap.Attribute("owner", info.Owner);
        soap.Text("Comment", info.Comment);
        if (info.Notes.Count > 0)
        {
            soap.Begin("CheckinNote");
            soap.Each("Values", info.Notes, note =>
            {
                soap.Begin("CheckinNoteFieldValue");
                soap.Attribute("name", note.Name);
                soap.Attribute("val", note.Value);
                soap.End();
            });
            soap.End();
        }
        if (info.PolicyOverride is { } passed)
        {
            soap.Begin("PolicyOverride");
            soap.Text("Comment", passed.Comment);
            soap.Each("PolicyFailures", passed.Failures, failure =>
            {
                soap.Begin("PolicyFailureInfo");
                soap.Text("PolicyName", failure.Policy);
                soap.Text("Message", failure.Said);
                soap.End();
            });
            soap.End();
        }
        soap.End();
        soap.Begin("checkinNotificationInfo");
        soap.Each("WorkItemInfo", info.WorkItems, item =>
        {
            soap.Begin("CheckinNotificationWorkItemInfo");
            soap.Number("Id", item.Id);
            soap.Text("CheckinAction", WireNames<CheckinWorkItemAction>.Of(item.Action));
            soap.End();
        });
        soap.End();
    }

    /// <summary>What a check-in made, or null where the answer names no changeset, not even the 0 it names for none made.</summary>
    private static async ValueTask<CheckinResult?> ResultAsync(SoapReader soap)
    {
        SoapReader.Place here = soap.Here();
        (int changeset, DateTimeOffset date, IReadOnlyList<string> undone, IReadOnlyList<GetOperation> updates) = (-1, default, [], []);
        while (soap.NextAttribute())
        {
            changeset = soap.Name == "cset" ? soap.Number() : changeset;
            date = soap.Name == "date" ? soap.Moment() : date;
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "UndoneServerItems")
            {
                undone = await soap.ListAsync("string", each => each.TextAsync()).ConfigureAwait(false);
            }
            else if (soap.Name == "LocalVersionUpdates")
            {
                updates = await soap.ListAsync("GetOperation", GetOperation.ReadAsync).ConfigureAwait(false);
            }
        }
        return changeset < 0 ? null : new CheckinResult(changeset == 0 ? null : changeset, date, undone, updates);
    }

    private static ValueTask OperationsAsync(SoapReader soap, Func<GetOperation, ValueTask> row) =>
        soap.EachAsync("GetOperation", async each => await each.HandAsync(static (handed, one) => handed(one), row, await GetOperation.ReadAsync(each).ConfigureAwait(false)).ConfigureAwait(false));

    /// <summary>Hands on the rows of a list of lists, each with its list's place.</summary>
    private static async ValueTask NestedAsync<T>(SoapReader soap, string list, string item, Func<SoapReader, ValueTask<T>> read, Func<int, T, ValueTask> row)
    {
        int at = 0;
        await soap.EachAsync(list, async each =>
        {
            await each.EachAsync(item, async one => await one.HandAsync(row, at, await read(one).ConfigureAwait(false)).ConfigureAwait(false)).ConfigureAwait(false);
            at++;
        }).ConfigureAwait(false);
    }

    private async Task<List<T>> ListAsync<T>(Uri service, string operation, Action<SoapWriter> writing, string item, Func<SoapReader, ValueTask<T>> read, CancellationToken cancel)
    {
        List<T> rows = [];
        await AskAsync(service, operation, Asks.Reads, writing, async soap => rows = await soap.ListAsync(item, read).ConfigureAwait(false), cancel).ConfigureAwait(false);
        return rows;
    }

    private Task SetsAsync(Uri service, string operation, Action<SoapWriter> writing, string set, string item, Func<int, VersionedItem, ValueTask> row, CancellationToken cancel) =>
        AskAsync(service, operation, Asks.Reads, writing, async soap =>
        {
            int at = 0;
            await soap.EachAsync(set, async each =>
            {
                await each.EachAsync("Items", items => items.EachAsync(item, one => one.HandAsync(row, at, VersionedItem.Read(one)))).ConfigureAwait(false);
                at++;
            }).ConfigureAwait(false);
        }, cancel, MostAnswer);

    /// <summary>Asks an operation that does what it can and says what it passed over, given back once the rest is taken.</summary>
    private async Task<PendResult> PassedOverAsync(Uri service, string operation, Asks asks, Action<SoapWriter> writing, Func<SoapReader, ValueTask> taking, CancellationToken cancel)
    {
        (List<ItemFailure> failures, bool folders) = ([], false);
        await AskAsync(service, operation, asks, soap =>
        {
            writing(soap);
            soap.Number("maxClientPathLength", LongestPath);
        }, async soap =>
        {
            if (soap.Name == "failures")
            {
                failures = await soap.ListAsync("Failure", ItemFailure.ReadAsync).ConfigureAwait(false);
            }
            else if (soap.Name == "changePendedFlags")
            {
                folders = (await soap.NumberAsync().ConfigureAwait(false) & FoldersUpdated) != 0;
            }
            else if (soap.Name == operation + "Result")
            {
                await taking(soap).ConfigureAwait(false);
            }
        }, cancel, MostAnswer).ConfigureAwait(false);
        return new PendResult(failures, folders);
    }
}
