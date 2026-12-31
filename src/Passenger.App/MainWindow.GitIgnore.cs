using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.App;

/// <summary>A file or folder added to the repository's .gitignore from the Explorer or the file shown, as the Commit window
/// adds an unversioned one, and the ignore file's line deciding whether git ignores it, as git answers, gone to.</summary>
public partial class MainWindow
{
    private void AddGitIgnoreActions()
    {
        actions!.Add(new IdeAction(AppActions.AddToGitIgnore, ActionTitles.AddToGitIgnore, ActionGroups.Git, context => IdeErrors.Observe(IgnoreAsync(Target(context, fileOnly: false)!)))
        {
            WhyNot = context => NeedsFolder(context) ?? WhyNoLister(Target(context, fileOnly: false)) ?? WhyNoTarget(context, fileOnly: false)
                ?? (Unversioned(Target(context, fileOnly: false)!) ? null : Refusals.NotUnversioned),
            Menus = [new MenuPlace("Git", 2, 10)],
        });
        actions!.Add(new IdeAction(AppActions.GoToIgnoringLine, ActionTitles.GoToIgnoringLine, ActionGroups.Git, context => IdeErrors.Observe(GoToIgnoringLineAsync(Target(context, fileOnly: false)!)))
        {
            WhyNot = context => NeedsFolder(context) ?? WhyNoLister(Target(context, fileOnly: false)) ?? WhyNoTarget(context, fileOnly: false),
            Menus = [new MenuPlace("Git", 2, 11)],
            Words = ["Why ignored", "check-ignore", ".gitignore"],
        });

        // The .gitignore files that decide a path are those of the repository listing it.
        Words? WhyNoLister(string? path) => (path is null ? session.Vcs : session.ListerOf(path)) is { Repository: null } none ? none.NoRepository : null;

        // Unversioned as the Commit window lists it: the path itself, or a file under the folder.
        bool Unversioned(string path) => session.ListerOf(path).Changes.Any(c => c.Kind == ChangeKind.Unversioned && (PathNames.Same(c.Path, path) || PathNames.IsUnder(c.Path, path)));
    }

    /// <summary>Go to Ignoring Line: the ignore file's line git says decides a path opened at that line, and what it decides
    /// said: ignored, kept by a <c>!</c> line, matched though tracked, or matched by no line. Git is asked in the repository
    /// listing the path; why is said where the session follows none.</summary>
    public async Task GoToIgnoringLineAsync(string path)
    {
        // Another repository's top is a folder of the one above it, which alone may ignore it.
        VcsController lister = session.ListerOf(path);
        (VcsController? vcs, Words? why) = lister == session.VcsFor(path) ? await session.FollowedAtAsync(path) : (lister, null);
        if (vcs?.Repository is not { } git)
        {
            status.Text = why ?? lister.NoRepository;
            return;
        }
        string name = PathNames.Shown(path, Folder);
        using Working? work = actions!.Work.Begin(AppActions.GoToIgnoringLine, VcsWords.AskingIgnoringLine(name), stoppable: false);
        IgnoringLine? line = await git.IgnoringAsync(path);
        Words said = line is null ? VcsWords.IgnoresNothing(name)
            : VcsWords.IgnoringLine(name, line.Tracked ? "tracked" : line.Ignored ? "ignored" : "kept", line.Line.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PathNames.Shown(line.File, Folder), line.Pattern);
        if (line is not null && File.Exists(line.File))
        {
            NavigateTo(line.File, new TextPosition(line.Line - 1, 0));
        }
        status.Text = said;
        work?.Tell(line is not null, said);
    }
}
