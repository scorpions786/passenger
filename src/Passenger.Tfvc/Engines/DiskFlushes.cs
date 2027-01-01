using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>How what was written is made to outlast a power cut: every promise of the journal's rests on these two being
/// asked, and in their order, which nothing but a listener can tell of a machine that kept its power.</summary>
/// <param name="File">Has the disk keep what was written to a file.</param>
/// <param name="Folder">Has the disk keep the renames made in a folder.</param>
internal sealed record DiskFlushes(Action<FileStream> File, Action<string> Folder)
{
    public static DiskFlushes Real { get; } = new(file => file.Flush(flushToDisk: true), FileRenames.Flush);
}
