using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>What is asked of the items and their history.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>GetItemsOptions in TEE: the addresses of files, unsorted, whether each is a branch, the sources of renames,
    /// what was deleted with a folder.</summary>
    private const int WithFiles = 1, Unsorted = 2, WithBranches = 4, WithRenamed = 8, WithRecursiveDeletes = 32;

    private XElement QueryItems(XElement asked)
    {
        NoFilters(asked);
        StandInWorkspace? workspace = WorkspaceIfNamed(asked);
        int given = ItemOptions(asked);
        Func<StandInItem, StandInRevision?> version = VersionOf(asked.Element(Space + "version"));
        bool withUrls = Flag(asked, "generateDownloadUrls");
        return table.Answer("Repository v4.0", "QueryItems", ("QueryItemsResult", Rows(asked, "items").Select(Spec).Select(spec =>
        {
            StandInSpec server = spec.IsServer ? spec : Mapped(workspace, spec);
            IEnumerable<(StandInItem Item, StandInRevision At)> found = items.Values.Select(item => (Item: item, At: version(item)!))
                .Where(one => one.At is not null && server.Matches(one.At.Path) && Wanted(asked, server, one.Item, one.At, (given & WithRecursiveDeletes) != 0))
                .OrderBy(one => one.At.Path, StandInPaths.TopDown);
            return Row("ItemSet", ("QueryPath", spec.Path), ("Pattern", spec.Pattern), ("Items", found.Select(one => Row(one.Item, one.At, withUrls))));
        })));
    }

    /// <summary>The options of a query of items. TEE says no more of the sources of renames than that they are included, so
    /// they are taken only while nothing was ever renamed.</summary>
    private int ItemOptions(XElement asked)
    {
        int given = Options(asked, "options", WithFiles | Unsorted | WithBranches | WithRenamed | WithRecursiveDeletes);
        return (given & WithRenamed) == 0 || !items.Values.Any(item => item.Revisions.Any(revision => revision.From is not null))
            ? given
            : throw new NotModelledException($"{asked.Name.LocalName} with the sources of renames, where something was renamed");
    }

    /// <summary>Whether an item is of the type, and deleted or not, as a query wants it.</summary>
    private static bool Wanted(XElement asked, StandInSpec spec, StandInItem item, StandInRevision at, bool withRecursiveDeletes)
    {
        string type = Str(asked, "itemType")!;
        bool isDeleted = at.DeletionId != 0;
        return (type == "Any" || type == item.Type)
            && (spec.DeletionId != 0 ? at.DeletionId == spec.DeletionId : Str(asked, "deletedState") switch
            {
                "NonDeleted" => !isDeleted,
                "Deleted" => isDeleted && (withRecursiveDeletes || !at.ByParent),
                _ => !isDeleted || withRecursiveDeletes || !at.ByParent,
            });
    }

    private XElement Row(StandInItem item, StandInRevision at, bool withUrls) => Row("Item", [.. Members(item, at, withUrls), ("item", at.Path)]);

    private (string Name, object? Value)[] Members(StandInItem item, StandInRevision at, bool withUrls) =>
    [
        ("cs", at.Changeset), ("date", DateOf(at.Changeset)), ("did", at.DeletionId), ("enc", at.Encoding), ("type", item.Type), ("itemid", item.Id),
        ("hash", at.Content?.Hash), ("len", at.Content?.Bytes.LongLength ?? 0), ("durl", withUrls && at.DeletionId == 0 ? DownloadUrl(at.Content) : null),
    ];

    private XElement QueryItemsExtended(XElement asked)
    {
        NoFilters(asked);
        StandInWorkspace workspace = Modelled(asked);
        int given = ItemOptions(asked);
        Dictionary<int, StandInSeen> seen = workspace.Seen().ToDictionary(one => one.Item.Id);
        return table.Answer("Repository v4.0", "QueryItemsExtended", ("QueryItemsExtendedResult", Rows(asked, "items").Select(Spec).Select(spec =>
        {
            IEnumerable<(string Path, XElement Row)> found = items.Values
                .Select(item => (Item: item, Seen: seen.GetValueOrDefault(item.Id), Target: seen.GetValueOrDefault(item.Id)?.Pend is { IsRenamed: true } pend ? pend.Target : workspace.TargetOf(item.Latest.Path)))
                .Where(one => Meant(spec, [one.Target, one.Item.Latest.Path], [one.Seen?.Local, workspace.LocalFor(one.Target)])
                    && Wanted(asked, spec, one.Item, one.Item.Latest, (given & WithRecursiveDeletes) != 0))
                .Select(one => (one.Target, Extended(one.Item, one.Seen, one.Target)));
            IEnumerable<(string Path, XElement Row)> added = seen.Values
                .Where(one => one.Row is null && Meant(spec, [one.Target], [one.Local]) && (Str(asked, "itemType") is "Any" || Str(asked, "itemType") == one.Item.Type))
                .Select(one => (one.Target, Extended(one.Item, one, one.Target)));
            return new XElement(Space + "ArrayOfExtendedItem", found.Concat(added).OrderBy(one => one.Path, StandInPaths.TopDown).Select(one => one.Row));
        })));

        XElement Extended(StandInItem item, StandInSeen? has, string target)
        {
            StandInRevision? latest = item.Revisions.LastOrDefault();
            (StandInWorkspace Of, StandInPend Pend)[] pending = [.. workspaces.SelectMany(of => of.Pends.Where(pend => pend.Item == item).Select(pend => (of, pend)))];
            (StandInWorkspace Of, StandInPend Pend) locks = pending.FirstOrDefault(one => one.Pend.Lock != "None");
            return Row("ExtendedItem", ("lver", has is { IsHeld: true } ? has.Row!.Version : 0), ("did", latest?.DeletionId ?? 0), ("latest", latest?.Changeset ?? 0), ("type", item.Type),
                ("enc", has?.Pend?.Encoding ?? latest?.Encoding ?? Unchanged), ("itemid", item.Id), ("local", has?.Local), ("titem", target), ("sitem", latest?.Path ?? target),
                ("chg", Named(has?.Pend?.Types ?? 0)), ("chgEx", has?.Pend?.Types ?? 0), ("ochg", pending.Any(one => one.Of != workspace)), ("lock", locks.Pend?.Lock ?? "None"),
                ("lowner", locks.Of?.Owner), ("lownerdisp", locks.Of is null ? null : Display(locks.Of.Owner)), ("date", latest is null ? null : DateOf(latest.Changeset)));
        }
    }

    /// <summary>What a workspace holds, added and deleted items too: TEE fills a local workspace's table from it, where an
    /// item is gone whose changes around it, its own among them, are a deletion.</summary>
    private XElement QueryWorkspaceItems(XElement asked)
    {
        StandInWorkspace workspace = Workspace(asked);
        int given = Options(asked, "options", WithFiles | Unsorted | WithBranches | WithRecursiveDeletes);
        bool withUrls = Flag(asked, "generateDownloadUrls");
        string type = Str(asked, "itemType")!;
        string state = Str(asked, "deletedState")!;
        StandInPendIndex pending = new(workspace.Pends);
        return table.Answer("Repository v4.0", "QueryWorkspaceItems", ("QueryWorkspaceItemsResult", Rows(asked, "items").Select(Spec).Select(spec => Row("WorkspaceItemSet",
            ("QueryPath", spec.Path), ("Pattern", spec.Pattern), ("Items", workspace.Seen().Where(one => Meant(spec, [one.Target], [one.Local ?? workspace.LocalFor(one.Target)])
                && (type == "Any" || type == one.Item.Type) && state == (state == "Any" ? state : one.IsDeleted ? "Deleted" : "NonDeleted")
                && (!one.IsDeleted || one.Pend is not null || (given & WithRecursiveDeletes) != 0) && (workspace.ListsWhatIsGone || one.IsDeleted || one.Local is not null)).Select(Told))))));

        XElement Told(StandInSeen one)
        {
            (string Name, object? Value)[] members = one.Row is { } row
                ? Members(one.Item, row.Revision, withUrls)
                : [("type", one.Item.Type), ("itemid", one.Item.Id), ("enc", one.Pend!.Encoding), ("date", one.Pend.Date)];
            int around = (pending.Around(one.Target) | (one.Pend?.Types ?? 0)) & (Renamed | Deleted);
            return Row("WorkspaceItem", [.. members, ("item", one.Target), ("li", one.Local), ("ct", one.Pend?.Types ?? 0), ("rct", around), ("csi", one.Source)]);
        }
    }

    private StandInChangeset Numbered(int number) =>
        number >= 1 && number <= changesets.Count ? changesets[number - 1] : throw new NotModelledException($"the changeset {number} of {changesets.Count}");

    private XElement QueryChangesetExtended(XElement asked)
    {
        NoFilters(asked);
        StandInChangeset changeset = Numbered(Int(asked, "changesetId"));
        return table.Answer("Repository v4.0", "QueryChangesetExtended", ("QueryChangesetExtendedResult",
            Row(changeset, Flag(asked, "includeChanges") ? Made(changeset.Number) : [], Flag(asked, "generateDownloadUrls"))));
    }

    private XElement QueryChangesForChangeset(XElement asked)
    {
        NoFilters(asked);
        int size = Int(asked, "pageSize");
        if (size < 1)
        {
            throw new NotModelledException($"a page of {size} changes");
        }
        string? last = asked.Element(Space + "lastItem") is { } item ? Spec(item).Path : null;
        bool withUrls = Flag(asked, "generateDownloadUrls");
        return table.Answer("Repository v4.0", "QueryChangesForChangeset", ("QueryChangesForChangesetResult", Made(Numbered(Int(asked, "changesetId")).Number)
            .Where(made => last is null || StandInPaths.TopDown.Compare(made.Revision.Path, last) > 0).Take(size)
            .Select(made => Row(made.Item, made.Revision, withUrls, Flag(asked, "includeMergeSourceInfo")))));
    }

    private XElement Row(StandInChangeset changeset, IEnumerable<(StandInItem Item, StandInRevision Revision)> made, bool withUrls) => Row("Changeset",
        ("cmtr", changeset.Committer), ("cmtrdisp", Display(changeset.Committer)), ("date", changeset.Date), ("cset", changeset.Number), ("owner", changeset.Owner),
        ("ownerdisp", Display(changeset.Owner)), ("Comment", changeset.Comment), ("CheckinNote", Row("CheckinNote", ("Values",
            changeset.Notes.Select(note => Row("CheckinNoteFieldValue", ("name", note.Key), ("val", note.Value)))))),
        ("PolicyOverride", Row("PolicyOverrideInfo", ("Comment", changeset.PolicyOverride), ("PolicyFailures",
            changeset.PolicyFailures.Select(failure => Row("PolicyFailureInfo", ("PolicyName", failure.Policy), ("Message", failure.Message)))))),
        ("Changes", made.Select(one => Row(one.Item, one.Revision, withUrls, withSources: false))));

    /// <summary>A change checked in. A rename is told at its new path alone, with the old one as its source where sources are
    /// asked for.</summary>
    private XElement Row(StandInItem item, StandInRevision revision, bool withUrls, bool withSources)
    {
        XElement[] sources = withSources && revision.From is { } from
            ? [Row("MergeSource", ("s", from), ("vf", item.At(revision.Changeset - 1)!.Changeset), ("vt", item.At(revision.Changeset - 1)!.Changeset), ("r", true))]
            : [];
        return Row("Change", ("type", Named(revision.Types)), ("typeEx", revision.Types), ("Item", Row(item, revision, withUrls)), ("MergeSources", sources));
    }

    private XElement QueryHistory(XElement asked)
    {
        StandInWorkspace? workspace = WorkspaceIfNamed(asked);
        StandInSpec given = Spec(asked.Element(Space + "itemSpec") ?? throw new MalformedException("a history without its item"));
        StandInSpec spec = given.IsServer ? given : Mapped(workspace, given);
        XElement? versionSpec = asked.Element(Space + "versionItem");
        Func<StandInItem, StandInRevision?> version = VersionOf(versionSpec);
        int newest = Said(versionSpec!) == "WorkspaceVersionSpec" ? changesets.Count : NumberOf(versionSpec!);
        int most = Int(asked, "maxCount") is var count and > 0 ? count : throw new MalformedException("a history of no changesets");
        int from = asked.Element(Space + "versionFrom") is { } first ? First(first) : 1;
        int to = Math.Min(newest, asked.Element(Space + "versionTo") is { } last ? NumberOf(last) : newest);
        string? user = Str(asked, "user");
        bool isBySlot = Flag(asked, "slotMode") || spec.Recursion != "None" || spec.Pattern is not null;
        HashSet<StandInItem> followed = [.. items.Values.Where(item => version(item) is { } at && spec.Matches(at.Path) && at.DeletionId == spec.DeletionId)];
        IEnumerable<(StandInChangeset Changeset, (StandInItem Item, StandInRevision Revision)[] Made)> found = changesets
            .Where(changeset => changeset.Number >= from && changeset.Number <= to && (string.IsNullOrEmpty(user) || IsPerson(user, changeset.Owner)))
            .Select(changeset => (changeset, Made(changeset.Number).Where(made => followed.Contains(made.Item)
                || isBySlot && (spec.Matches(made.Revision.Path) || made.Revision.From is { } old && spec.Matches(old))).ToArray()))
            .Where(one => one.Item2.Length > 0);
        bool ascending = Flag(asked, "sortAscending");
        return table.Answer("Repository v1.0", "QueryHistory", ("QueryHistoryResult", (ascending ? found : found.Reverse()).Take(most)
            .Select(one => Row(one.Changeset, Flag(asked, "includeFiles") ? one.Made : [], Flag(asked, "generateDownloadUrls")))));
    }

    /// <summary>The oldest changeset a version means as the start of a range: for a date the first one made since.</summary>
    private int First(XElement spec)
    {
        int number = Said(spec) == "DateVersionSpec" && At(spec, "date") is { } date
            ? changesets.FindIndex(changeset => changeset.Date >= Date(date)) + 1
            : NumberOf(spec);
        return number == 0 ? changesets.Count + 1 : number;
    }
}
