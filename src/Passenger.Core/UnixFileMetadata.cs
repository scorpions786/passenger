using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Passenger.Core;

/// <summary>What a regular file on macOS or Linux has beside its bytes and mode: its owner and group, and how many names
/// (hard links) it has.</summary>
internal readonly record struct UnixFile(uint Owner, uint Group, uint Links)
{
    /// <summary>Its inode, which a file written in place keeps and one put in its place by a rename does not; 0 where unread.</summary>
    public ulong Inode { get; init; }
}

/// <summary>What a macOS or Linux file keeps beside its bytes and mode, given to the file written to take its place as an
/// edit in place would have kept it: its owner and group where the process may set them (another user's owner only for
/// root, a group only one the person is in), and its extended attributes and access control list as far as the volume
/// holds them (macOS's copyfile(3); on Linux each attribute, the ACL being system.posix_acl_access); and the type of
/// what a path names, which no .NET call tells. None of these calls is variadic, so arm64 macOS passes each argument
/// where its fixed signature says.</summary>
internal static unsafe partial class UnixFileMetadata
{
    private const int AtWorkingFolder = -100;
    private const int NoFollow = 0x100;
    private const uint WantedStatus = 0x1 | 0x2 | 0x4 | 0x8 | 0x10;
    private const uint WantedInode = 0x100;
    private const uint WantedType = 0x1;
    private const uint WantedChange = 0x80;
    private const uint WantedBirth = 0x800;
    private const ulong MountRoot = 0x2000;
    private const int TypeBits = 0xF000;
    private const int RegularFile = 0x8000;

    private const uint CopyAcl = 1 << 0;
    private const uint CopyXattr = 1 << 2;

    /// <summary>ACL_TYPE_EXTENDED, the one kind of list macOS has.</summary>
    private const int ExtendedAcl = 0x100;

    /// <summary>What the regular file at a path has, null when there is none there (or a symlink, or anything else), and
    /// on a Linux whose C library has no statx (glibc before 2.28), where the write goes on as a plain replace.</summary>
    public static UnixFile? Of(string path)
    {
        // statx's layout is the same on every Linux architecture; macOS's stat with 64-bit inodes is lstat$INODE64 on x64.
        byte* status = stackalloc byte[256];
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (StatX(AtWorkingFolder, path, NoFollow, WantedStatus | WantedInode, status) != 0
                    || (*(uint*)status & WantedStatus) != WantedStatus || (*(ushort*)(status + 28) & TypeBits) != RegularFile)
                {
                    return null;
                }
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
            return new UnixFile(*(uint*)(status + 20), *(uint*)(status + 24), *(uint*)(status + 16)) { Inode = (*(uint*)status & WantedInode) != 0 ? *(ulong*)(status + 32) : 0 };
        }
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        int read = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacStatusX64(path, status) : MacStatus(path, status);
        if (read != 0 || (*(ushort*)(status + 4) & TypeBits) != RegularFile)
        {
            return null;
        }
        return new UnixFile(*(uint*)(status + 16), *(uint*)(status + 20), *(ushort*)(status + 6)) { Inode = *(ulong*)(status + 8) };
    }

    /// <summary>The device and inode of what stands at a path; null where nothing does, on Windows, and on a Linux whose C
    /// library has no statx.</summary>
    /// <param name="follows">Whether of what a link leads to, not of the link itself.</param>
    public static (ulong Device, ulong Inode)? NumberOf(string path, bool follows = false)
    {
        byte* status = stackalloc byte[256];
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return StatX(AtWorkingFolder, path, follows ? 0 : NoFollow, WantedInode, status) == 0 && (*(uint*)status & WantedInode) != 0
                    ? ((ulong)*(uint*)(status + 136) << 32 | *(uint*)(status + 140), *(ulong*)(status + 32)) : null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        int read = (RuntimeInformation.ProcessArchitecture == Architecture.X64, follows) switch
        {
            (true, false) => MacStatusX64(path, status),
            (true, true) => MacFollowedStatusX64(path, status),
            (false, false) => MacStatus(path, status),
            (false, true) => MacFollowedStatus(path, status),
        };
        return read == 0 ? (*(uint*)status, *(ulong*)(status + 8)) : null;
    }

    /// <summary>When what stands at a path on Linux was made, to .NET's ten millionths of a second, as .NET itself answers the
    /// last write there; where the file system doesn't keep that, when it last changed in more than its text, as it also did
    /// then. Null where nothing is there, and on any other system.</summary>
    public static DateTime? BornAt(string path)
    {
        byte* status = stackalloc byte[256];
        return Asked(path, WantedBirth | WantedChange, status) ? BornOf(new ReadOnlySpan<byte>(status, 256)) : null;
    }

    /// <summary>It by what statx answered.</summary>
    internal static DateTime? BornOf(ReadOnlySpan<byte> status)
    {
        uint known = MemoryMarshal.Read<uint>(status);
        if ((known & (WantedBirth | WantedChange)) == 0)
        {
            return null;
        }
        ReadOnlySpan<byte> at = status[((known & WantedBirth) != 0 ? 80 : 96)..];
        return DateTime.UnixEpoch.AddSeconds(MemoryMarshal.Read<long>(at)).AddTicks(MemoryMarshal.Read<uint>(at[8..]) / TimeSpan.NanosecondsPerTick);
    }

    /// <summary>Whether something is mounted at a folder on Linux, another folder of the same disk too; null where the system
    /// doesn't say.</summary>
    public static bool? IsMounted(string folder)
    {
        byte* status = stackalloc byte[256];
        return Asked(folder, 0, status) && (*(ulong*)(status + 56) & MountRoot) != 0 ? (*(ulong*)(status + 8) & MountRoot) != 0 : null;
    }

    private static bool Asked(string path, uint wanted, byte* status)
    {
        try
        {
            return OperatingSystem.IsLinux() && StatX(AtWorkingFolder, path, NoFollow, wanted, status) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>The type bits (S_IFMT's) of what a path names, links followed, read without opening it; null where nothing
    /// is there, on Windows, and on a Linux whose C library has no statx.</summary>
    public static int? TypeOf(string path)
    {
        byte* status = stackalloc byte[256];
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return StatX(AtWorkingFolder, path, 0, WantedType, status) == 0 && (*(uint*)status & WantedType) != 0
                    ? *(ushort*)(status + 28) & TypeBits
                    : null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        int read = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacFollowedStatusX64(path, status) : MacFollowedStatus(path, status);
        return read == 0 ? *(ushort*)(status + 4) & TypeBits : null;
    }

    /// <summary>The owner, group and permissions of what a path names, links followed, read without opening it; null where
    /// nothing is there or it could not be read, on Windows, and on a Linux whose C library has no statx.</summary>
    public static (uint Owner, uint Group, UnixFileMode Mode)? HolderOf(string path)
    {
        const uint Wanted = WantedType | 0x2 | 0x8 | 0x10;
        const int Permissions = 0xFFF;
        byte* status = stackalloc byte[256];
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return StatX(AtWorkingFolder, path, 0, Wanted, status) == 0 && (*(uint*)status & Wanted) == Wanted
                    ? (*(uint*)(status + 20), *(uint*)(status + 24), (UnixFileMode)(*(ushort*)(status + 28) & Permissions))
                    : null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        int read = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacFollowedStatusX64(path, status) : MacFollowedStatus(path, status);
        return read == 0 ? (*(uint*)(status + 16), *(uint*)(status + 20), (UnixFileMode)(*(ushort*)(status + 4) & Permissions)) : null;
    }

    /// <summary>Gives the file being written, open as <paramref name="written"/> at <paramref name="writtenPath"/>, what the
    /// file at <paramref name="path"/> keeps, before any byte is in it; whatever the system refuses is left as the new file
    /// has it, and the save goes on.</summary>
    public static void Give(string path, UnixFile kept, SafeFileHandle written, string writtenPath)
    {
        int descriptor = (int)written.DangerousGetHandle();
        // Refused (EPERM) for another user's owner unless root: the group alone, which the owner may set to one of its own.
        if (ChangeOwner(descriptor, kept.Owner, kept.Group) != 0)
        {
            _ = ChangeOwner(descriptor, uint.MaxValue, kept.Group);
        }
        if (OperatingSystem.IsMacOS())
        {
            // copyfile answers -1 for what the volume cannot hold; the write goes on with what it could copy.
            _ = CopyFile(path, writtenPath, IntPtr.Zero, CopyAcl | CopyXattr);
            return;
        }
        foreach (byte[] name in AttributeNames(path))
        {
            if (Attribute(path, name) is { } value)
            {
                // Refused (a security.* label the process may not set, a volume without them): the new file goes without it.
                fixed (byte* bytes = value)
                {
                    _ = SetAttribute(descriptor, name, bytes, (nuint)value.Length, 0);
                }
            }
        }
    }

    /// <summary>Takes the access control list off a macOS file, which may keep even its owner from reading or deleting it: for
    /// one of Passenger's own that is to go. False where the system refuses it, where another name of the file keeps the list,
    /// and on Linux, whose lists do no such thing.</summary>
    public static bool Free(string path)
    {
        IntPtr none = OperatingSystem.IsMacOS() && Of(path) is not { Links: > 1 } ? NewAcl(0) : IntPtr.Zero;
        if (none == IntPtr.Zero)
        {
            return false;
        }
        int answer = SetAcl(path, ExtendedAcl, none);
        _ = FreeAcl(none);
        return answer == 0;
    }

    /// <summary>The names of a Linux file's extended attributes the process may read, each ending in its NUL.</summary>
    private static List<byte[]> AttributeNames(string path)
    {
        List<byte[]> names = [];
        nint size = ListAttributes(path, null, 0);
        if (size <= 0)
        {
            return names;
        }
        byte[] list = new byte[size];
        fixed (byte* into = list)
        {
            size = ListAttributes(path, into, (nuint)list.Length);
        }
        for (int start = 0; start < size;)
        {
            int end = Array.IndexOf(list, (byte)0, start, (int)size - start);
            if (end < 0)
            {
                break;
            }
            if (end > start)
            {
                names.Add(list[start..(end + 1)]);
            }
            start = end + 1;
        }
        return names;
    }

    /// <summary>A Linux file's extended attribute's value, null when it could not be read (gone, or grown, meanwhile).</summary>
    private static byte[]? Attribute(string path, byte[] name)
    {
        fixed (byte* named = name)
        {
            nint size = Libc.ExtendedAttribute(path, named, null, 0);
            if (size < 0)
            {
                return null;
            }
            byte[] value = new byte[size];
            fixed (byte* into = value)
            {
                nint read = size == 0 ? 0 : Libc.ExtendedAttribute(path, named, into, (nuint)value.Length);
                return read == size ? value : null;
            }
        }
    }

    private static int SetAttribute(int descriptor, byte[] name, byte* value, nuint size, int flags)
    {
        fixed (byte* named = name)
        {
            return SetAttribute(descriptor, named, value, size, flags);
        }
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(int folder, string path, int flags, uint mask, byte* status);

    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacStatus(string path, byte* status);

    [LibraryImport("libc", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacStatusX64(string path, byte* status);

    [LibraryImport("libc", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacFollowedStatus(string path, byte* status);

    [LibraryImport("libc", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacFollowedStatusX64(string path, byte* status);

    [LibraryImport("libc", EntryPoint = "fchown")]
    private static partial int ChangeOwner(int descriptor, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "copyfile", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int CopyFile(string from, string to, IntPtr state, uint flags);

    [LibraryImport("libc", EntryPoint = "acl_init")]
    private static partial IntPtr NewAcl(int count);

    [LibraryImport("libc", EntryPoint = "acl_set_file", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetAcl(string path, int type, IntPtr acl);

    [LibraryImport("libc", EntryPoint = "acl_free")]
    private static partial int FreeAcl(IntPtr acl);

    [LibraryImport("libc", EntryPoint = "listxattr", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ListAttributes(string path, byte* list, nuint size);

    [LibraryImport("libc", EntryPoint = "fsetxattr")]
    private static partial int SetAttribute(int descriptor, byte* name, byte* value, nuint size, int flags);
}
