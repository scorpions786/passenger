using Microsoft.Win32.SafeHandles;

namespace Passenger.Core;

/// <summary>A file or folder as its file system tells it from every other there is now: its volume, and its number there.</summary>
public readonly record struct FileNumber(ulong Volume, ulong Number);

/// <summary>Which file a path names, as the file system tells files apart: a file written in place stays the same one, and
/// one put in its place by a rename (an atomic save, Godot's safe save) is another. macOS and Linux tell it; Windows does
/// not here.</summary>
public static class FileIdentity
{
    /// <summary>The regular file's identity at a path; null where there is none, on Windows, or where it cannot be read.</summary>
    public static ulong? Of(string path) => UnixFileMetadata.Of(path) is { Inode: > 0 } file ? file.Inode : null;

    /// <summary>What stands at a path, a file, a folder or a link itself, on every system; null where nothing does or it
    /// can't be told.</summary>
    /// <param name="follows">Whether what a link leads to is asked of, as a disk mounted in a folder is one on Windows.</param>
    public static FileNumber? At(string path, bool follows = false) => Read(path, follows, out _);

    /// <summary>Whether two paths lead to one file or folder, as two names of it do; false where the disk numbers nothing, as
    /// it then gives each the same.</summary>
    public static bool AreOne(string path, string other) => AreOne(At(path), At(other));

    internal static bool AreOne(FileNumber? one, FileNumber? other) => one is { Number: not (0 or ulong.MaxValue) } && one == other;

    /// <summary>Whether two paths name one entry of one folder in other letters, as where a file system takes é for e and its
    /// accent: two names of a file aren't one, nor is a folder mounted twice.</summary>
    public static bool AreOneEntry(string path, string other) => AreOne(path, other)
        && Path.GetDirectoryName(path) is { } folder && Path.GetDirectoryName(other) is { } beside && AreOne(folder, beside)
        && (Path.GetFileName(path.AsSpan()).SequenceEqual(Path.GetFileName(other.AsSpan())) || UnixFileMetadata.Of(path) is { Links: 1 }
            || !(PathNames.IsSpelled(path) && PathNames.IsSpelled(other)));

    /// <summary>The number a file keeps however it is renamed; null where it has none, as FAT and a share of an older server
    /// number a file by its place in its folder.</summary>
    public static ulong? Lasting(string path) => Read(path, follows: false, out bool isByPlace) is { } number && !isByPlace ? number.Number : null;

    /// <summary>When the file at a path was made, or on Linux, where its file system doesn't keep that, last got a name or
    /// mark: one copied over another's number differs from it in this. Null where there is none.</summary>
    public static DateTime? BornAt(string path) => OperatingSystem.IsLinux() ? UnixFileMetadata.BornAt(path) : File.Exists(path) ? File.GetCreationTimeUtc(path) : null;

    /// <summary>Whether a folder is a mounted disk's own, or another folder mounted there: it can't be renamed or removed, and
    /// no file in it can be renamed out of it. On Windows such a one is a link.</summary>
    public static bool IsMounted(string folder) => !OperatingSystem.IsWindows()
        && (UnixFileMetadata.IsMounted(folder) ?? (At(folder) is { } number && Path.GetDirectoryName(folder) is { } above && At(above) is { } other && other.Volume != number.Volume));

    private static unsafe FileNumber? Read(string path, bool follows, out bool isByPlace)
    {
        isByPlace = false;
        if (!OperatingSystem.IsWindows())
        {
            return UnixFileMetadata.NumberOf(path, follows) is { } number ? new FileNumber(number.Device, number.Inode) : null;
        }
        const uint BackupSemantics = 0x02000000;
        const uint LinkItself = 0x00200000;
        const int IdInfo = 18;
        using SafeFileHandle opened = Kernel32.CreateFile(PathNames.Openable(path), 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, follows ? BackupSemantics : BackupSemantics | LinkItself, IntPtr.Zero);
        // FILE_ID_INFO: the volume's serial number, then the file's in 16 bytes, of which NTFS uses the first 8.
        ulong* read = stackalloc ulong[3];
        if (opened.IsInvalid)
        {
            return null;
        }
        if (Kernel32.GetFileInformationByHandleEx(opened, IdInfo, read, 3 * sizeof(ulong)))
        {
            return new FileNumber(read[0], read[1] ^ read[2]);
        }
        // FAT and a share of an older server know only the shorter numbers.
        isByPlace = true;
        return Kernel32.GetFileInformationByHandle(opened, out Kernel32.FileInformation one) ? new FileNumber(one.VolumeSerialNumber, (ulong)one.IndexHigh << 32 | one.IndexLow) : null;
    }

    /// <summary>Whether this system tells files apart (<see cref="Of"/>).</summary>
    public static bool Told => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();
}
