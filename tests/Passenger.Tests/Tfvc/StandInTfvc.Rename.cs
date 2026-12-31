using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Pending a rename or a move, of a file or of a folder with what is in it.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>A rename of one item with what is in it, its checks in the order TEE makes them in.</summary>
    private List<Move> Renaming(StandInWorkspace workspace, StandInSpec spec, XElement change, int longest)
    {
        string to = At(change, "target") ?? throw new MalformedException("a rename without its target");
        if (!StandInPaths.Written(to))
        {
            throw new MalformedException($"the target \"{to}\", which TEE doesn't write");
        }
        if (spec.Recursion != "None")
        {
            throw new NotModelledException($"a rename of {spec.Whole} with the recursion {spec.Recursion}");
        }
        string target = Server(workspace, to);
        if (StandInPaths.IsPattern(to))
        {
            throw new FailedItemException("WildcardNotAllowedException", to, "A rename's target takes no wildcard");
        }
        IReadOnlyList<StandInSeen> all = workspace.Seen();
        bool isInto = IsFolder(all, target, At(change, "targettype") ?? "Any");
        if (spec.Pattern is not null)
        {
            throw isInto
                ? new NotModelledException($"a rename of every {spec.Whole} into {target}")
                : new FailedItemException("WildcardNotAllowedException", spec.Path, "Only into a folder many are renamed at once");
        }
        if (target == StandInPaths.Root)
        {
            throw new FailedItemException("CannotChangeRootFolderException", spec.Path, "The root is no target");
        }
        if (!isInto)
        {
            NotAProject(target, isFolder: true);
        }
        StandInSeen seen = Meant(workspace, spec, withDeleted: false)[0];
        NotRefused("PendChanges", seen.Target);
        NotAProject(seen.Target, seen.Item.IsFolder);
        target = isInto && !StandInPaths.Same(target, seen.Target) ? StandInPaths.Combined(target, StandInPaths.Name(seen.Target)) : target;
        NotInAFile(all, target);
        Renameable(workspace, seen, target, longest);
        NotLockedElsewhere(workspace, seen.Item, ["CheckOut"]);
        if (seen.Source is { } source && target != seen.Target && (target == source || target == StandInPaths.Combined(workspace.TargetOf(StandInPaths.Parent(source)), StandInPaths.Name(source))))
        {
            // At its own name again, in its own folder wherever that is now, it is no longer renamed.
            return seen.Pend is { IsRenamed: true } && StandInPaths.Same(StandInPaths.Parent(target), workspace.TargetOf(StandInPaths.Parent(source)))
                ? Undone(workspace, [seen.Pend], Renamed)
                : throw new NotModelledException($"a rename of {seen.Target} to {target}, the name it is checked in by, while its folder is renamed");
        }
        List<(StandInSeen One, string Target, string? Local)> moved = [.. all.Where(one => StandInPaths.Under(one.Target, seen.Target) && !one.IsDeleted)
            .Select(one => (one, StandInPaths.Moved(one.Target, seen.Target, target))).Select(one => (one.one, one.Item2, workspace.LocalFor(one.Item2)))];
        CanMove(all, seen, moved, longest);
        StandInPend pend = seen.Pend ?? Pended(workspace, seen, 0);
        pend.Types |= pend.IsAdded ? 0 : Renamed;
        foreach (StandInPend inside in workspace.Pends.Where(pend => StandInPaths.Under(pend.Target, seen.Target)))
        {
            Place(workspace, inside, StandInPaths.Moved(inside.Target, seen.Target, target));
        }
        // What leaves the workspace's folders isn't held any more once the client says so, but the rename still has it.
        pend.Covered.AddRange(moved.Where(move => move.Local is null && move.One.Row is not null).Select(move => move.One.Row!));
        return [.. moved.Select(move => new Move(move.One.Item, move.One.Row?.Revision, move.Target)
        {
            From = move.One.Local,
            To = move.Local,
            Held = move.One.IsHeld ? move.One.Row!.Version : 0,
            Pend = move.One.Item == seen.Item ? pend : move.One.Pend,
            Types = move.One.Pend is { } own ? own.Types | (own.IsAdded ? 0 : Renamed) : Renamed,
            Encoding = move.One.Pend?.Encoding,
        })];
    }

    /// <summary>Whether a rename to a path goes into the folder there, by the type the client gave or by what is there.</summary>
    private bool IsFolder(IReadOnlyList<StandInSeen> all, string target, string type)
    {
        if (type != "Any" || target == StandInPaths.Root)
        {
            return type != "File";
        }
        if (all.FirstOrDefault(one => StandInPaths.Same(one.Target, target)) is { } there)
        {
            return there.Item.IsFolder;
        }
        bool isKnown = current.TryGetValue(target, out StandInItem? item) && item.IsFolder;
        bool isProject = StandInPaths.Depth(target) == 1;
        return isKnown == isProject ? isProject : throw new NotModelledException($"a rename to {target}, which only the server knows for a folder, or TEE for a project");
    }

    /// <summary>Refuses a path in a file, which no disk holds and TEE says nothing of.</summary>
    private static void NotInAFile(IReadOnlyList<StandInSeen> all, string path)
    {
        if (all.FirstOrDefault(one => !one.Item.IsFolder && StandInPaths.Under(path, one.Target) && !StandInPaths.Same(path, one.Target)) is { } file)
        {
            throw new NotModelledException($"{path} in {file.Target}, a file");
        }
    }

    /// <summary>What keeps an item from a new path before anything is looked at that is in it.</summary>
    private static void Renameable(StandInWorkspace workspace, StandInSeen seen, string target, int longest)
    {
        if (target.Length > longest)
        {
            throw new FailedItemException("RepositoryPathTooLongException", target, "Its server path is too long");
        }
        if (workspace.Folders.Any(folder => StandInPaths.Same(folder.Server, seen.Target)))
        {
            throw new FailedItemException("RenameWorkingFolderException", seen.Target, "A folder of the workspace is mapped there");
        }
        if (workspace.Folders.Any(folder => StandInPaths.Under(folder.Server, seen.Target)))
        {
            throw new NotModelledException($"a rename of {seen.Target}, which a folder of the workspace is mapped in");
        }
        bool isCaseAlone = StandInPaths.Same(seen.Target, target) && seen.Target != target;
        if (!isCaseAlone && workspace.Pends.Any(pend => StandInPaths.Same(pend.Target, target)))
        {
            throw new FailedItemException("ChangeAlreadyPendingException", seen.Target, "Another change is pending at its target");
        }
        if (IsInDeleted(workspace, target))
        {
            throw new FailedItemException("PendingParentDeleteException", target, "A folder it is in is pending its deletion");
        }
        if (StandInPaths.Under(target, seen.Target) && !StandInPaths.Same(target, seen.Target))
        {
            throw new NotModelledException($"a rename of {seen.Target} into itself");
        }
    }

    /// <summary>What keeps an item, or anything in it, from its new place: another file standing there, or no place for one
    /// with an edit.</summary>
    private static void CanMove(IReadOnlyList<StandInSeen> all, StandInSeen seen, List<(StandInSeen One, string Target, string? Local)> moved, int longest)
    {
        foreach ((StandInSeen one, string target, string? local) in moved)
        {
            if (target.Length > longest)
            {
                throw new FailedItemException("RepositoryPathTooLongException", target, "Its server path is too long");
            }
            if (local is not null && all.FirstOrDefault(other => (other != one || target == one.Target) && string.Equals(other.Local, local, StringComparison.OrdinalIgnoreCase)) is { } taken)
            {
                throw new FailedItemException("ItemExistsException", taken.Local!, "Another item stands there");
            }
            if (local is null && one.Pend is { } own && (own.Types & Edited) != 0)
            {
                throw new FailedItemException("TargetCloakedException", seen.Target, "What it has edited would stand nowhere");
            }
        }
    }

    /// <summary>Puts a pending change at another path. Where an add stands its client says, as of any file it moved.</summary>
    private static void Place(StandInWorkspace workspace, StandInPend pend, string target)
    {
        pend.Target = target;
        if (pend.IsAdded)
        {
            workspace.EverAdded.Add(target);
        }
        else
        {
            pend.Local = workspace.LocalFor(target);
        }
    }

    /// <summary>A target's server path: a local one's through the workspace's folders.</summary>
    private static string Server(StandInWorkspace workspace, string path)
    {
        if (StandInPaths.IsServer(path))
        {
            return path;
        }
        (string? server, bool isCloaked) = workspace.ServerFor(path);
        return server ?? throw new FailedItemException(isCloaked ? "ItemCloakedException" : "ItemNotMappedException", path, "No folder of the workspace maps it");
    }
}
