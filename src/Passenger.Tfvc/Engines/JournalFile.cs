using System.Text.Json;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A workspace's journal on the disk: read and written by every Passenger that has a folder of it open, each under a
/// lock held for no longer than one reading or one line. A line is on the disk once it is written; one cut short, by a
/// crash or a full disk, is as if it never was. Nothing is passed over that isn't understood: it may be another's claim.</summary>
internal sealed class JournalFile(string folder, Guid collection, WorkspaceName workspace)
{
    /// <summary>How many bytes of what is over the journal holds before it is begun anew.</summary>
    private const long MostOver = 1 << 20;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly Lock gate = new();

    private byte[] first = [];
    private long read;
    private JournalState state = JournalState.Empty;

    public string Folder => folder;

    public DiskFlushes Flushes { get; set; } = DiskFlushes.Real;

    private string FilePath { get; } = Path.Join(folder, "journal");

    /// <summary>What the journal says now.</summary>
    public JournalState Read()
    {
        lock (gate)
        {
            if (!File.Exists(FilePath))
            {
                return JournalState.Empty;
            }
            using FileStream held = Hold();
            using FileStream file = new(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            return ReadOn(file);
        }
    }

    /// <summary>Writes the line that <paramref name="next"/> makes of what the journal says now, nobody else reading or writing
    /// between, and answers what it says then; no line where that gives none. Where this throws, no line counts.</summary>
    public JournalState Write(Func<JournalState, JournalLine?> next)
    {
        lock (gate)
        {
            MakeFolder();
            using FileStream held = Hold();
            using FileStream file = new(FilePath, Alone(FileMode.OpenOrCreate));
            JournalState was = ReadOn(file);
            if (next(was) is not { } line)
            {
                return was;
            }
            bool isFirst = was.Begun is null;
            byte[] begun = isFirst ? JournalText.Written(Begin()) : [];
            byte[] written = [.. begun, .. JournalText.Written(line)];
            JournalState now = Taken(was, written, out int whole);
            if (whole != written.Length)
            {
                throw new InvalidDataException();
            }
            Cut(file);
            try
            {
                file.Position = read;
                file.Write(written);
                Flushes.File(file);
            }
            catch (IOException)
            {
                Cut(file);
                throw;
            }
            if (isFirst)
            {
                Flushes.Folder(folder);
                first = begun;
            }
            read += written.Length;
            return state = now;
        }
    }

    /// <summary>Begins the journal anew with only what still matters, once most of it is over. Only who has the workspace does.</summary>
    public void Tidy()
    {
        lock (gate)
        {
            if (read <= MostOver)
            {
                return;
            }
            using FileStream held = Hold();
            using (FileStream file = new(FilePath, Alone(FileMode.Open)))
            {
                _ = ReadOn(file);
            }
            byte[] kept = [.. JournalText.Written(Begin()), .. state.Lines.SelectMany(JournalText.Written)];
            if (read - kept.Length > Math.Max(MostOver, kept.Length) && !AtomicFile.WritesInPlace(FilePath))
            {
                AtomicFile.Write(FilePath, kept, OwnersAlone);
                Flushes.Folder(folder);
            }
        }
    }

    private const UnixFileMode OwnersAlone = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private BegunLine Begin() => new(JournalText.Form, Guid.NewGuid().ToString("N")[..16], collection, workspace.Name, workspace.Owner);

    /// <summary>The folder is the person's alone: the journal names their files.</summary>
    public void MakeFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, OwnersAlone | UnixFileMode.UserExecute);
        }
    }

    private static FileStreamOptions Alone(FileMode mode)
    {
        FileStreamOptions options = new() { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.Read | FileShare.Delete, BufferSize = 0 };
        if (!OperatingSystem.IsWindows() && mode != FileMode.Open)
        {
            options.UnixCreateMode = OwnersAlone;
        }
        return options;
    }

    private FileStream Hold()
    {
        try
        {
            return LockFiles.Hold(FilePath, Limit);
        }
        catch (IOException held) when (LockFiles.HeldElsewhere(held))
        {
            throw new TfvcJournalFailure(TfvcJournalFailureKind.Busy, TfvcWords.JournalBusy, held);
        }
    }

    /// <summary>Takes in what was written since this last looked; all of it where the journal was begun anew.</summary>
    private JournalState ReadOn(FileStream file)
    {
        Span<byte> begins = new byte[first.Length];
        if (file.Length < read || file.ReadAtLeast(begins, begins.Length, throwOnEndOfStream: false) < begins.Length || !begins.SequenceEqual(first))
        {
            (first, read, state) = ([], 0, JournalState.Empty);
        }
        byte[] added = new byte[file.Length - read];
        file.Position = read;
        file.ReadExactly(added);
        JournalState now = Taken(state, added, out int whole);
        if (first.Length == 0 && whole > 0)
        {
            first = added[..(added.AsSpan().IndexOf((byte)'\n') + 1)];
        }
        read += whole;
        return state = now;
    }

    private JournalState Taken(JournalState was, ReadOnlySpan<byte> lines, out int whole)
    {
        JournalState now = was;
        try
        {
            whole = JournalText.Read(lines, line => now = now.With(line));
        }
        catch (JsonException unknown)
        {
            throw new TfvcJournalFailure(TfvcJournalFailureKind.Newer, TfvcWords.JournalNewer, unknown);
        }
        catch (InvalidDataException broken)
        {
            throw new TfvcJournalFailure(TfvcJournalFailureKind.Damaged, TfvcWords.JournalDamaged(FilePath), broken);
        }
        return now.Begun is null or { Form: JournalText.Form } ? now : throw new TfvcJournalFailure(TfvcJournalFailureKind.Newer, TfvcWords.JournalNewer);
    }

    /// <summary>Takes away what was cut short at the end, for good before anything follows it.</summary>
    private void Cut(FileStream file)
    {
        if (file.Length > read)
        {
            file.SetLength(read);
            Flushes.File(file);
        }
    }
}
