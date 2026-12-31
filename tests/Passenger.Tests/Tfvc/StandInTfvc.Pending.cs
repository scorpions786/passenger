using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Pending changes: made, asked for and undone. What each is refused for is read from TEE's own version of the
/// server for local workspaces (LocalDataAccessLayer), the only place it tells the rules.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>ChangePendedFlags in TEE: nothing about the workspace's folders changed.</summary>
    private const int NoFoldersChanged = 1;

    private int nextPend = 100;

    private XElement PendChanges(XElement asked)
    {
        const int LatestOnCheckOut = 1, Silent = 2, AsHeld = 4, SuppressNotFound = 8, MissingAsFiles = 16;
        NoFilters(asked);
        StandInWorkspace workspace = Workspace(asked);
        int given = Options(asked, "pendChangesOptions", LatestOnCheckOut | Silent | AsHeld | SuppressNotFound | MissingAsFiles);
        List<Move> moves = [];
        List<XElement> failures = [];
        foreach (XElement change in Rows(asked, "changes"))
        {
            string kind = At(change, "req") ?? "None";
            StandInSpec spec = Spec(change.Element(Space + "item") ?? throw new MalformedException("a change without its item"));
            try
            {
                moves.AddRange(kind switch
                {
                    "Add" => [Adding(workspace, spec, change, (given & MissingAsFiles) != 0, Int(asked, "maxClientPathLength"))],
                    "Edit" => Each(workspace, spec, kind, failures, seen => Editing(workspace, seen, spec, change, (given & LatestOnCheckOut) != 0)),
                    "Delete" => Each(workspace, spec, kind, failures, seen => Deleting(workspace, seen)),
                    "Rename" => Renaming(workspace, spec, change, Int(asked, "maxClientPathLength")),
                    "Lock" => Each(workspace, spec, kind, failures, seen => Locking(workspace, seen, At(change, "lock") ?? "Unchanged")),
                    _ => throw new NotModelledException($"a pending {kind}"),
                });
            }
            catch (FailedItemException failed) when ((given & SuppressNotFound) != 0 && failed.Code == "ItemNotFoundException")
            {
                // The client asked not to hear of it.
            }
            catch (FailedItemException failed)
            {
                failures.Add(Failure(failed, kind));
            }
        }
        failures.AddRange(moves.DistinctBy(move => move.Item).SelectMany(move => PendingElsewhere(workspace, move)));
        // Silent, a client is told only of what it must fetch.
        IEnumerable<Move> told = (given & Silent) == 0 ? moves : moves.Where(move => move.Revision is not null && move.Held != move.Revision.Changeset);
        return table.Answer("Repository v5.0", "PendChanges", ("PendChangesResult", told.Select(Operation)), ("failures", failures), ("changePendedFlags", NoFoldersChanged));
    }

    /// <summary>The warning beside a change that was made: the changes other workspaces have pending on the item.</summary>
    private IEnumerable<XElement> PendingElsewhere(StandInWorkspace workspace, Move move)
    {
        XElement[] theirs = [.. workspaces.Where(other => other != workspace).SelectMany(other => other.Pends.Where(pend => pend.Item == move.Item)
            .Select(pend => Row("Warning", ("chgEx", pend.Types), ("chg", Named(pend.Types)), ("user", other.Owner), ("userdisp", other.Owner), ("ws", other.Name))))];
        return theirs is [] ? [] : [Row("Failure", ("req", "None"), ("sev", "Warning"), ("item", move.Target), ("Warnings", theirs))];
    }

    /// <summary>One change on every item meant, the items in a folder meant with it left to the folder where it takes them
    /// along; one that is refused doesn't keep the others from it.</summary>
    private List<Move> Each(StandInWorkspace workspace, StandInSpec spec, string kind, List<XElement> failures, Func<StandInSeen, IEnumerable<Move>> change)
    {
        if (kind == "Delete" && (spec.IsServer ? spec.Path : workspace.ServerFor(spec.Path).Path) is { } root)
        {
            NotDeleted(workspace, root);
        }
        IReadOnlyList<StandInSeen> meant = Meant(workspace, spec, withDeleted: kind != "Edit");
        if (kind == "Delete")
        {
            meant = [.. meant.Where(seen => !meant.Any(other => other != seen && StandInPaths.Under(seen.Target, other.Target)))];
        }
        List<Move> moves = [];
        foreach (StandInSeen seen in meant)
        {
            try
            {
                NotRefused("PendChanges", seen.Target);
                moves.AddRange(change(seen));
            }
            catch (FailedItemException failed) when (meant.Count > 1)
            {
                failures.Add(Failure(failed, kind));
            }
        }
        return moves;
    }

    /// <summary>Refuses an item as the test planned it.</summary>
    private void NotRefused(string operation, string path)
    {
        if (TakeFailure(operation, path) is { } planned)
        {
            throw new FailedItemException(planned.Code, planned.ServerPath, planned.Message, planned.Severity);
        }
    }

    /// <summary>The items a request means in a workspace, which it must hold or have pending. What is pending its deletion is
    /// there no more but for another deletion, or a lock.</summary>
    private static IReadOnlyList<StandInSeen> Meant(StandInWorkspace workspace, StandInSpec spec, bool withDeleted)
    {
        // By its local path an item a pending change took from the disk is found where it would stand.
        StandInSeen[] meant = [.. workspace.Seen().Where(seen => (withDeleted || !seen.IsDeleted) && Meant(spec, [seen.Target], [seen.Local ?? workspace.LocalFor(seen.Target)]))];
        return meant.Length > 0 ? meant : throw new FailedItemException("ItemNotFoundException", spec.Whole, $"{spec.Whole} isn't in the workspace {workspace.Name}");
    }

    private IEnumerable<Move> Editing(StandInWorkspace workspace, StandInSeen seen, StandInSpec spec, XElement change, bool latest)
    {
        if (seen.Item.IsFolder)
        {
            return spec.Recursion == "None" ? throw new FailedItemException("NotAllowedOnFolderException", spec.Whole, "A folder has no content to edit") : [];
        }
        int encoding = Number(At(change, "enc") ?? "-2");
        if (seen.Pend is { IsAdded: true } && encoding == Unchanged)
        {
            throw new FailedItemException("IncompatibleChangeException", spec.Whole, "What is added has no edit beside");
        }
        NotLockedElsewhere(workspace, seen.Item, ["CheckOut"]);
        string level = At(change, "lock") ?? "Unchanged";
        StandInPend pend = seen.Pend ?? Pended(workspace, seen, 0);
        if (latest && seen.Pend is null && seen.Item.Latest.Changeset != seen.Row!.Version)
        {
            if (seen.Item.Latest.DeletionId != 0 || !StandInPaths.Same(seen.Item.Latest.Path, seen.Row.Path))
            {
                workspace.Pends.Remove(pend);
                throw new NotModelledException($"a check-out with its latest version of {seen.Target}, deleted or renamed on the server");
            }
            pend.Version = seen.Item.Latest.Changeset;
        }
        pend.Types |= (pend.IsAdded ? 0 : Edited) | (encoding == Unchanged ? 0 : Encoded);
        pend.Encoding = encoding == Unchanged ? pend.Encoding : encoding;
        if (level != "Unchanged")
        {
            SetLock(pend, level);
        }
        return [Kept(workspace, seen, pend)];
    }

    private Move Adding(StandInWorkspace workspace, StandInSpec spec, XElement change, bool missingAsFiles, int longest)
    {
        if (spec.IsServer || !spec.IsOne)
        {
            throw new MalformedException($"an add of {spec.Whole}, {spec.Recursion}: TEE adds one local path at a time");
        }
        (string? path, bool _) = workspace.ServerFor(spec.Path);
        if (path is null)
        {
            throw new FailedItemException("ItemCloakedException", spec.Path, "No folder of the workspace maps it");
        }
        string type = At(change, "type") ?? "Any";
        bool isFolder = type == "Folder" || (type == "File" || missingAsFiles ? false : throw new NotModelledException("an add that doesn't say whether it is a file"));
        if (path.Length > longest)
        {
            throw new FailedItemException("RepositoryPathTooLongException", path, "Its server path is too long");
        }
        NotAProject(path, isFolder);
        NotRefused("PendChanges", path);
        IReadOnlyList<StandInSeen> all = workspace.Seen();
        NotInAFile(all, path);
        StandInSeen? there = all.FirstOrDefault(seen => StandInPaths.Same(seen.Target, path));
        if (there is { Pend.IsAdded: false })
        {
            throw new FailedItemException("ChangeAlreadyPendingException", spec.Path, "It has another change pending");
        }
        if (there is { Pend: null, IsDeleted: false })
        {
            throw new FailedItemException("ItemExistsException", spec.Path, "The workspace holds it already");
        }
        if (there?.Pend is null && IsInDeleted(workspace, path))
        {
            throw new FailedItemException("PendingParentDeleteException", spec.Path, "A folder it is in is pending its deletion");
        }
        int encoding = isFolder ? FolderEncoding : Number(At(change, "enc") ?? "-2");
        if (encoding == Unchanged)
        {
            throw new NotModelledException("an add of a file without its encoding");
        }
        StandInPend pend = there?.Pend ?? NewAdd(workspace, path, spec.Path, isFolder, encoding);
        if (At(change, "lock") is { } level and not "Unchanged")
        {
            SetLock(pend, level);
        }
        return new Move(pend.Item, null, pend.Target) { From = pend.Local, To = pend.Local, Pend = pend, Encoding = pend.Encoding };
    }

    private StandInPend NewAdd(StandInWorkspace workspace, string path, string local, bool isFolder, int encoding)
    {
        StandInPend pend = new(++nextPend, new StandInItem(++nextItem, isFolder), path, null, 0)
        {
            Local = local,
            Types = Added | Encoded | (isFolder ? 0 : Edited),
            Encoding = encoding,
            Date = Moment(changesets.Count),
        };
        workspace.Pends.Add(pend);
        workspace.EverAdded.Add(path);
        return pend;
    }

    private IEnumerable<Move> Deleting(StandInWorkspace workspace, StandInSeen seen)
    {
        string path = seen.Target;
        NotAProject(path, seen.Item.IsFolder);
        NotDeleted(workspace, path);
        if (seen.Pend is { Types: not Locked })
        {
            throw new FailedItemException("PendingDeleteConflictChangeException", path, "It has a change pending");
        }
        NotLockedElsewhere(workspace, seen.Item, ["CheckOut"]);
        StandInPend[] inside = [.. workspace.Pends.Where(pend => pend.Item != seen.Item && StandInPaths.Under(pend.Target, path))];
        if (inside.Any(pend => (pend.Types & ~(Deleted | Locked)) != 0))
        {
            throw new FailedItemException("PendingDeleteConflictChangeException", path, "Something in it has a change pending");
        }
        if (workspace.Pends.Any(pend => pend.IsRenamed && StandInPaths.Under(pend.Source!, seen.Source!) && !StandInPaths.Under(pend.Target, path)))
        {
            throw new FailedItemException("PendingChildException", path, "Something was renamed out of it");
        }
        StandInSeen[] taken = [.. workspace.Seen().Where(one => one.Row is not null && StandInPaths.Under(one.Target, path))];
        StandInPend pend = seen.Pend ?? Pended(workspace, seen, 0);
        pend.Types |= Deleted;
        pend.Covered.AddRange(taken.Select(one => one.Row!));
        workspace.Pends.RemoveAll(other => inside.Contains(other) && other.Types == Deleted);
        // A lock in it stays, and is of a file deleted from now on.
        foreach (StandInSeen locked in taken.Where(one => one.Pend is not null && one.Pend != pend && one.Pend.Types != Deleted))
        {
            locked.Pend!.Types |= Deleted;
            locked.Pend.Covered.Add(locked.Row!);
        }
        return [.. taken.Where(one => one.IsHeld).Select(one => new Move(one.Item, one.Row!.Revision, one.Target)
        {
            From = one.Local,
            Held = one.Row.Version,
            Types = one.Item == seen.Item ? pend.Types : (one.Pend?.Types ?? 0) | Around(workspace, one.Target),
            Pend = one.Item == seen.Item ? pend : null,
        }).OrderByDescending(move => move.Target, StandInPaths.TopDown)];
    }

    /// <summary>The kinds pending on the folders a path is in, which TEE counts among those of what is in them.</summary>
    private static int Around(StandInWorkspace workspace, string path) => workspace.Pends
        .Where(pend => pend.Item.IsFolder && StandInPaths.Under(path, pend.Target) && !StandInPaths.Same(path, pend.Target)).Aggregate(0, (sum, pend) => sum | pend.Types & (Renamed | Deleted));

    private IEnumerable<Move> Locking(StandInWorkspace workspace, StandInSeen seen, string level)
    {
        if (level == "Unchanged")
        {
            throw new MalformedException("a lock that says no level");
        }
        if (level != "None")
        {
            NotLockedElsewhere(workspace, seen.Item, ["Checkin", "CheckOut"]);
        }
        else if (seen.Pend is null)
        {
            return [];
        }
        StandInPend pend = seen.Pend ?? Pended(workspace, seen, 0);
        SetLock(pend, level);
        workspace.Pends.RemoveAll(other => other == pend && other.Types == 0);
        return [Kept(workspace, seen, pend)];
    }

    private static void SetLock(StandInPend pend, string level)
    {
        pend.Lock = level;
        pend.Types = level == "None" ? pend.Types & ~Locked : pend.Types | Locked;
    }

    /// <summary>A change that leaves the item where it stands, and at its version unless a newer one goes with it.</summary>
    private static Move Kept(StandInWorkspace workspace, StandInSeen seen, StandInPend pend) => new(seen.Item, pend.Base, seen.Target)
    {
        From = seen.Local,
        To = seen.Local,
        Held = seen.IsHeld ? seen.Row!.Version : 0,
        Pend = pend,
        Types = pend.Types | Around(workspace, seen.Target),
        Encoding = pend.Encoding,
    };

    /// <summary>A new change of an item held, its kind still to say.</summary>
    private StandInPend Pended(StandInWorkspace workspace, StandInSeen seen, int types)
    {
        StandInPend pend = new(++nextPend, seen.Item, seen.Target, seen.Source, seen.Row!.Version)
        {
            Local = workspace.LocalFor(seen.Target),
            Types = types,
            Encoding = seen.Row.Revision.Encoding,
            Date = Moment(changesets.Count),
        };
        workspace.Pends.Add(pend);
        return pend;
    }

    /// <summary>The root and a project's own folder take no change, and the root no file.</summary>
    private static void NotAProject(string path, bool isFolder)
    {
        switch (StandInPaths.Depth(path))
        {
            case 0:
                throw new FailedItemException("CannotChangeRootFolderException", path, "The root takes no change");
            case 1:
                throw isFolder
                    ? new FailedItemException("InvalidProjectPendingChangeException", path, "A project's folder takes no change")
                    : new FailedItemException("CannotCreateFilesInRootException", path, "The root takes no file");
        }
    }

    /// <summary>Refuses a deletion where one is pending already, of the item or of a folder it is in.</summary>
    private static void NotDeleted(StandInWorkspace workspace, string path)
    {
        if (workspace.Pends.Any(pend => pend.IsDeleted && StandInPaths.Same(pend.Target, path)))
        {
            throw new FailedItemException("PendingDeleteConflictChangeException", path, "It is pending its deletion");
        }
        if (IsInDeleted(workspace, path))
        {
            throw new FailedItemException("PendingParentDeleteException", path, "A folder it is in is pending its deletion");
        }
    }

    private static bool IsInDeleted(StandInWorkspace workspace, string path) =>
        workspace.Pends.Any(pend => pend.IsDeleted && !StandInPaths.Same(pend.Target, path) && StandInPaths.Under(path, pend.Target));

    /// <summary>TEE names no failure for an item another workspace locks: a test that needs one says it
    /// (<see cref="Refuse"/>), which is looked at first.</summary>
    private void NotLockedElsewhere(StandInWorkspace workspace, StandInItem item, string[] levels)
    {
        if (workspaces.FirstOrDefault(other => other != workspace && other.Pends.Any(pend => pend.Item == item && levels.Contains(pend.Lock, StringComparer.Ordinal))) is { } locks)
        {
            throw new NotModelledException($"a change of {item.Latest.Path}, which {locks.Name};{locks.Owner} locks");
        }
    }

    private XElement QueryPendingSets(XElement asked)
    {
        NoFilters(asked);
        StandInWorkspace? local = string.IsNullOrEmpty(Str(asked, "localWorkspaceName")) ? null : Workspace(Str(asked, "localWorkspaceName"), Str(asked, "localWorkspaceOwner"));
        string? name = Str(asked, "queryWorkspaceName");
        string? owner = Str(asked, "ownerName");
        bool withUrls = Flag(asked, "generateDownloadUrls");
        StandInSpec[] specs = [.. Rows(asked, "itemSpecs").Select(Spec).Select(spec => spec.IsServer ? spec : Mapped(local, spec))];
        List<XElement> sets = [];
        foreach (StandInWorkspace workspace in workspaces.Where(workspace => (name is null || workspace.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            && (owner is null || IsPerson(owner, workspace.Owner))))
        {
            XElement[] changes = [.. workspace.Pends.Where(pend => specs.Length == 0 || specs.Any(spec => Meant(spec, [pend.Target, pend.Source], [])))
                .OrderBy(pend => pend.Target, StandInPaths.TopDown).Select(pend => Row(pend, withUrls))];
            if (changes.Length > 0)
            {
                sets.Add(Row("PendingSet", ("computer", workspace.Computer), ("owner", workspace.Owner), ("ownerdisp", Display(workspace.Owner)), ("owneruniq", workspace.Owner),
                    ("ownership", IsPerson(".", workspace.Owner) ? 1 : 2), ("name", workspace.Name), ("type", "Workspace"), ("PendingChanges", changes)));
            }
        }
        return table.Answer("Repository v5.0", "QueryPendingSets", ("QueryPendingSetsResult", sets), ("failures", Array.Empty<XElement>()));
    }

    /// <summary>A local path's meaning as a server one, by the folders of the workspace the request names for it.</summary>
    private static StandInSpec Mapped(StandInWorkspace? workspace, StandInSpec spec)
    {
        if (workspace is null)
        {
            throw new MalformedException($"the local path {spec.Whole} without the workspace that maps it");
        }
        return spec with { Path = workspace.ServerFor(spec.Path).Path ?? throw new NotModelledException($"a query of {spec.Whole}, which the workspace doesn't map") };
    }

    private XElement Row(StandInPend pend, bool withUrls) => Row("PendingChange", ("chgEx", pend.Types), ("chg", Named(pend.Types)), ("date", pend.Date), ("did", 0),
        ("type", pend.Item.Type), ("enc", pend.Encoding), ("itemid", pend.Item.Id), ("local", pend.Local), ("lock", pend.Lock), ("item", pend.Target),
        ("srcitem", pend.IsRenamed ? pend.Source : null), ("ver", pend.Version), ("hash", pend.Base?.Content?.Hash), ("len", pend.Base?.Content?.Bytes.LongLength ?? -1),
        ("uhash", pend.Uploaded?.Hash), ("pcid", pend.Id), ("durl", withUrls ? DownloadUrl(pend.Base?.Content) : null), ("ct", 0));

    private XElement Failure(FailedItemException failed, string request) => Row("Failure", ("req", request), ("code", failed.Code), ("sev", failed.Severity),
        ("local", StandInPaths.IsServer(failed.Path) ? null : failed.Path), ("item", StandInPaths.IsServer(failed.Path) ? failed.Path : null), ("Message", failed.Message));

    /// <summary>Pends changes for a test, by the same rules as a request; the workspace holds first what they change.</summary>
    internal bool SetPending(StandInWorkspace workspace, StandInChange[] changes)
    {
        foreach (StandInChange change in changes)
        {
            if (current.ContainsKey(change.ServerPath) && !workspace.Seen().Any(seen => StandInPaths.Same(seen.Target, change.ServerPath)))
            {
                SetHeld(workspace, change.ServerPath, int.MaxValue);
            }
            StandInSpec spec = new(change.ServerPath, null, "None", 0);
            StandInSeen? seen = workspace.Seen().FirstOrDefault(one => StandInPaths.Same(one.Target, change.ServerPath));
            string local = workspace.LocalFor(change.ServerPath) ?? throw new InvalidOperationException($"The workspace {workspace.Name} doesn't map {change.ServerPath}");
            XElement asked = Row("ChangeRequest", ("enc", change.Kind == StandInChangeKind.Put && seen?.Row?.Revision.Encoding != change.Encoding ? change.Encoding : Unchanged), ("target", change.To));
            switch (change.Kind)
            {
                case StandInChangeKind.Put:
                    if (seen is { Pend: not { IsAdded: true } })
                    {
                        Editing(workspace, seen, spec, asked, latest: false);
                    }
                    StandInPend pend = workspace.Pends.Find(pend => StandInPaths.Same(pend.Target, change.ServerPath)) ?? NewAdd(workspace, change.ServerPath, local, isFolder: false, change.Encoding);
                    pend.Uploaded = NewContent(change.Content!);
                    break;
                case StandInChangeKind.Folder:
                    NewAdd(workspace, change.ServerPath, local, isFolder: true, FolderEncoding);
                    break;
                case StandInChangeKind.Delete:
                    Follow(workspace, Deleting(workspace, seen ?? throw new InvalidOperationException($"The workspace {workspace.Name} doesn't hold {change.ServerPath}")));
                    break;
                default:
                    Follow(workspace, Renaming(workspace, spec, asked, int.MaxValue));
                    break;
            }
        }
        return true;
    }

    /// <summary>Holds what a client would once it did what it was told.</summary>
    private static void Follow(StandInWorkspace workspace, IEnumerable<Move> moves)
    {
        foreach (Move move in moves)
        {
            if (move.Revision is null)
            {
                move.Pend!.Local = move.To;
            }
            else if (move.To is null)
            {
                workspace.Rows.Remove(move.Item.Id);
            }
            else
            {
                workspace.Rows[move.Item.Id] = new StandInHeldRow(move.Item, move.Revision.Changeset, move.To);
            }
        }
    }

    internal bool SetLock(StandInWorkspace workspace, string serverPath, string level)
    {
        if (!workspace.Seen().Any(seen => StandInPaths.Same(seen.Target, serverPath)))
        {
            SetHeld(workspace, serverPath, int.MaxValue);
        }
        Locking(workspace, Meant(workspace, new StandInSpec(serverPath, null, "None", 0), withDeleted: true)[0], level);
        return true;
    }

    /// <summary>One item refused in an answer that is otherwise given: a Failure row, its path server or local.</summary>
    private sealed class FailedItemException(string code, string path, string message, string severity = "Error") : Exception(message)
    {
        public string Code => code;

        public string Path => path;

        public string Severity => severity;
    }
}
