using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Checking in: a workspace's pending changes made a changeset, or told in conflict with what others checked in.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>CheckinState in TEE: committed, and failed.</summary>
    private const int CommittedState = 2, FailedState = 3;

    private XElement CheckIn(XElement asked)
    {
        const int ValidateOwner = 1, SuppressEvent = 2, OverrideGated = 8, QueueGated = 16, AllUploaded = 32, AllowUnchanged = 64, NoAutoResolve = 128;
        StandInWorkspace workspace = Workspace(asked);
        int given = Options(asked, "checkinOptions", ValidateOwner | SuppressEvent | OverrideGated | QueueGated | AllUploaded | AllowUnchanged | NoAutoResolve);
        if (Flag(asked, "deferCheckIn") || Int(asked, "checkInTicket") != 0)
        {
            throw new NotModelledException("a check-in in parts");
        }
        XElement info = asked.Element(Space + "info") ?? throw new MalformedException("a check-in without its changeset");
        List<XElement> conflicts = [];
        List<XElement> failures = [];
        List<StandInPend> chosen = Chosen(workspace, asked.Element(Space + "serverItems") is null ? null : Rows(asked, "serverItems"), (given & AllUploaded) != 0, conflicts, failures);
        foreach (StandInPend pend in chosen)
        {
            if (Outdated(workspace, pend, chosen) is { } refused)
            {
                conflicts.Add(Failure(refused, "None"));
            }
        }
        if (conflicts.Count > 0 || failures.Count > 0)
        {
            return Answered(0, FailedState, [], [], conflicts, failures);
        }
        if (chosen.FirstOrDefault(pend => pend.IsAdded && !pend.Item.IsFolder && pend.Uploaded is null) is { } missing)
        {
            throw new RefusedException("IncompletePendingChangeException", $"The content of {missing.Target} was not uploaded");
        }
        // Without the option, a file edited to what it was already is not checked in: its change is undone.
        List<StandInPend> same = [.. chosen.Where(pend => (given & AllowUnchanged) == 0 && (pend.Types & ~Locked) == Edited && IsSame(pend))];
        List<StandInPend> made = [.. chosen.Except(same)];
        foreach (StandInPend pend in same)
        {
            workspace.Pends.Remove(pend);
        }
        if (made.Count == 0)
        {
            // TEE's words for the state: no exception, but nothing checked in, "e.g. all pending changes undone".
            return Answered(0, FailedState, same, [], [], []);
        }
        int number = changesets.Count + 1;
        StandInChangeset changeset = Told(asked, info, number);
        Dictionary<StandInItem, StandInSeen> before = workspace.Seen().ToDictionary(seen => seen.Item);
        MakePending(workspace, made, number);
        Close(changeset);
        workspace.ConflictRows.RemoveAll(conflict => made.Contains(conflict.Pend));
        return Answered(number, CommittedState, same, workspace.SetsFileTimeToCheckIn ? Holding(workspace, before, number) : [], [], []);
    }

    private XElement Answered(int number, int state, List<StandInPend> undone, IEnumerable<Move> updates, List<XElement> conflicts, List<XElement> failures) =>
        table.Answer("Repository v5.0", "CheckIn", ("CheckInResult", Row("CheckinResult", ("cset", number), ("date", number == 0 ? null : DateOf(number)), ("state", state), ("ticket", 0),
            ("UndoneServerItems", undone.Select(pend => pend.Target)), ("LocalVersionUpdates", updates.Select(Operation)))), ("conflicts", conflicts), ("failures", failures));

    /// <summary>The pending changes named, or every one where none is, as TEE's "check in all" does.</summary>
    private List<StandInPend> Chosen(StandInWorkspace workspace, XElement[]? named, bool isAllUploaded, List<XElement> conflicts, List<XElement> failures)
    {
        List<StandInPend> chosen = [];
        if (named is null || named.Length == 0)
        {
            if (!isAllUploaded && workspace.Pends.Any(pend => (pend.Types & Edited) != 0))
            {
                // The option's own words in TEE: without it a server refuses to take every change where one is an edit.
                throw new RefusedException("IncompletePendingChangeException", "Every change is checked in only by a client that says it uploaded what it edited");
            }
            chosen.AddRange(workspace.Pends);
        }
        foreach (string path in named?.Select(row => row.Value) ?? [])
        {
            if (workspace.Pends.Find(pend => StandInPaths.Same(pend.Target, path)) is { } pend)
            {
                chosen.Add(pend);
            }
            else
            {
                failures.Add(Failure(new FailedItemException("ItemNotCheckedOutException", path, "Nothing is pending there"), "None"));
            }
        }
        foreach (StandInPend pend in chosen)
        {
            if (TakeFailure("CheckIn", pend.Target) is { } planned)
            {
                (planned.AsConflict ? conflicts : failures).Add(Failure(new FailedItemException(planned.Code, planned.ServerPath, planned.Message, planned.Severity), "None"));
            }
        }
        if (chosen.Find(pend => pend.Types == Locked) is { } locked && named is { Length: > 0 })
        {
            throw new NotModelledException($"a check-in of {locked.Target}, which is only locked");
        }
        return [.. chosen.Where(pend => pend.Types != Locked)];
    }

    /// <summary>Why a change can't be checked in over what others did since, which is kept as a conflict; null where it can.</summary>
    private FailedItemException? Outdated(StandInWorkspace workspace, StandInPend pend, List<StandInPend> chosen)
    {
        if (workspaces.Any(other => other != workspace && other.Pends.Any(locks => locks.Item == pend.Item && locks.Lock != "None")))
        {
            throw new NotModelledException($"a check-in of {pend.Target}, which another workspace locks");
        }
        if (pend.Base is not null && pend.Item.Latest is { } latest && latest.Changeset != pend.Version)
        {
            Conflict(workspace, pend, pend.Item, latest, isNamespace: false, "Checkin", isKept: true);
            return latest.DeletionId != 0
                ? new FailedItemException("ItemDeletedException", pend.Target, "It was deleted on the server")
                : new FailedItemException("LocalItemOutOfDateException", pend.Target, "A newer version was checked in");
        }
        if (workspace.ConflictRows.Exists(conflict => conflict.Pend == pend))
        {
            return new FailedItemException("MergeConflictExistsException", pend.Target, "It has a conflict to resolve");
        }
        if ((pend.IsAdded || pend.IsRenamed) && current.TryGetValue(pend.Target, out StandInItem? there) && there != pend.Item
            && !chosen.Any(other => other.Item == there && (other.IsRenamed || other.IsDeleted)))
        {
            Conflict(workspace, pend, there, there.Latest, isNamespace: true, "Checkin", isKept: true);
            return new FailedItemException("ItemExistsException", pend.Target, "Another item was checked in there");
        }
        if (pend.Item.IsFolder && (pend.IsRenamed || pend.IsDeleted) && workspace.Seen().Any(seen => seen.Row is { } row && StandInPaths.Under(row.Path, pend.Source!)
            && row.Version != seen.Item.Latest.Changeset))
        {
            throw new NotModelledException($"a check-in of the folder {pend.Target}, with something in it not at its latest version");
        }
        if (pend.Item.IsFolder && pend.IsRenamed && workspace.Pends.Exists(other => !other.IsAdded && !chosen.Contains(other) && StandInPaths.Under(other.Target, pend.Target)))
        {
            throw new NotModelledException($"a check-in of the renamed folder {pend.Target} without a change pending in it");
        }
        return null;
    }

    private static bool IsSame(StandInPend pend) => pend.Uploaded is null || pend.Uploaded.Hash.AsSpan().SequenceEqual(pend.Base!.Content!.Hash);

    /// <summary>Makes a workspace's changes the changeset's, and holds their items at it, as the server does in a server
    /// workspace without being told.</summary>
    private void MakePending(StandInWorkspace workspace, List<StandInPend> made, int number)
    {
        foreach (StandInPend pend in made.Where(pend => pend.IsDeleted))
        {
            WriteDeleted(pend.Item, number);
        }
        StandInPend[] renamed = [.. made.Where(pend => pend.IsRenamed).OrderByDescending(pend => pend.Source!.Length)];
        WriteMoved(number, path => renamed.FirstOrDefault(pend => StandInPaths.Under(path, pend.Source!)) is { } moved ? StandInPaths.Moved(path, moved.Source!, moved.Target) : path);
        foreach (StandInPend pend in made.Where(pend => pend is { IsAdded: false, IsDeleted: false } && (pend.Types & (Edited | Encoded)) != 0))
        {
            Write(pend.Item, pend.Item.Latest with { Changeset = number, Types = pend.Types & ~Locked, Encoding = pend.Encoding, Content = pend.Uploaded ?? pend.Item.Latest.Content });
        }
        foreach (StandInPend pend in made.Where(pend => pend.IsAdded).OrderBy(pend => pend.Target, StandInPaths.TopDown))
        {
            WriteNew(pend.Item, number, pend.Target, pend.Encoding, pend.Uploaded);
        }
        workspace.Pends.RemoveAll(made.Contains);
        workspace.EverAdded.ExceptWith(made.Select(pend => pend.Target));
        foreach ((StandInItem item, StandInRevision revision) in Made(number))
        {
            string? local = revision.DeletionId == 0 ? workspace.LocalFor(workspace.TargetOf(revision.Path)) : null;
            if (local is null)
            {
                workspace.Rows.Remove(item.Id);
            }
            else if (workspace.Rows.ContainsKey(item.Id) || made.Any(pend => pend.Item == item) || item.IsFolder)
            {
                workspace.Rows[item.Id] = new StandInHeldRow(item, number, local);
            }
        }
    }

    /// <summary>What a client is told of a check-in to set its files' times: each item it made that the workspace had, or has
    /// now, from the version and place before.</summary>
    private IEnumerable<Move> Holding(StandInWorkspace workspace, Dictionary<StandInItem, StandInSeen> before, int number)
    {
        foreach ((StandInItem item, StandInRevision revision) in Made(number))
        {
            StandInSeen? had = before.GetValueOrDefault(item);
            string? local = workspace.Rows.GetValueOrDefault(item.Id)?.Local;
            if (had is not null || local is not null)
            {
                yield return new Move(item, revision, revision.Path)
                {
                    Source = had?.Row?.Path ?? revision.Path,
                    From = had?.Local,
                    To = local,
                    Held = had?.Row?.Version ?? 0,
                    Types = revision.Types,
                };
            }
        }
    }

    /// <summary>The changeset as the client told of it: its comment, notes, overridden policies and work items. Only the one
    /// signed in checks in; to do it for another is a right of its own, not modelled.</summary>
    private StandInChangeset Told(XElement asked, XElement info, int number)
    {
        if (At(info, "owner") is { Length: > 0 } owner && !IsPerson(owner, SignedInUser))
        {
            throw new NotModelledException($"a check-in for {owner}");
        }
        if (At(info, "date") is { } date && Date(date) != DateTimeOffset.MinValue)
        {
            // TEE gives the first moment there is, which is no date; one of its own takes a right like another's name.
            throw new NotModelledException($"a check-in dated {date}");
        }
        XElement? overridden = info.Element(Space + "PolicyOverride");
        XElement? note = info.Element(Space + "CheckinNote");
        XElement? notification = asked.Element(Space + "checkinNotificationInfo");
        return new StandInChangeset(number, SignedInUser, SignedInUser, Moment(number), Str(info, "Comment"), [])
        {
            Notes = note is null ? new Dictionary<string, string>(StringComparer.Ordinal) : Rows(note, "Values").ToDictionary(row => At(row, "name")!, row => At(row, "val") ?? string.Empty, StringComparer.Ordinal),
            PolicyOverride = overridden is null ? null : Str(overridden, "Comment"),
            PolicyFailures = overridden is null ? [] : [.. Rows(overridden, "PolicyFailures").Select(row => (Str(row, "PolicyName") ?? string.Empty, Str(row, "Message") ?? string.Empty))],
            WorkItems = notification is null ? [] : [.. Rows(notification, "WorkItemInfo").Select(row => (Int(row, "Id"), Str(row, "CheckinAction") ?? "None"))],
        };
    }
}
