using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Fetching: what a workspace gets, what its client says it did, and the conflicts found on the way.</summary>
public sealed partial class StandInTfvc
{
    private int nextConflict;

    /// <summary>The changeset a version names, and for a workspace's version which of its own it holds.</summary>
    private Func<StandInItem, StandInRevision?> VersionOf(XElement? spec)
    {
        if (spec is null)
        {
            throw new MalformedException("no version where TEE always gives one");
        }
        if (Said(spec) == "WorkspaceVersionSpec")
        {
            StandInWorkspace of = Workspace(At(spec, "name"), At(spec, "owner"));
            return item => of.Rows.TryGetValue(item.Id, out StandInHeldRow? row) ? row.Revision : null;
        }
        int number = NumberOf(spec);
        return item => item.At(number);
    }

    private static string? Said(XElement spec) => spec.Attribute(TfvcTable.Instance + "type")?.Value.Split(':')[^1];

    /// <summary>The newest changeset a version means: for a date the last one made by then.</summary>
    private int NumberOf(XElement spec)
    {
        switch (Said(spec))
        {
            case "LatestVersionSpec":
                return changesets.Count;
            case "ChangesetVersionSpec":
                int number = Number(At(spec, "cs")!);
                return number >= 1 && number <= changesets.Count ? number : throw new NotModelledException($"the changeset {number} of {changesets.Count}");
            case "DateVersionSpec":
                DateTimeOffset date = Date(At(spec, "date") ?? throw new MalformedException("a date's version without its date"));
                return changesets.FindLastIndex(changeset => changeset.Date <= date) + 1;
            default:
                throw new NotModelledException($"the version {Said(spec)}");
        }
    }

    private XElement Get(XElement asked)
    {
        const int Overwrite = 1, All = 2, Preview = 4, NoAutoResolve = 16;
        NoFilters(asked);
        StandInWorkspace workspace = Modelled(asked);
        int given = Options(asked, "options", Overwrite | All | Preview | NoAutoResolve);
        int left = Int(asked, "maxResults") is var most and > 0 ? most : int.MaxValue;
        if (left < int.MaxValue && (given & All) != 0)
        {
            throw new MalformedException("a Get of everything in parts, which TEE never asks for: its parts would never end");
        }
        List<XElement> results = [];
        foreach (XElement request in Rows(asked, "requests"))
        {
            StandInSpec? spec = request.Element(Space + "ItemSpec") is { } row ? Spec(row) : null;
            Move[] moves = [.. Gotten(workspace, spec, VersionOf(request.Element(Space + "VersionSpec")), (given & All) != 0, (given & Preview) == 0).Take(left)];
            left -= moves.Length;
            results.Add(new XElement(Space + "ArrayOfGetOperation", moves.Select(Operation)));
        }
        return table.Answer("Repository v5.0", "Get", ("GetResult", results));
    }

    /// <summary>What a workspace is told to do to hold items at a version: what goes first, from the deepest, then what comes.</summary>
    private IEnumerable<Move> Gotten(StandInWorkspace workspace, StandInSpec? spec, Func<StandInItem, StandInRevision?> version, bool all, bool keepsConflicts)
    {
        Dictionary<int, StandInSeen> seen = workspace.Seen().ToDictionary(one => one.Item.Id);
        List<Move> moves = [];
        if (workspace.Pends.Find(pend => pend.IsAdded && !string.Equals(pend.Local, workspace.LocalFor(pend.Target), StringComparison.OrdinalIgnoreCase) && (spec is null || Meant(spec, [pend.Target], [pend.Local]))) is { } moved)
        {
            throw new NotModelledException($"a Get of {moved.Target}, an add that stands at {moved.Local ?? "no place"} and not where it is mapped");
        }
        foreach (StandInItem item in items.Values)
        {
            StandInSeen? has = seen.GetValueOrDefault(item.Id);
            StandInRevision? to = version(item);
            StandInRevision? there = to is { DeletionId: 0 } ? to : null;
            string? target = there is null ? null : has?.Pend is { IsRenamed: true } pend ? pend.Target : workspace.TargetOf(there.Path);
            string? local = target is null ? null : workspace.LocalFor(target);
            if (has is null && local is null || spec is not null && !Meant(spec, [target, there?.Path, has?.Target, has?.Source], [local, has?.Local]))
            {
                continue;
            }
            if (has is null)
            {
                StandInPend? taken = workspace.Pends.FirstOrDefault(other => other.IsAdded && StandInPaths.Same(other.Target, target!));
                if (taken is not null)
                {
                    Conflict(workspace, taken, item, there!, isNamespace: true, "Get", keepsConflicts);
                }
                moves.Add(new Move(item, there, target!) { To = local, Taken = taken, IsInConflict = taken is not null, TheirTypes = there!.Types });
                continue;
            }
            StandInHeldRow row = has.Row!;
            bool isSame = to is not null && to.Changeset == row.Version;
            if (has.Pend is { Types: not Locked } changed && !isSame)
            {
                moves.Add(Conflicted(workspace, has, changed, to, keepsConflicts));
                continue;
            }
            if (has.IsDeleted && (all || !isSame))
            {
                throw new NotModelledException($"a Get of {row.Path} newer or again, which is pending its deletion");
            }
            bool isInPlace = string.Equals(local, has.Local, StringComparison.OrdinalIgnoreCase);
            if (has.Pend is { Types: not Locked, IsDeleted: false } && !isInPlace)
            {
                throw new NotModelledException($"a Get of {has.Target}, with a change pending, that stands at {has.Local ?? "no place"} and not where it is mapped");
            }
            if (has.IsDeleted || isSame && isInPlace && (!all || local is null))
            {
                continue;
            }
            moves.Add(new Move(item, to, target ?? to?.Path ?? row.Path) { From = has.Local, To = local, Held = has.IsHeld ? row.Version : 0, Pend = has.Pend });
        }
        return moves.Where(move => move.To is null).OrderByDescending(move => move.Target, StandInPaths.TopDown)
            .Concat(moves.Where(move => move.To is not null).OrderBy(move => move.Target, StandInPaths.TopDown));
    }

    /// <summary>A pending change's item that has a newer version: by TEE's ConflictCategory a conflict where either side
    /// edited or deleted it. What comes of a rename alone it doesn't tell.</summary>
    private Move Conflicted(StandInWorkspace workspace, StandInSeen has, StandInPend pend, StandInRevision? to, bool keepsConflicts)
    {
        StandInRevision theirs = to ?? throw new NotModelledException($"a Get of {has.Target} before it was made, with a change pending");
        if (theirs.Changeset < pend.Version || (pend.Types & (Edited | Deleted)) == 0 && theirs.DeletionId == 0)
        {
            throw new NotModelledException($"a Get of {has.Target} at {theirs.Changeset} with {Named(pend.Types)} pending on {pend.Version}");
        }
        Conflict(workspace, pend, has.Item, theirs, isNamespace: false, "Get", keepsConflicts);
        return new Move(has.Item, theirs, has.Target) { From = has.Local, To = has.Local, Held = has.Row!.Version, Pend = pend, IsInConflict = true, TheirTypes = has.Item.Done(pend.Version, theirs) };
    }

    /// <summary>Whether a request means an item by any of its paths: where it is checked in, where a pending change puts it,
    /// where it stands or would stand locally.</summary>
    private static bool Meant(StandInSpec spec, string?[] serverPaths, string?[] localPaths) =>
        (spec.IsServer ? serverPaths : localPaths).Any(path => path is not null && spec.Matches(path));

    private void Conflict(StandInWorkspace workspace, StandInPend pend, StandInItem theirItem, StandInRevision theirs, bool isNamespace, string type, bool isKept)
    {
        if (isKept)
        {
            StandInConflictRow? known = workspace.ConflictRows.Find(conflict => conflict.Pend == pend);
            workspace.ConflictRows.Remove(known!);
            workspace.ConflictRows.Add(new StandInConflictRow(known?.Id ?? ++nextConflict, type, pend, theirItem, theirs, isNamespace));
        }
    }

    /// <summary>What a client says it did: each item it holds now, where and at which version, or no more.</summary>
    private XElement UpdateLocalVersion(XElement asked)
    {
        StandInWorkspace workspace = Workspace(asked);
        foreach (XElement update in Rows(asked, "updates"))
        {
            string path = At(update, "sitem") ?? string.Empty;
            string? local = At(update, "tlocal");
            if (!StandInPaths.IsServer(path) || !StandInPaths.Written(path) || local is not null && (StandInPaths.IsServer(local) || !StandInPaths.Written(local)))
            {
                throw new MalformedException($"a version updated of \"{path}\" at \"{local}\", which TEE doesn't write");
            }
            int version = Number(At(update, "lver")!);
            if (version == 0 && workspace.EverAdded.Contains(path))
            {
                // An add has no version yet. TEE says where one stands too whose undo took it back with a folder.
                if (workspace.Pends.Find(pend => pend.IsAdded && StandInPaths.Same(pend.Target, path)) is { } added)
                {
                    added.Local = local;
                }
                continue;
            }
            StandInItem item = Said(workspace, path, version, isGone: local is null);
            if (Number(At(update, "itemid") ?? "0") is var id and not 0 && id != item.Id)
            {
                throw new MalformedException($"a version updated of {path} as the item {id}, which is {item.Id}");
            }
            if (local is null)
            {
                workspace.Rows.Remove(item.Id);
                continue;
            }
            foreach (StandInHeldRow other in workspace.Rows.Values.Where(row => row.Item != item && StandInPaths.Same(row.Local, local)).ToArray())
            {
                workspace.Rows.Remove(other.Item.Id);
            }
            workspace.Rows[item.Id] = new StandInHeldRow(item, version, local);
        }
        return table.Answer("Repository v5.0", "UpdateLocalVersion");
    }

    /// <summary>The item a client means by a server path and a version, all TEE says of one: held, what is there at just
    /// that version; gone, what it held by any of its paths, as TEE says then the old version or the new.</summary>
    private StandInItem Said(StandInWorkspace workspace, string path, int version, bool isGone)
    {
        return items.Values.Where(item => isGone ? item.Revisions.Exists(revision => StandInPaths.Same(revision.Path, path)) : IsThere(item))
            .MaxBy(item => !workspace.Rows.TryGetValue(item.Id, out StandInHeldRow? row) ? 0 : IsThere(item) ? 3 : row.Version == version ? 2 : 1)
                ?? throw new MalformedException($"a version updated of {path} at {version}, which was never there");

        bool IsThere(StandInItem item) => item.Revisions.Exists(revision => revision.Changeset == version && StandInPaths.Same(revision.Path, path) && (isGone || revision.DeletionId == 0));
    }

    /// <summary>Holds what a workspace maps under a path as a changeset left it, for a test that starts from there.</summary>
    internal bool SetHeld(StandInWorkspace workspace, string serverPath, int version)
    {
        StandInPendIndex pending = new(workspace.Pends);
        foreach (StandInItem item in items.Values.Where(item => StandInPaths.Under((item.At(version) ?? item.Latest).Path, serverPath)))
        {
            Hold(workspace, pending, item, version);
        }
        return true;
    }

    /// <summary>Holds one item as a changeset left it; no more where it wasn't there then, or stands nowhere.</summary>
    private static void Hold(StandInWorkspace workspace, StandInPendIndex pending, StandInItem item, int version)
    {
        if (item.At(version) is { DeletionId: 0 } at && workspace.LocalFor(pending.TargetOf(at.Path)) is { } local)
        {
            workspace.Rows[item.Id] = new StandInHeldRow(item, at.Changeset, local);
        }
        else
        {
            workspace.Rows.Remove(item.Id);
        }
    }

    private XElement QueryConflicts(XElement asked)
    {
        StandInWorkspace workspace = Workspace(asked);
        StandInSpec[] specs = [.. Rows(asked, "items").Select(Spec)];
        return table.Answer("Repository v1.0", "QueryConflicts", ("QueryConflictsResult", workspace.ConflictRows
            .Where(conflict => specs.Length == 0 || specs.Any(spec => Meant(spec, [conflict.Pend.Target, conflict.Pend.Source, conflict.Theirs.Path], [conflict.Pend.Local])))
            .Select(Row)));
    }

    private XElement Row(StandInConflictRow conflict)
    {
        StandInPend pend = conflict.Pend;
        // Two items that want one path have no version in common.
        StandInRevision? common = conflict.IsNamespace ? null : pend.Base;
        int done = conflict.IsNamespace ? conflict.Theirs.Types : conflict.TheirItem.Done(pend.Version, conflict.Theirs);
        return Row("Conflict", ("cid", conflict.Id), ("pcid", pend.Id), ("ychg", Named(pend.Types)), ("ychgEx", pend.Types), ("ysitem", pend.Target), ("ysitemsrc", pend.Source),
            ("yenc", pend.Encoding), ("yprop", 0), ("ytype", pend.Item.Type), ("yver", pend.Version), ("yitemid", pend.Item.Id), ("ydid", 0), ("ylchg", Named(pend.Types)),
            ("ylchgEx", pend.Types), ("ylmver", 0), ("bsitem", common?.Path), ("benc", common?.Encoding ?? Unchanged), ("bprop", 0), ("bitemid", common is null ? 0 : pend.Item.Id),
            ("bver", common?.Changeset ?? 0), ("bhash", common?.Content?.Hash), ("bdid", 0), ("btype", common is null ? "Any" : pend.Item.Type), ("bchg", Named(done)), ("bchgEx", done), ("titemid", conflict.TheirItem.Id),
            ("tver", conflict.Theirs.Changeset), ("tsitem", conflict.Theirs.Path), ("tenc", conflict.Theirs.Encoding), ("tprop", 0), ("thash", conflict.Theirs.Content?.Hash),
            ("tdid", conflict.Theirs.DeletionId), ("ttype", conflict.TheirItem.Type), ("tlmver", 0), ("tverf", 0), ("tctyp", done), ("isc", false), ("srclitem", pend.Local),
            ("tgtlitem", pend.Local), ("ctype", conflict.Type), ("reason", 0), ("isnamecflict", conflict.IsNamespace), ("isforced", false), ("isresolved", false),
            ("bdurl", DownloadUrl(common?.Content)), ("tdurl", DownloadUrl(conflict.Theirs.DeletionId == 0 ? conflict.Theirs.Content : null)), ("ydurl", DownloadUrl(pend.Uploaded)));
    }

    private XElement Operation(Move move)
    {
        string source = move.Source ?? move.Revision?.Path ?? move.Target;
        return Row("GetOperation", ("type", move.Item.Type), ("itemid", move.Item.Id), ("slocal", move.From), ("tlocal", move.To), ("titem", move.Target),
            // TEE reads a slash as the target's own path; a new name in case alone is another.
            ("sitem", source == move.Target ? "/" : source), ("sver", move.Revision?.Changeset ?? 0), ("lver", move.Held), ("did", move.Revision?.DeletionId ?? 0),
            ("chgEx", move.Types), ("chg", Named(move.Types)), ("lock", move.Pend?.Lock ?? "None"), ("il", move.Item.Revisions.Count == 0 || move.Revision == move.Item.Latest),
            ("pcid", move.Pend?.Id ?? 0), ("cnflct", move.IsInConflict), ("cnflctchg", move.IsInConflict ? Named(move.TheirTypes) : null),
            ("cnflctchgEx", move.IsInConflict ? move.TheirTypes : null), ("cnflctitemid", move.IsInConflict ? (move.Taken?.Item ?? move.Item).Id : 0), ("nmscnflct", move.Taken is null ? 2 : 1),
            ("durl", move.Revision is { DeletionId: 0 } ? DownloadUrl(move.Revision.Content) : null), ("enc", move.Encoding ?? move.Revision?.Encoding ?? Unchanged),
            ("vsd", move.Revision is null ? null : DateOf(move.Revision.Changeset)), ("HashValue", move.Revision?.Content?.Hash));
    }

    /// <summary>What a client is told to do with one item: a GetOperation.</summary>
    /// <param name="Revision">The version it comes to; null for one never checked in.</param>
    /// <param name="Target">Its server path with the pending changes done.</param>
    private sealed record Move(StandInItem Item, StandInRevision? Revision, string Target)
    {
        /// <summary>Its server path before; null for the version's own.</summary>
        public string? Source { get; init; }

        /// <summary>Where it stands now; null where it doesn't.</summary>
        public string? From { get; init; }

        /// <summary>Where it is to stand; null where it is to go.</summary>
        public string? To { get; init; }

        /// <summary>The version held; 0 for none.</summary>
        public int Held { get; init; }

        public StandInPend? Pend { get; init; }

        /// <summary>The kinds of the change it is for: the pending one's own, unless said otherwise.</summary>
        public int Types
        {
            get => field == 0 ? Pend?.Types ?? 0 : field;
            init;
        }

        public int? Encoding { get; init; }

        public bool IsInConflict { get; init; }

        /// <summary>The pending add that has the path already; null in any other conflict.</summary>
        public StandInPend? Taken { get; init; }

        public int TheirTypes { get; init; }
    }
}
