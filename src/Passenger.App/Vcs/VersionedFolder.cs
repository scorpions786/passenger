using Passenger.App.Workspace;
using Passenger.Core;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>What the open files of a folder under version control follow, whichever system keeps it: their change bars, and
/// how each differs from the version it is of. A file follows one at a time
/// (<see cref="ProjectSession.VersionedBy(string)"/>). A UI-thread object.</summary>
public abstract class VersionedFolder
{
    private protected VersionedFolder() => Files = new TrackedFiles(Saved);

    /// <summary>The open files, their change bars, diffs and blame.</summary>
    private protected TrackedFiles Files { get; }

    /// <summary>A file was saved, before its blame is asked again.</summary>
    private protected virtual void Saved()
    {
    }

    /// <summary>The disk was looked at again, as after a save or another program's write.</summary>
    public event EventHandler? DiskLooked;

    private protected void SayDiskLooked() => DiskLooked?.Invoke(this, EventArgs.Empty);

    /// <summary>The top folder of what holds a path; null where the path is none of it.</summary>
    public abstract string? RootOf(string path);

    /// <summary>Starts showing a file's change bars, worked out again as it is edited.</summary>
    public void Attach(OpenDocument document) => Files.Attach(document);

    public void Detach(OpenDocument document) => Files.Detach(document);

    /// <summary>Close Annotations: the gutter's column goes.</summary>
    public void CloseAnnotations(OpenDocument document) => Files.CloseAnnotations(document);

    /// <summary>An open file's text as it is now compared with the version it is of, or null when that has no such file or the
    /// file is open as its bytes; what its change bars came from where they are of this text.</summary>
    public Task<FileDiff?> DiffAsync(OpenDocument document) => Files.DiffAsync(document);

    /// <summary>A changed file's text compared with the version it is of: its open text where it is open, else what the disk
    /// holds, a side with no text (new, gone, binary, unreadable) empty.</summary>
    /// <exception cref="RefusedOperationException">That version could not be read, so nothing is known of what changed.</exception>
    public Task<FileDiff> WorkingDiffAsync(string path) => Files.WorkingDiffAsync(path);

    /// <summary>A file's text as the version it is of has it, or null when that has none (new, or outside the folder), it is
    /// binary there, or it could not be read (<see cref="WhyUnreadAsync"/>).</summary>
    public async Task<string?> StoredTextAsync(string path) => (await Files.StoredAsync(path))?.Text;

    /// <summary>Why the version a file is of could not be read, null where it was, or where there is none.</summary>
    public Task<Words?> WhyUnreadAsync(string path) => Files.WhyUnreadAsync(path);

    /// <summary>Whether a file's lines are stored alike whichever of LF and CRLF ends them, as its version's are.</summary>
    public Task<bool> BreaksStoredAlikeAsync(string path) => Files.BreaksStoredAlikeAsync(path);

    /// <summary>How a file's bytes differ from its version's where either is binary, which have no lines to compare; null
    /// where both are text, or the file is in neither.</summary>
    public Task<BinaryChange?> BinaryChangeAsync(string path) => Files.BinaryChangeAsync(path);

    /// <summary>How a file's encoding or byte order mark differs from its version's, in words, the open file's as its save
    /// would write it; null where both are stored alike, or either is missing or binary.</summary>
    public Task<Words?> EncodingChangeAsync(string path) => Files.EncodingChangeAsync(path);

    /// <summary>Back from another program, the open files take what was written to them meanwhile, read off the window's
    /// thread and only where a file's length or time moved (<see cref="OpenDocument.TakeDiskTextAsync"/>): read on that
    /// thread, every open file would hold the window as it comes back, on Windows long enough for a click on the taskbar to
    /// restore it to be refused.</summary>
    public void TakeOpenFilesFromDisk()
    {
        UiThread.Check();
        foreach (OpenDocument document in Files.Documents.Where(d => d.HoldsText))
        {
            IdeErrors.Observe(document.TakeDiskTextAsync(CancellationToken.None));
        }
    }
}
