using Passenger.Core;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>What a version control system gives the open files to be compared with (<see cref="TrackedFiles"/>): each one's
/// text as it stores it, many at once where many are asked for, and who last changed each of its lines. Asked on the
/// window's thread, each answers at once with work it runs off it.</summary>
internal interface IBaseTexts
{
    /// <summary>Whether there may be a stored text of the file at <paramref name="path"/>, as told without asking for it: false
    /// where there surely is none, so none is read.</summary>
    bool MayHave(string path);

    /// <summary>Files' stored texts, as <see cref="Read"/> gives one, read together however many there are.</summary>
    IReadOnlyDictionary<string, BaseText> ReadAll(IReadOnlyList<string> paths);

    /// <summary>One file's stored text, a binary one's bytes only counted.</summary>
    BaseText Read(string path);

    /// <summary>Whether the system stores the file's lines alike whichever of LF and CRLF ends them, as it stores
    /// <paramref name="stored"/>, what it gave as <paramref name="text"/>.</summary>
    Task<bool> BreaksStoredAlikeAsync(string path, BaseText text, FileText stored);

    /// <summary>How the file on disk differs from <paramref name="text"/>, which is binary, read again as it is compared.</summary>
    Task<BinaryChange?> BinaryChangeAsync(string path, BaseText text);

    /// <summary>Who last changed each line of a file whose bytes are now <paramref name="contents"/>; null where the system does
    /// not track it.</summary>
    Task<IReadOnlyList<BlameLine>?> BlameAsync(string path, byte[] contents);
}

/// <summary>A file's stored text on its way: the version it is of, where that version has the file (its path, or the one it
/// was moved from since), and its bytes, null where that version has none.</summary>
internal sealed record BaseText(string Version, string Origin, Task<StoredBytes?> Bytes)
{
    private static readonly Task<Words?> Read = Task.FromResult<Words?>(null);

    /// <summary>Why the bytes could not be read, where that version may have the file all the same; null where they were, or
    /// it has none. A system that answers only from this machine leaves it be.</summary>
    public Task<Words?> Unread { get; init; } = Read;
}
