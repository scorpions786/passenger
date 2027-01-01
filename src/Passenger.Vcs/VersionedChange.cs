namespace Passenger.Vcs;

/// <summary>A changed file as whatever shows it needs it, whichever version control lists it.</summary>
public interface IChangedFile
{
    string Path { get; }

    ChangeKind Kind { get; }
}

/// <summary>What a change is beside its kind: a TFVC change is several at once, and a file may be changed though its
/// server knows of no change.</summary>
[Flags]
public enum ChangeTraits
{
    None,
    Edited = 1,
    Renamed = 2,
    Merged = 4,
    Encoding = 8,
    Locked = 16,

    /// <summary>Changed or gone on disk with no change pending on it.</summary>
    NotPending = 32,

    /// <summary>Not there on disk, though no change deletes it.</summary>
    Missing = 64,

    /// <summary>Nowhere on this machine, so its path is the server's.</summary>
    Elsewhere = 128,
}

/// <summary>A file or folder changed in a version control whose server keeps the changes.</summary>
/// <param name="Path">Where it is on this machine, or the server's path of one that is nowhere here.</param>
/// <param name="From">Where it was before a rename or what it was branched from, as <paramref name="Path"/> says it.</param>
/// <param name="Item">The server's path.</param>
public sealed record VersionedChange(string Path, ChangeKind Kind, ChangeTraits Traits, string? From, bool IsFolder, string Item) : IChangedFile
{
    public string Name => Item[(Item.LastIndexOf('/') + 1)..];

    public bool Is(ChangeTraits trait) => (Traits & trait) != 0;
}
