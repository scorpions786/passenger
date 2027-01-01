using Passenger.App.Workspace;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>The open files of one versioned folder as its version control follows them: each one's change bars, its
/// comparison with the text stored of it, and its blame, whichever system stores it (<see cref="IBaseTexts"/>). One for
/// each folder, so nothing still under way for a file that left one for another lands on it. <paramref name="saved"/> is
/// told of each save before the file's blame is asked again. A UI-thread object.</summary>
internal sealed class TrackedFiles(Action saved)
{
    /// <summary>How long typing pauses before an annotated file is blamed again: a program each time, so longer.</summary>
    private static readonly TimeSpan BlameDelay = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<OpenDocument, Tracked> documents = [];

    /// <summary>The stored texts read so far, by path, kept until their version control says they moved.</summary>
    private readonly Dictionary<string, HeldText> texts = [];

    /// <summary>What the files are compared with; null in no working tree, where a file has no bars to move.</summary>
    private IBaseTexts? bases;

    /// <summary>The open files, whatever they hold.</summary>
    public IEnumerable<OpenDocument> Documents => documents.Keys;

    /// <summary>The files whose stored text was read since the texts last moved.</summary>
    public IReadOnlyCollection<string> Read => texts.Keys;

    /// <summary>How many times stored texts have been asked for: once for all the open files together when they move,
    /// once for each file looked at since.</summary>
    public int Reads { get; private set; }

    /// <summary>How many times an open file's text has been compared with its stored text.</summary>
    public int Comparisons { get; private set; }

    /// <summary>The most memory one comparison has taken, in bytes allocated on its thread.</summary>
    public long LargestComparison { get; private set; }

    /// <summary>The memory the latest comparison took, in bytes allocated on its thread.</summary>
    public long LastComparison { get; private set; }

    /// <summary>Raised as a file's blame lands.</summary>
    public event EventHandler<OpenDocument>? Blamed;

    /// <summary>The files are compared with <paramref name="next"/> from now on, nothing of it read yet.</summary>
    public void CompareWith(IBaseTexts? next)
    {
        bases = next;
        texts.Clear();
    }

    /// <summary>Lets go of every text read, where files moved: each is read again as it is next asked for.</summary>
    public void Forget() => texts.Clear();

    /// <summary>The stored texts moved to another version (or the files are in another tree): every open file's is read, all
    /// together, and its change bars and blame worked out again. A file open as its bytes (binary) has no bars, so its
    /// stored text is never read.</summary>
    public void ReadAgain()
    {
        texts.Clear();
        if (bases is { } of)
        {
            string[] paths = [.. documents.Keys.Where(d => d.HoldsText).Select(d => d.Path).Distinct().Where(of.MayHave)];
            if (paths.Length > 0)
            {
                Reads++;
                foreach ((string path, BaseText text) in of.ReadAll(paths))
                {
                    texts[path] = new HeldText(text);
                }
            }
        }
        foreach ((OpenDocument document, Tracked tracked) in documents)
        {
            IdeErrors.Observe(MarkAsync(document));
            // Its lines' commits moved with the version.
            if (tracked.Annotated || tracked.Wanted)
            {
                IdeErrors.Observe(BlameAsync(document));
            }
        }
    }

    /// <summary>The stored texts of these files are others now, their version the same: each is read again, an open one's
    /// change bars worked out again.</summary>
    public void ReadAgain(IReadOnlyList<string> paths)
    {
        foreach (string path in paths)
        {
            texts.Remove(path);
            foreach (OpenDocument document in documents.Keys.Where(d => PathNames.Same(d.Path, path)))
            {
                IdeErrors.Observe(MarkAsync(document));
            }
        }
    }

    /// <summary>Starts showing a file's change bars, worked out again as it is edited.</summary>
    public void Attach(OpenDocument document)
    {
        UiThread.Check();
        if (documents.ContainsKey(document))
        {
            return;
        }
        Tracked tracked = new(new Debounce(Editors.TypingPauses.ChangeBars, () => MarkAsync(document)), new Debounce(BlameDelay, () =>
        {
            Relabel(document);
            return Task.CompletedTask;
        }));
        tracked.OnChanged = (_, change) =>
        {
            // In no working tree a file has no bars to move; once one is found, every open file's are worked out.
            if (bases is not null)
            {
                tracked.Marks.Restart();
            }
            tracked.Blame?.Follow(change);
            tracked.Collecting?.Add(change);
            if (tracked.Annotated)
            {
                tracked.Reblame.Restart();
            }
        };
        tracked.OnSaved = (_, _) =>
        {
            saved();
            if (tracked.Annotated || tracked.Wanted)
            {
                IdeErrors.Observe(BlameAsync(document));
            }
        };
        document.Text.Changed += tracked.OnChanged;
        document.Saved += tracked.OnSaved;
        documents[document] = tracked;
        IdeErrors.Observe(MarkAsync(document));
    }

    public void Detach(OpenDocument document)
    {
        UiThread.Check();
        if (documents.Remove(document, out Tracked? tracked))
        {
            tracked.Marks.Stop();
            tracked.Reblame.Stop();
            // A blame still running lands nowhere.
            tracked.Blaming++;
            document.Text.Changed -= tracked.OnChanged;
            document.Saved -= tracked.OnSaved;
        }
    }

    /// <summary>Lets go of every open file.</summary>
    public void DetachAll()
    {
        foreach (OpenDocument document in documents.Keys.ToList())
        {
            Detach(document);
        }
    }

    /// <summary>A file's one blame, line by line as its text stands (<see cref="CarriedBlame"/>), or null while it has none:
    /// blamed while annotated or wanted, again as it is saved or the stored texts move.</summary>
    public IReadOnlyList<BlameLine>? BlameOf(OpenDocument document) => documents.GetValueOrDefault(document)?.Blame?.Now(document.Text.Snapshot);

    /// <summary>Has a file blamed and kept so while its signposts want its authors, or lets go of that.</summary>
    public void WantBlame(OpenDocument document, bool wanted)
    {
        UiThread.Check();
        if (!documents.TryGetValue(document, out Tracked? tracked) || tracked.Wanted == wanted)
        {
            return;
        }
        tracked.Wanted = wanted;
        if (wanted && tracked.Blame is null)
        {
            IdeErrors.Observe(BlameAsync(document));
        }
        else if (!wanted && !tracked.Annotated)
        {
            tracked.Blame = null;
            tracked.Blaming++;
        }
    }

    /// <summary>Whether a file's annotations are open, its blame shown or on its way.</summary>
    public bool IsAnnotated(OpenDocument document) => documents.GetValueOrDefault(document)?.Annotated == true;

    /// <summary>Each line named in the gutter by the commit that last changed it, blamed again after each pause in typing
    /// until <see cref="CloseAnnotations"/>. False, with nothing shown, when the file is not tracked.</summary>
    public async Task<bool> AnnotateAsync(OpenDocument document)
    {
        UiThread.Check();
        if (!documents.TryGetValue(document, out Tracked? tracked))
        {
            return false;
        }
        tracked.Annotated = true;
        return await BlameAsync(document);
    }

    /// <summary>The gutter's column goes, and a blame still running lands nowhere.</summary>
    public void CloseAnnotations(OpenDocument document)
    {
        UiThread.Check();
        if (documents.TryGetValue(document, out Tracked? tracked))
        {
            Unannotate(document, tracked);
        }
    }

    private static void Unannotate(OpenDocument document, Tracked tracked)
    {
        tracked.Annotated = false;
        tracked.Reblame.Stop();
        document.GutterAnnotations = BlameLabels.None;
        if (!tracked.Wanted)
        {
            tracked.Blame = null;
            tracked.Blaming++;
        }
    }

    /// <summary>Blames the file's text as it is now, kept and carried through its edits from then on (annotations shown from
    /// it), unless neither its annotations nor its signposts want it any more or another blame began. False only when its
    /// version control said it does not track the file, which closes its annotations.</summary>
    private async Task<bool> BlameAsync(OpenDocument document)
    {
        if (!documents.TryGetValue(document, out Tracked? tracked) || !(tracked.Annotated || tracked.Wanted))
        {
            return true;
        }
        int blaming = ++tracked.Blaming;
        TextSnapshot text = document.Text.Snapshot;
        List<DocumentChangedEventArgs> collecting = tracked.Collecting = [];
        IReadOnlyList<BlameLine>? lines = bases is { } of ? await of.BlameAsync(document.Path, await AsSavedAsync(document, text)) : null;
        if (blaming != tracked.Blaming)
        {
            return true;
        }
        tracked.Collecting = null;
        if (lines is null)
        {
            tracked.Blame = null;
            if (tracked.Annotated)
            {
                Unannotate(document, tracked);
                return false;
            }
            return true;
        }
        // The edits made while it was blamed are carried from the text that was read.
        CarriedBlame carried = new(lines, text);
        foreach (DocumentChangedEventArgs change in collecting)
        {
            carried.Follow(change);
        }
        tracked.Blame = carried;
        Relabel(document);
        Blamed?.Invoke(this, document);
        return true;
    }

    /// <summary>An annotated file's labels from its blame carried to its text as it stands, read as its rows are drawn.</summary>
    private void Relabel(OpenDocument document)
    {
        if (documents.TryGetValue(document, out Tracked? tracked) && tracked.Annotated && tracked.Blame?.Labels(document.Text.Snapshot, Label) is { } labels)
        {
            document.GutterAnnotations = labels;
        }
    }

    /// <summary>Every annotated file's labels made again in the language put in force: each names its commit's day.</summary>
    public void FollowLanguage()
    {
        UiThread.Check();
        foreach ((OpenDocument document, Tracked tracked) in documents)
        {
            tracked.Blame?.ForgetLabels();
            Relabel(document);
        }
    }

    /// <summary>A file's text as its save would write it (its encoding, byte order mark and CR breaks), off the window's
    /// thread.</summary>
    private static Task<byte[]> AsSavedAsync(OpenDocument document, TextSnapshot text)
    {
        System.Text.Encoding encoding = document.Encoding;
        bool bom = document.HasBom;
        bool cr = document.Separator == LineSeparator.CR;
        return BackgroundWork.Run(() => FileText.Encoded(text.ToString(), encoding, bom, cr));
    }

    /// <summary>A commit's label, at the first line of each of its blocks: its day and author; a change not committed yet
    /// says so.</summary>
    private static string Label(BlameLine line) =>
        line.IsCommitted ? $"{Moments.Words(line.Time, MomentParts.Day).Shown} {TextCuts.To(line.Author, 14)}"
        : VcsWords.NotCommittedYet.Shown;

    /// <summary>A file's stored text, read in the open file's encoding, or null when there is none (new, or outside the
    /// tree). A file opened since the texts last moved is read on its own, a binary file's bytes only counted; its text is
    /// the same string until they move or the open file's encoding changes.</summary>
    public Task<FileVersion?> StoredAsync(string path)
    {
        UiThread.Check();
        if (bases is not { } of || !of.MayHave(path))
        {
            return Task.FromResult<FileVersion?>(null);
        }
        if (!texts.TryGetValue(path, out HeldText? held))
        {
            Reads++;
            texts[path] = held = new HeldText(of.Read(path));
        }
        System.Text.Encoding? encoding = EncodingOf(path);
        if (held.Read is not { } read || read.In?.CodePage != encoding?.CodePage)
        {
            held.Read = read = (encoding, ReadAsync(held.Text.Bytes, encoding, path));
        }
        return read.Version;
    }

    /// <summary>Why a file's stored text could not be read, null where it was or the file has none: what has no stored text
    /// is new, and one whose text is not known is not.</summary>
    public async Task<Words?> WhyUnreadAsync(string path)
    {
        UiThread.Check();
        Task<FileVersion?> version = StoredAsync(path);
        BaseText? text = texts.GetValueOrDefault(path)?.Text;
        await version;
        return text is null ? null : await text.Unread;
    }

    /// <summary>The files whose stored texts could not be read, to be read again once they may be.</summary>
    public IReadOnlyList<string> Unread =>
        [.. texts.Where(t => t.Value.Text.Unread is { IsCompletedSuccessfully: true } told && told.Result is not null).Select(t => t.Key)];

    /// <summary>Whether the file's lines are stored alike whichever of LF and CRLF ends them, as its stored text is
    /// (<see cref="IBaseTexts.BreaksStoredAlikeAsync"/>): asked once of that text as read, until it moves or the open file's
    /// encoding changes, never of an edit.</summary>
    public async Task<bool> BreaksStoredAlikeAsync(string path)
    {
        UiThread.Check();
        Task<FileVersion?> version = StoredAsync(path);
        if (bases is not { } of || !texts.TryGetValue(path, out HeldText? held))
        {
            return false;
        }
        if (held.Breaks is not { } asked || asked.Of != version)
        {
            held.Breaks = asked = (version, AlikeAsync(of, path, held.Text, version));
        }
        return await asked.Alike;

        static async Task<bool> AlikeAsync(IBaseTexts of, string path, BaseText text, Task<FileVersion?> version) =>
            await version is { Stored: { } stored } && await of.BreaksStoredAlikeAsync(path, text, stored);
    }

    /// <summary>How a file's bytes differ from its stored ones where either is binary, which have no lines to compare; null
    /// where both are text, or there is neither. The disk's are read as they come, and a binary file's stored ones, never
    /// kept, as they are read again: a large asset costs a probe and a buffer rather than its size.</summary>
    public async Task<BinaryChange?> BinaryChangeAsync(string path)
    {
        UiThread.Check();
        Task<FileVersion?> version = StoredAsync(path);
        (IBaseTexts? of, BaseText? text) = (bases, texts.GetValueOrDefault(path)?.Text);
        await version;
        StoredBytes? stored = text is null ? null : await text.Bytes;
        await RefuseUnreadAsync(text);
        return stored is { IsBinary: true } ? await of!.BinaryChangeAsync(path, text!) : await Git.BinaryChangeAsync(stored?.Text, path);
    }

    /// <summary>How a file's encoding or byte order mark differs from its stored text's, in words
    /// (<see cref="FileText.StoredChange"/>): the open file's as its save would write it, else the file's on disk; null
    /// where both are stored alike, or either is missing or binary.</summary>
    public async Task<Words?> EncodingChangeAsync(string path)
    {
        UiThread.Check();
        Task<FileVersion?> version = StoredAsync(path);
        OpenDocument? open = Holding(path);
        (System.Text.Encoding Encoding, bool Bom)? now = open is not null ? (open.Encoding, open.HasBom)
            : await BackgroundWork.Run(() => File.Exists(path) && FileText.Load(path) is { } disk ? (disk.Encoding, disk.HasBom) : ((System.Text.Encoding, bool)?)null);
        if (await version is not { Stored: { } was } || now is not { } stored)
        {
            return null;
        }
        return await BackgroundWork.Run(() => was.StoredChange(stored.Encoding, stored.Bom));
    }

    /// <summary>The encoding the open file at a path is read in, or null when none holds its text.</summary>
    public System.Text.Encoding? EncodingOf(string path) => Holding(path)?.Encoding;

    /// <summary>The open file that holds the text of a path, or null.</summary>
    private OpenDocument? Holding(string path) => documents.Keys.FirstOrDefault(d => d.HoldsText && PathNames.Same(d.Path, path));

    /// <summary>A version's bytes read as text in <paramref name="encoding"/>, off the window's thread.</summary>
    public static async Task<FileVersion?> ReadAsync(Task<StoredBytes?> bytes, System.Text.Encoding? encoding, string path) =>
        await bytes is { } read ? await BackgroundWork.Run(() => FileVersion.Read(read, encoding, path)) : null;

    /// <summary>Works out a file's change bars from its stored text against the editor's, off the window's thread; a newer
    /// edit's answer wins.</summary>
    private async Task MarkAsync(OpenDocument document)
    {
        if (!documents.TryGetValue(document, out Tracked? tracked))
        {
            return;
        }
        int generation = ++tracked.Generation;
        using (BackgroundWork.Scope())
        {
            FileDiff? diff = await DiffAsync(document);
            if (generation == tracked.Generation && documents.ContainsKey(document))
            {
                document.ChangeMarks = diff?.Marks ?? [];
            }
        }
    }

    /// <summary>An open file's text as it is now compared with its stored text, or null when there is none or the file is
    /// open as its bytes. The comparison its change bars came from, or are coming from, when they are of this text, so
    /// what acts on a bar costs nothing more; else a new one, off the window's thread.</summary>
    public async Task<FileDiff?> DiffAsync(OpenDocument document)
    {
        UiThread.Check();
        if (!document.HoldsText || (await StoredAsync(document.Path))?.Text is not { } stored)
        {
            return null;
        }
        TextSnapshot text = document.Text.Snapshot;
        documents.TryGetValue(document, out Tracked? tracked);
        if (tracked?.Last is { } last && ReferenceEquals(last.Text, text) && ReferenceEquals(last.Stored, stored))
        {
            return await last.Diff;
        }
        // The stored text's lines are split once while it stays the same.
        FileDiff? earlier = tracked?.Last is { Diff.IsCompletedSuccessfully: true } done && ReferenceEquals(done.Stored, stored) ? done.Diff.Result : null;
        Task<FileDiff> diff = CompareAsync(stored, earlier, text);
        if (tracked is not null)
        {
            tracked.Last = new Compared(stored, text, diff);
        }
        return await diff;
    }

    /// <summary>A changed file's text compared with its stored text: its open text where it is open, else what the disk
    /// holds, a side with no text (new, gone, binary, unreadable) empty.</summary>
    public async Task<FileDiff> WorkingDiffAsync(string path)
    {
        UiThread.Check();
        if (Holding(path) is { } open && await DiffAsync(open) is { } diff)
        {
            return diff;
        }
        Task<FileVersion?> version = StoredAsync(path);
        BaseText? read = texts.GetValueOrDefault(path)?.Text;
        string stored = (await version)?.Text ?? string.Empty;
        await RefuseUnreadAsync(read);
        TextSnapshot text = Holding(path)?.Text.Snapshot ?? await BackgroundWork.Run(() => Editors.EditorArea.Read(path)) ?? TextSnapshot.From(string.Empty);
        return await BackgroundWork.Run(() => FileDiff.Compare(stored, text));
    }

    private static async Task RefuseUnreadAsync(BaseText? text)
    {
        if (text is not null && await text.Unread is { } why)
        {
            throw new RefusedOperationException(why);
        }
    }

    private async Task<FileDiff> CompareAsync(string stored, FileDiff? earlier, TextSnapshot text)
    {
        Comparisons++;
        (FileDiff diff, long bytes) = await BackgroundWork.Run(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            FileDiff compared = earlier?.Compare(text) ?? FileDiff.Compare(stored, text);
            return (compared, GC.GetAllocatedBytesForCurrentThread() - before);
        });
        LargestComparison = Math.Max(LargestComparison, bytes);
        LastComparison = bytes;
        return diff;
    }

    /// <summary>An open file as it is followed: one handler for its edits and one for its saves, and one wait each for its
    /// bars and its blame, all dropped with it.</summary>
    private sealed class Tracked(Debounce marks, Debounce reblame)
    {
        public Debounce Marks { get; } = marks;
        public Debounce Reblame { get; } = reblame;
        public int Generation { get; set; }
        public Compared? Last { get; set; }
        public bool Annotated { get; set; }

        /// <summary>Whether its signposts want its authors, which keeps it blamed.</summary>
        public bool Wanted { get; set; }

        /// <summary>The changes made while it is blamed, carried from the text that was read once the blame lands.</summary>
        public List<DocumentChangedEventArgs>? Collecting { get; set; }

        public CarriedBlame? Blame { get; set; }

        /// <summary>The newest blame's number: one that lands under another was overtaken, or annotations closed.</summary>
        public int Blaming { get; set; }

        public EventHandler<DocumentChangedEventArgs>? OnChanged { get; set; }
        public EventHandler? OnSaved { get; set; }
    }

    /// <summary>The newest comparison of a file, running or done, and the texts it is between.</summary>
    private sealed record Compared(string Stored, TextSnapshot Text, Task<FileDiff> Diff);

    /// <summary>A file's stored text, and its bytes read in the encoding last asked for.</summary>
    private sealed class HeldText(BaseText text)
    {
        public BaseText Text { get; } = text;
        public (System.Text.Encoding? In, Task<FileVersion?> Version)? Read { get; set; }

        /// <summary>Whether the file's lines are stored alike whichever of LF and CRLF ends them, asked of the version read.</summary>
        public (Task<FileVersion?> Of, Task<bool> Alike)? Breaks { get; set; }
    }
}
