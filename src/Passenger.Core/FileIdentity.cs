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
    public static unsafe FileNumber? At(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return UnixFileMetadata.NumberOf(path) is { } number ? new FileNumber(number.Device, number.Inode) : null;
        }
        const uint BackupSemantics = 0x02000000;
        const uint LinkItself = 0x00200000;
        const int IdInfo = 18;
        using SafeFileHandle opened = Kernel32.CreateFile(PathNames.Openable(path), 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, BackupSemantics | LinkItself, IntPtr.Zero);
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
        return Kernel32.GetFileInformationByHandle(opened, out Kernel32.FileInformation one) ? new FileNumber(one.VolumeSerialNumber, (ulong)one.IndexHigh << 32 | one.IndexLow) : null;
    }

    /// <summary>Whether this system tells files apart (<see cref="Of"/>).</summary>
    public static bool Told => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();
}
