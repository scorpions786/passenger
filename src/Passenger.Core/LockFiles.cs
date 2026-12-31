using System.Diagnostics;

namespace Passenger.Core;

/// <summary>A file held against every other Passenger that uses the same one, by a lock file beside it (its path and
/// ".lock") open sharing nothing: the system lets go of it as its process ends, however it ends.</summary>
public static class LockFiles
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;
    private const int MacWouldBlock = 35;

    /// <summary>The file at <paramref name="path"/> held, waited for up to <paramref name="limit"/>, past which the refusal
    /// is thrown; its lock file made where there is none, unless <paramref name="makesLock"/> is false, a reader's that
    /// writes nothing there.</summary>
    public static FileStream Hold(string path, TimeSpan limit, bool makesLock = true)
    {
        string held = LockOf(path, makesLock);
        long began = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return Open(held, makesLock);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(began) < limit)
            {
                Thread.Sleep(5);
            }
        }
    }

    /// <summary>The file at <paramref name="path"/> held, waited for however long another holds it; a disk's refusal is
    /// thrown at once.</summary>
    public static async Task<FileStream> HoldAsync(string path, CancellationToken cancel)
    {
        string held = LockOf(path, makesLock: true);
        while (true)
        {
            try
            {
                return Open(held, makesLock: true);
            }
            catch (IOException refused) when (HeldElsewhere(refused))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancel).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Whether a refusal of <see cref="Hold"/> is another Passenger's holding the file, as an IOException's HResult
    /// says it: Windows' sharing or lock violation, EWOULDBLOCK's number on Linux and on macOS; not a disk's refusal.</summary>
    public static bool HeldElsewhere(IOException refused) => OperatingSystem.IsWindows()
        ? refused.HResult is SharingViolation or LockViolation
        : refused.HResult == (OperatingSystem.IsMacOS() ? MacWouldBlock : LinuxWouldBlock);

    /// <summary>The lock file's path, its folder made once: one that cannot be is refused at once, not tried until the limit.</summary>
    private static string LockOf(string path, bool makesLock)
    {
        if (makesLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        return path + ".lock";
    }

    private static FileStream Open(string held, bool makesLock) =>
        new(held, makesLock ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None);
}
