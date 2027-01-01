using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Passenger.Core;

/// <summary>The named streams a Windows file has beside its content, as extended attributes are elsewhere: where it came
/// from (Zone.Identifier), what another program notes of it. A file written to take another's place has none of them but
/// what it is given.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsFileStreams : IDisposable
{
    private const uint ReadAttributes = 0x0080;
    private const int StreamInfo = 7;
    private const int MoreData = 234;

    /// <summary>How much is read of a file's streams' names before it is taken for one that says nothing sensible.</summary>
    private const int MostRead = 1 << 20;

    /// <summary>The stream every file has: its content.</summary>
    private const string Content = "::$DATA";

    /// <summary>The names of a file's streams but its content's, each as it follows the file's path; none where the file
    /// system has no such, or doesn't say.</summary>
    public static unsafe IReadOnlyList<string> Of(string path)
    {
        using SafeFileHandle opened = Kernel32.CreateFile(PathNames.Openable(path), ReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        byte[] read = new byte[1024];
        bool isRead = false;
        while (!opened.IsInvalid && !isRead)
        {
            fixed (byte* start = read)
            {
                isRead = Kernel32.GetFileInformationByHandleEx(opened, StreamInfo, start, (uint)read.Length);
            }
            if (!isRead && (Marshal.GetLastPInvokeError() != MoreData || read.Length >= MostRead))
            {
                return [];
            }
            read = isRead ? read : new byte[read.Length * 4];
        }
        List<string> names = [];
        // FILE_STREAM_INFO: the next entry's offset, the name's length in bytes, two sizes, then the name.
        for (int at = 0, next = isRead ? -1 : 0; next != 0; at += next)
        {
            next = BitConverter.ToInt32(read, at);
            string name = new(MemoryMarshal.Cast<byte, char>(read.AsSpan(at + 24, BitConverter.ToInt32(read, at + 4))));
            if (name != Content)
            {
                names.Add(name);
            }
        }
        return names;
    }

    private readonly List<FileStream> opened = [];

    /// <summary>Opens the streams of one file and the same, empty yet, of one just made: before that one gets the first's
    /// access list, which may let nobody write. What is refused or held is thrown, as the streams are no one else's to have,
    /// and what the disk can't give of them as a <see cref="FileStreamFailure"/>.</summary>
    public WindowsFileStreams(string from, string made)
    {
        try
        {
            foreach (string name in Of(from))
            {
                opened.Add(Had(() => new FileStream(PathNames.Openable(from + name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0)));
                // With no buffer, closing it writes nothing, so that on a full disk each is closed.
                opened.Add(new FileStream(PathNames.Openable(made + name), FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gives the one just made what is in the other's, on the disk.</summary>
    public void Fill()
    {
        byte[] piece = opened.Count == 0 ? [] : new byte[1 << 16];
        for (int at = 0; at < opened.Count; at += 2)
        {
            FileStream from = opened[at];
            for (int read = Had(() => from.Read(piece)); read > 0; read = Had(() => from.Read(piece)))
            {
                opened[at + 1].Write(piece, 0, read);
            }
            opened[at + 1].Flush(flushToDisk: true);
        }
    }

    /// <summary>What is had of the streams that are there, where a failure is that file's own, but one another program holds.</summary>
    private static T Had<T>(Func<T> had)
    {
        try
        {
            return had();
        }
        catch (IOException refused) when (!LockFiles.HeldElsewhere(refused))
        {
            throw new FileStreamFailure(refused);
        }
    }

    public void Dispose()
    {
        foreach (FileStream stream in opened)
        {
            stream.Dispose();
        }
    }
}
