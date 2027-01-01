using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Passenger.Core;

/// <summary>How a rename went.</summary>
public enum FileRenamed
{
    Done,

    /// <summary>Something stands under the new name, and still does.</summary>
    Taken,

    /// <summary>There is nothing under the old name.</summary>
    Gone,

    /// <summary>Another program holds the file, for now.</summary>
    Held,

    /// <summary>The system refuses it.</summary>
    Refused,

    /// <summary>The file system has no rename that never replaces, and no links to make one of.</summary>
    Unable,
}

/// <summary>Renames that never replace anything, whatever another program does in the same instant: the system itself looks
/// whether the new name is free as it gives it (renameat2's RENAME_NOREPLACE, renamex_np's RENAME_EXCL, MoveFileEx). Where a
/// file system can't, a file gets its new name by a link, which is refused the same way, and then loses the old one.</summary>
public static class FileRenames
{
    private const int NotAllowed = 1;
    private const int NoEntry = 2;
    private const int Denied = 13;
    private const int TextBusy = 26;
    private const int Busy = 16;
    private const int Exists = 17;

    private const int WindowsNoFile = 2;
    private const int WindowsNoPath = 3;
    private const int WindowsDenied = 5;
    private const int WindowsSharing = 32;
    private const int WindowsLocked = 33;
    private const int WindowsFileExists = 80;
    private const int WindowsAlreadyExists = 183;

    /// <summary>What the system last refused a rename on this thread with.</summary>
    [ThreadStatic]
    private static int refused;

    /// <summary>Does without the system's own such rename, as on a file system without one, for tests.</summary>
    internal static bool ByLinks { get; set; }

    /// <summary>Does without links too, for tests.</summary>
    internal static bool ByNothing { get; set; }

    /// <summary>Gives a whole file the name it was written for, where nothing stands under it.</summary>
    public static FileRenamed PutNew(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            return OfWindows(Kernel32.Rename(PathNames.Openable(from), PathNames.Openable(to)));
        }
        int failed = ByLinks ? Libc.NotSupported : Libc.Rename(from, to, Libc.RenameNew);
        if (!IsUnknown(failed))
        {
            return OfUnix(failed, from);
        }
        FileRenamed linked = Linked(from, to);
        if (linked == FileRenamed.Done)
        {
            File.Delete(from);
        }
        return linked;
    }

    /// <summary>Renames a file out of the way, to a name no other program makes. Where no rename is refused over another
    /// file, a link is made first to look: without links nothing could be put back, so that nothing is moved then. The
    /// rename itself takes along whatever another program puts there until the last instant.</summary>
    public static FileRenamed SetAside(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            return PutNew(from, to);
        }
        int failed = ByLinks ? Libc.NotSupported : Libc.Rename(from, to, Libc.RenameNew);
        if (!IsUnknown(failed))
        {
            return OfUnix(failed, from);
        }
        FileRenamed linked = Linked(from, to);
        if (linked != FileRenamed.Done)
        {
            return linked;
        }
        File.Delete(to);
        return OfUnix(Libc.Rename(from, to, 0), from);
    }

    /// <summary>Gives a file or folder another spelling of the name it has, which its disk takes for the same. .NET refuses a
    /// folder on macOS that, where only an accent is written otherwise.</summary>
    public static FileRenamed Respell(string from, string to) => OperatingSystem.IsWindows() ? PutNew(from, to) : OfUnix(Libc.Rename(from, to, 0), from);

    /// <summary>Gives a file a second name, where nothing stands under it.</summary>
    private static FileRenamed Linked(string from, string to)
    {
        int failed = ByNothing ? Libc.NotSupported : Libc.Link(from, to);
        if (IsUnknown(failed) || failed == NotAllowed)
        {
            refused = failed;
            return FileRenamed.Unable;
        }
        return OfUnix(failed, from);
    }

    /// <summary>What the system said as this thread's last rename was held or refused, naming the file.</summary>
    public static Exception Refusal(string path)
    {
        string why = $"{Marshal.GetPInvokeErrorMessage(refused)} : '{path}'";
        return refused == (OperatingSystem.IsWindows() ? WindowsDenied : Denied) || (!OperatingSystem.IsWindows() && refused == NotAllowed) ? new UnauthorizedAccessException(why)
            : new IOException(why, OperatingSystem.IsWindows() ? unchecked((int)0x80070000) | refused : refused);
    }

    /// <summary>Has the disk keep the renames made in a folder, before anything is said that rests on them. Windows is asked
    /// too, which may refuse it: its own log of a folder's changes then reaches the disk a little later.</summary>
    public static unsafe void Flush(string folder)
    {
        const uint Write = 0x40000000;
        const uint BackupSemantics = 0x02000000;
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle opened = Kernel32.CreateFile(PathNames.Openable(folder), Write, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, BackupSemantics, IntPtr.Zero);
            if (!opened.IsInvalid)
            {
                FlushOpened(opened);
            }
            return;
        }
        byte[] name = [.. System.Text.Encoding.UTF8.GetBytes(folder), 0];
        fixed (byte* path = name)
        {
            using SafeFileHandle opened = new(Libc.Open(path, Libc.ReadOnly | Libc.ClosedOnExec), ownsHandle: true);
            if (opened.IsInvalid)
            {
                int failed = Marshal.GetLastPInvokeError();
                throw new IOException(Marshal.GetPInvokeErrorMessage(failed), failed);
            }
            FlushOpened(opened);
        }
    }

    private static void FlushOpened(SafeFileHandle folder)
    {
        try
        {
            RandomAccess.FlushToDisk(folder);
        }
        catch (Exception refused) when (refused is UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A file system that keeps no such promise of a folder: nothing more can be asked of it.
        }
    }

    private static bool IsUnknown(int failed) => failed is Libc.NotImplemented or Libc.NotSupported or Libc.InvalidArgument || (OperatingSystem.IsLinux() && failed == LinuxNotSupported);

    /// <summary>EOPNOTSUPP as Linux numbers it.</summary>
    private const int LinuxNotSupported = 95;

    private static FileRenamed OfUnix(int failed, string from)
    {
        refused = failed;
        return failed switch
        {
            0 => FileRenamed.Done,
            Exists => FileRenamed.Taken,
            NoEntry when !Path.Exists(from) && new FileInfo(from).LinkTarget is null => FileRenamed.Gone,
            Busy or TextBusy => FileRenamed.Held,
            _ => FileRenamed.Refused,
        };
    }

    private static FileRenamed OfWindows(int failed)
    {
        refused = failed;
        return failed switch
        {
            0 => FileRenamed.Done,
            WindowsFileExists or WindowsAlreadyExists => FileRenamed.Taken,
            WindowsNoFile => FileRenamed.Gone,
            // A file being deleted answers so, as does one a program holds sharing no deletion.
            WindowsSharing or WindowsLocked or WindowsDenied => FileRenamed.Held,
            WindowsNoPath => FileRenamed.Refused,
            _ => FileRenamed.Refused,
        };
    }
}
