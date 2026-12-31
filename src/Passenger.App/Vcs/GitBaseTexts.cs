using Passenger.Core;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>A Git working tree's stored texts: each file as the last commit has it, looked for where it was before the
/// moves and renames since. Kept for as long as the window holds the tree.</summary>
internal sealed class GitBaseTexts(Git repository) : IBaseTexts
{
    private readonly List<(string From, string To)> moves = [];

    /// <summary>Where each file the last status lists as renamed came from, by its path now: a rename git was told of
    /// wherever it was made (git mv in a terminal, a move here in an earlier session), which its bars, diff and rollback
    /// compare with.</summary>
    private Dictionary<string, string> renamed = new(PathNames.Comparer);

    /// <summary>The files the last status lists as untracked, which the last commit has nowhere, whatever was moved here.</summary>
    private HashSet<string> untracked = new(PathNames.Comparer);

    /// <summary>The commit the texts are of: HEAD by its name until a status says which it is, and null while the repository
    /// has none, when no file has a stored text.</summary>
    public string? Revision { get; private set; } = "HEAD";

    public bool MayHave(string path) => Revision is not null && repository.IsInside(path);

    public IReadOnlyDictionary<string, BaseText> ReadAll(IReadOnlyList<string> paths)
    {
        string revision = Revision!;
        Task<IReadOnlyDictionary<string, byte[]?>> read = repository.BytesAtAsync(revision, [.. paths.SelectMany(p => new[] { p, Origin(p) })]);
        return paths.ToDictionary(p => p, p => new BaseText(revision, Origin(p), BytesOfAsync(read, p, Origin(p))));

        static async Task<StoredBytes?> BytesOfAsync(Task<IReadOnlyDictionary<string, byte[]?>> bytes, string path, string origin)
        {
            IReadOnlyDictionary<string, byte[]?> read = await bytes;
            return (read.GetValueOrDefault(path) ?? read.GetValueOrDefault(origin)) is { } stored ? StoredBytes.Of(stored) : null;
        }
    }

    public BaseText Read(string path) => new(Revision!, Origin(path), repository.StoredAtAsync(Revision!, [path, Origin(path)]));

    public Task<bool> BreaksStoredAlikeAsync(string path, BaseText text, FileText stored) =>
        repository.BreaksStoredAlikeAsync(text.Version, [path, text.Origin], path, stored);

    public Task<BinaryChange?> BinaryChangeAsync(string path, BaseText text) => repository.BinaryChangeAsync(text.Version, [path, text.Origin], path);

    public Task<IReadOnlyList<BlameLine>?> BlameAsync(string path, byte[] contents) => repository.BlameAsync(path, contents);

    /// <summary>A file or folder moved here: until a commit has its files at their new paths they are looked for where they
    /// were. A move back where it came from (Undo's) takes the move out, so what comes at the name it left has no origin.</summary>
    public void Moved(string from, string to)
    {
        int brought = moves.FindLastIndex(m => PathNames.Same(m.To, from));
        if (brought >= 0 && PathNames.Same(moves[brought].From, to))
        {
            moves.RemoveAt(brought);
        }
        else
        {
            moves.Add((from, to));
        }
    }

    /// <summary>Where a file is in the last commit: where the status found it renamed from, else where it was before every
    /// move made here since the folder opened (or where that was renamed from, until the status reads those moves); a file
    /// the status lists as untracked is where it is, new, whatever was moved to its name before.</summary>
    public string Origin(string path)
    {
        if (renamed.TryGetValue(path, out string? from))
        {
            return from;
        }
        if (untracked.Contains(path))
        {
            return path;
        }
        for (int i = moves.Count - 1; i >= 0; i--)
        {
            path = PathNames.Moved(path, moves[i].To, moves[i].From);
        }
        return renamed.GetValueOrDefault(path) ?? path;
    }

    /// <summary>HEAD found at another commit, or at its first: the texts are that one's from now on, each looked for where
    /// <paramref name="changes"/>, the status that found it, says it was.</summary>
    public void HeadMoved(string? head, IReadOnlyList<FileChange> changes)
    {
        Revision = head;
        renamed = Renames(changes);
        untracked = Untracked(changes);
    }

    /// <summary>A status's renames and untracked files taken in, HEAD being where it was: those of the files
    /// <paramref name="read"/> whose place in the last commit they move, to be read there again; none when they move
    /// nothing (a move here the status has caught up with).</summary>
    public IReadOnlyList<string> TakeRenames(IReadOnlyList<FileChange> changes, IReadOnlyCollection<string> read)
    {
        Dictionary<string, string> now = Renames(changes);
        HashSet<string> nowUntracked = Untracked(changes);
        if (now.Count == renamed.Count && now.All(r => renamed.TryGetValue(r.Key, out string? was) && PathNames.Same(was, r.Value))
            && nowUntracked.SetEquals(untracked))
        {
            return [];
        }
        (string Path, string Before)[] places = [.. read.Select(path => (path, Origin(path)))];
        renamed = now;
        untracked = nowUntracked;
        return [.. places.Where(p => !PathNames.Same(p.Before, Origin(p.Path))).Select(p => p.Path)];
    }

    private static HashSet<string> Untracked(IReadOnlyList<FileChange> changes) =>
        new(changes.Where(c => c.Kind is ChangeKind.Unversioned).Select(c => c.Path), PathNames.Comparer);

    private static Dictionary<string, string> Renames(IReadOnlyList<FileChange> changes)
    {
        Dictionary<string, string> found = new(PathNames.Comparer);
        foreach (FileChange change in changes)
        {
            if (change.From is { } from)
            {
                found[change.Path] = from;
            }
        }
        return found;
    }
}
