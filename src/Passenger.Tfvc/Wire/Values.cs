using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What an item is.</summary>
public enum ItemType
{
    Any,
    Folder,
    File,
}

/// <summary>How far below a folder a request reaches. A file asked for with <see cref="Full"/> is a name to look for: a
/// server gives every file so called in its folder and below, so one file alone is asked for with <see cref="None"/>.</summary>
public enum RecursionType
{
    None,
    OneLevel,
    Full,
}

/// <summary>Whether a query answers with items deleted since.</summary>
public enum DeletedState
{
    NonDeleted,
    Deleted,
    Any,
}

/// <summary>What nobody else may do to an item: check in over it, or check it out at all.</summary>
public enum LockLevel
{
    None,
    Checkin,
    CheckOut,
    Unchanged,
}

/// <summary>What is asked of an item.</summary>
public enum RequestType
{
    None,
    Add,
    Branch,
    Encoding,
    Edit,
    Delete,
    Lock,
    Rename,
    Undelete,
    Property,
}

/// <summary>Whether a refusal of one item kept it from being done.</summary>
public enum SeverityType
{
    Error,
    Warning,
}

/// <summary>What a warning is of: a change pending on the item, one to a name above or below it, or a newer version checked
/// in.</summary>
public enum WarningType
{
    Invalid,
    ResourcePendingChangeWarning,
    NamespacePendingChangeWarning,
    StaleVersionWarning,
}

/// <summary>Whether a workspace folder is mapped to the disk or kept off it.</summary>
public enum WorkingFolderType
{
    Map,
    Cloak,
}

/// <summary>What pending changes are held by.</summary>
public enum PendingSetType
{
    Workspace,
    Shelveset,
}

/// <summary>What met a conflict.</summary>
public enum ConflictType
{
    None,
    Get,
    Checkin,
    Local,
    Merge,
    Unknown,
}

/// <summary>How a conflict is settled.</summary>
public enum Resolution
{
    None,
    AcceptMerge,
    AcceptYours,
    AcceptTheirs,
    DeleteConflict,
    AcceptYoursRenameTheirs,
    OverwriteLocal,
}

/// <summary>What a work item is told by a check-in.</summary>
public enum CheckinWorkItemAction
{
    None,
    Resolve,
    Associate,
}

/// <summary>What was done to an item, by the bits a server writes (<c>chgEx</c>, <c>typeEx</c>). Its names (<c>chg</c>) are
/// the same but for <see cref="TargetRename"/>, which only the bits tell.</summary>
[Flags]
public enum ChangeKinds
{
    None = 0,
    Add = 1,
    Edit = 1 << 1,
    Encoding = 1 << 2,
    Rename = 1 << 3,
    Delete = 1 << 4,
    Undelete = 1 << 5,
    Branch = 1 << 6,
    Merge = 1 << 7,
    Lock = 1 << 8,
    Rollback = 1 << 9,
    SourceRename = 1 << 10,
    TargetRename = 1 << 11,
    Property = 1 << 12,
}

/// <summary>What a Get does beyond bringing what changed.</summary>
[Flags]
public enum GetOptions
{
    None = 0,
    Overwrite = 1,
    GetAll = 1 << 1,
    Preview = 1 << 2,
    Remap = 1 << 3,
    NoAutoResolve = 1 << 4,
}

/// <summary>How changes are pended.</summary>
[Flags]
public enum PendChangesOptions
{
    None = 0,
    GetLatestOnCheckout = 1,
    Silent = 1 << 1,
    ForceCheckOutLocalVersion = 1 << 2,
    SuppressItemNotFoundFailures = 1 << 3,
    TreatMissingItemsAsFiles = 1 << 4,
    ApplyLocalItemExclusions = 1 << 5,
}

/// <summary>What a server says of how a conflict is settled.</summary>
[Flags]
public enum ConflictOptions
{
    None = 0,

    /// <summary>The contents are not merged without the person.</summary>
    NoAutoMerge = 1,

    /// <summary>The change is pending on another version than the workspace has.</summary>
    PendingVersionDiffers = 1 << 1,

    /// <summary>The version met holds the change already.</summary>
    ChangeIsThere = 1 << 2,
}

/// <summary>How a check-in is made.</summary>
[Flags]
public enum CheckinFlags
{
    None = 0,
    ValidateCheckinOwner = 1,
    SuppressEvent = 1 << 1,
    DeleteShelveset = 1 << 2,
    OverrideGatedCheckin = 1 << 3,
    QueueBuildForGatedCheckin = 1 << 4,
    AllContentUploaded = 1 << 5,
    AllowUnchangedContent = 1 << 6,
    NoAutoResolve = 1 << 7,
}

/// <summary>A file's encodings that are no code page.</summary>
public static class FileEncodings
{
    public const int Binary = -1;
    public const int Unchanged = -2;
    public const int Folder = -3;
}

/// <summary>A content's MD5, which TFVC tells one version's bytes from another's by: held in place, not in an array of its own.</summary>
[InlineArray(Length)]
public struct Md5 : IEquatable<Md5>
{
    public const int Length = 16;

    private byte first;

    public static Md5 Of(ReadOnlySpan<byte> bytes)
    {
        Md5 made = default;
        bytes[..Length].CopyTo(made);
        return made;
    }

    /// <summary>The hash a server writes in base 64, or null where it is none.</summary>
    internal static Md5? Read(ReadOnlySpan<char> text)
    {
        Span<byte> bytes = stackalloc byte[Length + 2];
        return Convert.TryFromBase64Chars(text, bytes, out int length) && length == Length ? Of(bytes) : null;
    }

    public readonly bool Equals(Md5 other) => ((ReadOnlySpan<byte>)this).SequenceEqual(other);

    public override readonly bool Equals(object? obj) => obj is Md5 other && Equals(other);

    public override readonly int GetHashCode() => MemoryMarshal.Read<int>(this);

    /// <summary>In base 64, as requests carry it.</summary>
    public override readonly string ToString() => Convert.ToBase64String(this);

    public static bool operator ==(Md5 left, Md5 right) => left.Equals(right);

    public static bool operator !=(Md5 left, Md5 right) => !left.Equals(right);
}

/// <summary>An enumeration's values by the names the wire has for them, which are its members'.</summary>
internal static class WireNames<T>
    where T : struct, Enum
{
    private static readonly FrozenDictionary<string, T> ByName = Enum.GetValues<T>().ToFrozenDictionary(value => value.ToString(), StringComparer.Ordinal);
    private static readonly FrozenDictionary<T, string> Names = Enum.GetValues<T>().ToFrozenDictionary(value => value, value => value.ToString());

    public static string Of(T value) => Names[value];

    public static bool Find(string name, out T value) => ByName.TryGetValue(name, out value);
}

/// <summary>Paths on this machine as TFVC's servers take them, which know Windows' alone: elsewhere <c>/home/jane/a.cs</c>
/// goes as <c>U:\home\jane\a.cs</c>, the form Microsoft's own client gives them, so both see one workspace alike.</summary>
public static class LocalPaths
{
    private const string Drive = "U:";

    public static string ToServer(string path) => OperatingSystem.IsWindows() ? path : Drive + path.Replace('/', '\\');

    public static string FromServer(string path) =>
        OperatingSystem.IsWindows() || !path.StartsWith(Drive, StringComparison.OrdinalIgnoreCase) ? path : path[Drive.Length..].Replace('\\', '/');

    /// <summary>A folder a workspace maps, as the disk names it, which every path of Passenger's is; as written where asking
    /// would reach another machine. Asks the disk, so never on the window's thread.</summary>
    internal static string Real(string path) =>
        Path.TrimEndingDirectorySeparator(FoundPaths.Askable(path) ? PathNames.Canonical(path) : Path.GetFullPath(path));
}
