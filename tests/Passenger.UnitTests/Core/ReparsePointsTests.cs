using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Passenger.Core;

namespace Passenger.UnitTests.Core;

/// <summary>Windows marks as it does a link every file whose bytes some filter has elsewhere, as one that was deduplicated:
/// such a one is itself there, and leads to no other.</summary>
public sealed partial class ReparsePointsTests : IDisposable
{
    /// <summary>Tags that no filter of Windows' has, without and with the bit that says a file stands for another.</summary>
    private const uint Itself = 0x00000F0F;
    private const uint Another = 0x20000F0F;

    private readonly string root = Directory.CreateTempSubdirectory("passenger-unit-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void A_file_with_its_bytes_elsewhere_is_no_link()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows has reparse points");
            return;
        }
        string plain = Path.Join(root, "plain");
        File.WriteAllText(plain, "1");
        Assert.Equal((false, false), Told(plain));
        Assert.Equal((true, false), Told(Marked("itself", Itself)));
        Assert.Equal((true, true), Told(Marked("another", Another)));
    }

    private static (bool Is, bool Leads) Told(string path) => (FileLinks.Is(new FileInfo(path)), FileLinks.Leads(new FileInfo(path)));

    /// <summary>A file with a reparse point of one of a maker's own, which needs no right but to write it.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private unsafe string Marked(string name, uint tag)
    {
        const uint setReparsePoint = 0x000900A4, write = 0x40000000, linkItself = 0x00200000;
        string file = Path.Join(root, name);
        File.WriteAllBytes(file, []);
        using SafeFileHandle opened = Kernel32.CreateFile(file, write, FileShare.Read, IntPtr.Zero, FileMode.Open, linkItself, IntPtr.Zero);
        // REPARSE_GUID_DATA_BUFFER: the tag, how long the data is, two reserved bytes, the maker's GUID, and the data.
        byte[] point = new byte[28];
        BitConverter.TryWriteBytes(point, tag);
        BitConverter.TryWriteBytes(point.AsSpan(4), (ushort)4);
        Guid.Parse("7f2b4c51-0d3a-4f6e-9a55-1c0e6b7d8a90").TryWriteBytes(point.AsSpan(8));
        fixed (byte* start = point)
        {
            Assert.True(DeviceIoControl(opened, setReparsePoint, start, (uint)point.Length, null, 0, out _, IntPtr.Zero), $"The file got no reparse point: {Marshal.GetLastPInvokeErrorMessage()}");
        }
        return file;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle file, uint control, byte* given, uint length, byte* answer, uint room, out uint answered, IntPtr overlapped);
}
