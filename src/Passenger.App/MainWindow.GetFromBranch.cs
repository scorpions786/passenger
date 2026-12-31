using Passenger.App.Editors;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App;

/// <summary>Get from Branch: files take a branch's, tag's or revision's version whole, as one command of global Undo,
/// which puts the person's own back.</summary>
public partial class MainWindow
{
    /// <summary>Each file takes <paramref name="revision"/>'s version (at <c>Then</c>, else at <c>Origin</c>, where the
    /// last commit has a file renamed since), or the Trash where it has none: one command Undo takes back whole. Refused,
    /// nothing written, where a file is binary or a link in it, a link here, filtered in a folder not trusted, or in
    /// another repository than <paramref name="of"/>, the revision's (given none, the folder's own). What came of it, said
    /// in the status bar.</summary>
    public async Task<VcsOutcome> GetFromAsync(string revision, string version, IReadOnlyList<(string Path, string Then, string? Origin)> files, VcsController? of = null)
    {
        ProjectSession asked = session;
        VcsController vcs = of ?? asked.Vcs;
        if (vcs.Repository is null)
        {
            return Told(false, vcs.NoRepository);
        }
        foreach ((string path, _, _) in files)
        {
            if (await asked.WhyNotInAsync(vcs, path) is { } elsewhere)
            {
                return Told(false, elsewhere);
            }
        }
        if (await vcs.WhyNotWrittenOutAsync([.. files.Select(f => f.Path)]) is { } filtered)
        {
            return Told(false, filtered);
        }
        List<(string Path, FileText Text)> writes = [];
        List<string> deletes = [];
        foreach ((string path, string then, string? origin) in files)
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return Told(false, VcsWords.LinkHere(Path.GetFileName(path)));
            }
            string at = then;
            FileVersion? was = await vcs.VersionAsync(revision, then, path);
            if (was is null && origin is not null && !PathNames.Same(origin, then))
            {
                at = origin;
                was = await vcs.VersionAsync(revision, origin, path);
            }
            if (was is not null && await vcs.IsLinkAtAsync(revision, at))
            {
                return Told(false, VcsWords.LinkInVersion(Path.GetFileName(path), version));
            }
            if (was is { Stored: null })
            {
                return Told(false, VcsWords.BinaryInVersionTaken(Path.GetFileName(path), version));
            }
            if (was?.Stored is { } stored)
            {
                writes.Add((path, stored));
            }
            else if (File.Exists(path))
            {
                deletes.Add(path);
            }
        }
        Words what = Plural.Listed(Words.Names(files.Select(f => Path.GetFileName(f.Path))));
        if (asked != session)
        {
            return new VcsOutcome(false, VcsWords.WindowLeftFolder);
        }
        // With its repository gone while it was read, a version not found is not one the revision has none of.
        if (vcs.Repository is null)
        {
            return Told(false, vcs.NoRepository);
        }
        using CommandHistory.Recording made = Editors.Commands.Record(VcsWords.GetFrom(what, version));
        if (writes.Count > 0 && await ChangeFileAsync([.. writes.Select(w => w.Path)], () =>
        {
            foreach ((string path, FileText text) in writes)
            {
                FileText.Save(path, text.Text, text.Encoding, text.HasBom, text.CrBreaks);
            }
            return null;
        }, made) is { } problem)
        {
            return Told(false, VcsWords.DidNotTakeVersion(what, version, await made.TakenBackAsync(problem)));
        }
        if (deletes.Count > 0 && await TrashAsync(deletes, made) is not [])
        {
            return Told(false, VcsWords.DidNotTakeVersion(what, version, await made.TakenBackAsync(status.Text ?? VcsWords.NoTrashMove)));
        }
        IReadOnlyList<Words> taken = Words.Names(writes.Select(w => Path.GetFileName(w.Path)));
        IReadOnlyList<Words> trashed = Words.Names(deletes.Select(Path.GetFileName).OfType<string>());
        Words[] said =
        [
            .. taken.Count == 0 ? [] : new[] { VcsWords.TookVersion(taken.Count, Plural.Listed(taken), version) },
            .. trashed.Count == 0 ? [] : new[] { VcsWords.TrashedNotInVersion(Plural.Listed(trashed), version) },
        ];
        return Told(true, VcsWords.UndoPutsYoursBack(said.Length == 0 ? Words.Verbatim(string.Empty) : said.Aggregate(Clauses.Then)));

        VcsOutcome Told(bool succeeded, Words message)
        {
            status.Text = message;
            ActionWork.Tell(succeeded, message);
            return new VcsOutcome(succeeded, message);
        }
    }
}
