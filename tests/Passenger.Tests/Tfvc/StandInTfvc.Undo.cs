using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Undoing pending changes: which are undone, and where everything in the workspace goes back to.</summary>
public sealed partial class StandInTfvc
{
    private XElement UndoPendingChanges(XElement asked)
    {
        NoFilters(asked);
        StandInWorkspace workspace = Workspace(asked);
        List<StandInPend> undone = [];
        List<XElement> failures = [];
        foreach (StandInSpec spec in Rows(asked, "items").Select(Spec))
        {
            StandInPend[] meant = [.. workspace.Pends.Where(pend => Meant(spec, [pend.Target], [pend.Local]))];
            if (meant.Length == 0)
            {
                failures.Add(Failure(new FailedItemException("ItemNotCheckedOutException", spec.Whole, "Nothing is pending there"), "None"));
            }
            foreach (StandInPend pend in meant.Except(undone))
            {
                if (TakeFailure("UndoPendingChanges", pend.Target) is { } planned)
                {
                    failures.Add(Failure(new FailedItemException(planned.Code, planned.ServerPath, planned.Message, planned.Severity), "None"));
                }
                else
                {
                    undone.Add(pend);
                }
            }
        }
        return table.Answer("Repository v5.0", "UndoPendingChanges", ("UndoPendingChangesResult", Undone(workspace, undone).Select(Operation)), ("failures", failures),
            ("changePendedFlags", NoFoldersChanged));
    }

    /// <summary>Undoes changes together, or some of their kinds. Each item is told back to the version its change was made of:
    /// one deleted comes anew, what moved with a folder goes back with it, one added stays on the disk.</summary>
    private static List<Move> Undone(StandInWorkspace workspace, IReadOnlyList<StandInPend> undone, int kinds = int.MaxValue)
    {
        IReadOnlyList<StandInSeen> before = workspace.Seen();
        Undo undo = new(workspace, [.. undone.Select(pend => new UndoneChange(pend, pend.Target, pend.Types & kinds))]);
        if (undo.Gone.Any(gone => gone.IsRenamed && workspace.Folders.Any(folder => StandInPaths.Under(folder.Server, gone.Target))))
        {
            throw new NotModelledException("an undone rename with a folder of the workspace mapped in it");
        }
        foreach (UndoneChange gone in undo.Gone)
        {
            gone.Pend.Types &= ~gone.Types;
        }
        (StandInPend Pend, string Target)[] left = [.. workspace.Pends.Where(pend => pend.Types != 0).Select(pend => (pend, undo.Back(pend.Target)))];
        Dictionary<int, string> targets = before.ToDictionary(seen => seen.Item.Id, seen => undo.Back(seen.Target));
        workspace.Pends.RemoveAll(pend => pend.Types == 0);
        workspace.ConflictRows.RemoveAll(conflict => !workspace.Pends.Contains(conflict.Pend));
        foreach ((StandInPend pend, string target) in left)
        {
            Place(workspace, pend, target);
        }
        List<Move> moves = [];
        foreach (StandInSeen seen in before)
        {
            UndoneChange? own = undo.Gone.FirstOrDefault(gone => gone.Pend == seen.Pend);
            string target = targets[seen.Item.Id];
            int around = undo.Around(seen.Target);
            bool isDeleted = workspace.Pends.Any(pend => pend.IsDeleted && StandInPaths.Under(target, pend.Target));
            if (own is not null && isDeleted)
            {
                throw new NotModelledException($"an undo of {seen.Target} in a folder still pending its deletion");
            }
            string? local = workspace.LocalFor(target) ?? (own is not null && seen.Row is null ? seen.Local : null);
            if (own is null && (around == 0 || isDeleted || local is null && seen.Local is null))
            {
                continue;
            }
            if (workspace.Pends.Any(other => other.Item != seen.Item && StandInPaths.Same(other.Target, target)))
            {
                throw new NotModelledException($"an undo that puts {target} where another change is pending");
            }
            moves.Add(new Move(seen.Item, seen.Row is null ? null : own?.Pend.Base ?? seen.Row.Revision, target)
            {
                Source = own is not null && seen.Row is null ? own.Target : null,
                From = seen.Local,
                To = local,
                Held = seen.IsHeld ? seen.Row!.Version : 0,
                Pend = own?.Pend,
                Types = (own?.Types ?? 0) | (own is not null && seen.Row is null ? 0 : around),
                Encoding = seen.Row is null ? seen.Pend!.Encoding : null,
            });
        }
        return moves;
    }

    /// <summary>A change undone, or some of its kinds, with the path it had.</summary>
    private sealed record UndoneChange(StandInPend Pend, string Target, int Types)
    {
        public bool IsRenamed => Pend.Source is not null && (Types & Renamed) != 0;
    }

    /// <summary>Where everything in a workspace goes once some of its changes are undone. A path in a folder whose rename is
    /// undone goes back with it, to where the folder's own folder is: checked in, or renamed still.</summary>
    private sealed class Undo(StandInWorkspace workspace, IReadOnlyList<UndoneChange> gone)
    {
        public IReadOnlyList<UndoneChange> Gone => gone;

        /// <summary>The kinds undone of the folders a path was in.</summary>
        public int Around(string target) => gone.Where(one => one.Pend.Item.IsFolder && StandInPaths.Under(target, one.Target) && !StandInPaths.Same(target, one.Target))
            .Aggregate(0, (sum, one) => sum | one.Types & (Renamed | Deleted));

        /// <summary>What a path becomes. The changes still have their paths of before.</summary>
        public string Back(string target) => Back(target, workspace.Pends.Count);

        private string Back(string target, int left)
        {
            UndoneChange? renamed = gone.Where(one => one.IsRenamed && StandInPaths.Under(target, one.Target)).MaxBy(one => one.Target.Length);
            if (renamed is null)
            {
                return target;
            }
            string source = renamed.Pend.Source!;
            StandInPend? kept = workspace.Pends.Where(pend => pend.IsRenamed && StandInPaths.Under(source, pend.Source!)).MaxBy(pend => pend.Source!.Length);
            string to = kept is null ? source
                : left > 0 ? StandInPaths.Moved(source, kept.Source!, Back(kept.Target, left - 1))
                : throw new NotModelledException($"an undone rename of {source}, whose folder was renamed into it");
            return StandInPaths.Moved(target, renamed.Target, to);
        }
    }
}
