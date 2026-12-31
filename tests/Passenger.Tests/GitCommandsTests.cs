using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Passenger.App;
using Passenger.App.Editors;
using Passenger.App.Mcp;
using Passenger.App.Vcs;
using Passenger.App.Workspace;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Text;
using Passenger.Vcs;

namespace Passenger.Tests;

/// <summary>The git commands Passenger starts for the open files and the files moved, and which repository each is asked of
/// where the open folder's holds another: every open file's committed text read by one git however many are open, a move
/// told to the repository holding both its ends and to no other, a file blamed only where it was to be, and a file's bars,
/// their popup, Rollback Lines and every command on it, an agent's too, those of the repository it lies in, also once it
/// moved to another or that one went.</summary>
public sealed class GitCommandsTests : IDisposable
{
    private readonly string folder = PathNames.Canonical(TestFolders.Create("git-commands-"));

    /// <summary>What the folder's own repository ignores where it holds others.</summary>
    private const string Ignored = "/lib/\n/lib2/\n/$tf/\n";

    /// <summary>The folder of the second repository, which the first holds and does not track.</summary>
    private string Lib => Path.Combine(folder, "lib");

    public void Dispose() => TestFolders.Delete(folder);

    private static string Code(string name) => $"class {name}\n{{\n    int count;\n\n    void Add() {{ count++; }}\n}}\n";

    /// <summary>HEAD moved elsewhere under two open files and under ten has each read again, all of a time by the one pair
    /// of gits that reads many objects, which name no file on their command lines.</summary>
    [AvaloniaFact]
    public void HEAD_moving_reads_every_open_files_committed_text_by_one_git_however_many_are_open()
    {
        string[] files = [.. Enumerable.Range(0, 10).Select(i => TestFolders.Write(folder, $"F{i}.cs", Code($"F{i}")))];
        TestGit.Init(folder);
        MainWindow window = Ui.OpenFolder(folder, languageServer: false);
        string[] few = Reads(window, files[..2]);
        string[] many = Reads(window, files);
        Assert.True(few.SequenceEqual(many), $"HEAD moving under 2 open files started git {Said(few)}, under 10 git {Said(many)}: it is asked again for each file");
        Assert.True(few.Length == 2 && few.All(c => c.Contains("cat-file --batch", StringComparison.Ordinal)), $"Open files' committed texts were read by git {Said(few)}");
        window.Close();

        // The gits reading objects as another commit is made elsewhere with these files open, each file's bars then of it.
        string[] Reads(MainWindow window, string[] opened)
        {
            foreach (string file in opened)
            {
                window.OpenFile(file);
            }
            Ui.Settle();
            int before = window.Vcs.HeadReads;
            return Started(folder, "cat-file", () =>
            {
                TestGit.Run(folder, "commit", "-q", "--allow-empty", "-m", "Another");
                Ui.Await(window.Vcs.RefreshAsync(), "the status read again");
                Ui.Landed(() => window.Vcs.HeadReads > before, "the open files' committed texts read again");
            });
        }
    }

    /// <summary>With one repository, a file renamed costs one git, which writes the index, also a file open before its folder
    /// was; a file saved is blamed once where its signposts want its authors, and else not.</summary>
    [AvaloniaFact]
    public void With_one_repository_a_rename_asks_git_to_move_the_file_in_its_index_and_nothing_of_its_text()
    {
        string at = TestFolders.Write(folder, "Shop.cs", Code("Shop"));
        string wanted = TestFolders.Write(folder, "Cart.cs", Code("Cart"));
        TestGit.Init(folder);
        MainWindow window = new() { Width = 1200, Height = 800, Autosaves = false, StartsLanguageServer = false };
        window.Show();
        window.OpenFile(at);
        Ui.Settle();
        window.OpenFolder(folder);
        Ui.Landed(() => window.Vcs.HeadReads > 0, "the open file's committed text read");
        string[] asked = Started(folder, string.Empty, () =>
        {
            Assert.Null(Ui.Await(window.RenameAsync(at, "Store.cs"), "the rename"));
            Ui.Await(window.Session.MovesIndexed, "the move in the index");
            Ui.WaitFor(() => window.Vcs.Changes is [{ Kind: ChangeKind.Renamed }], () => $"Store.cs listed as renamed, where the window lists {Listed(window.Vcs)}");
        });
        Assert.True(asked.Count(c => c.Contains("update-index", StringComparison.Ordinal)) == 1
                && !asked.Any(c => c.Contains("blame", StringComparison.Ordinal) || c.Contains("cat-file", StringComparison.Ordinal)),
            $"A rename started git {Said(asked)}, where one writes the index and none reads the file's text or who wrote it");

        string[] unwanted = Started(folder, "blame", () => Save("Store.cs"));
        Assert.True(unwanted.Length == 0, $"A file whose authors nothing shows was blamed as it was saved, by git {Said(unwanted)}");
        window.OpenFile(wanted);
        OpenDocument document = window.EditorArea.Active!;
        Ui.Landed(() => window.Vcs.BlameOf(document) is not null, "Cart.cs blamed for its signposts' authors");
        int landed = 0;
        window.Vcs.Blamed += (_, blamed) => landed += blamed == document ? 1 : 0;
        string[] blames = Started(folder, "blame", () =>
        {
            Save("Cart.cs");
            Ui.WaitFor(() => landed > 0, "Cart.cs blamed again once saved");
        });
        Assert.True(blames.Length == 1, $"A save had the file blamed by git {Said(blames)}, where one says who wrote it");
        window.Close();

        void Save(string name)
        {
            TypeOnLineFive(window);
            window.EditorArea.SaveAll();
            Ui.Await(window.Vcs.RefreshAsync(), $"the status once {name} is saved");
        }
    }

    /// <summary>With one repository, the commands that ask which one holds a file start no git to find it: the folders
    /// between the file and the repository's top answer.</summary>
    [AvaloniaFact]
    public void With_one_repository_no_command_asks_git_which_one_holds_a_file()
    {
        string path = TestFolders.Write(folder, Path.Combine("deep", "er", "Shop.cs"), Code("Shop"));
        string named = Path.Combine("deep", "er", "Shop.cs");
        TestGit.Init(folder);
        TestGit.Run(folder, "branch", Side);
        string notes = TestFolders.Write(folder, Path.Combine("deep", "Notes.txt"), "notes\n");
        MainWindow window = Ui.OpenFolder(folder, languageServer: false);
        window.Confirm = (_, _, _) => Task.FromResult(true);
        PassengerTools agents = new(window);
        window.OpenFile(path);
        TypeOnLineFive(window);
        window.EditorArea.SaveAll();
        Ui.Settle();
        string[] asked = Started(null, string.Empty, () =>
        {
            window.Perform(AppActions.CompareWithBranch);
            ChooseSide(window);
            OpenDiffs.Landed(window, $"Shop.cs beside {Side}'s").Close();
            Assert.NotNull(Ui.Await(window.ShowHistoryAsync(path), "Shop.cs's history"));
            Ui.Await(Waited(window.ToggleAnnotationsAsync(window.EditorArea.Active!)), "Shop.cs's annotations");
            window.Activate();
            Ui.Await(agents.VcsStatus(named), "vcs_status of Shop.cs");
            Ui.Await(agents.VcsLog(path: named), "vcs_log of Shop.cs");
            Ui.Await(agents.VcsCommit("Changed", paths: [named]), "a commit of Shop.cs");
            Assert.True(Ui.Await(window.GetFromAsync(Side, Side, [(path, path, null)]), $"Shop.cs taken from {Side}").Succeeded, $"Get from Branch said '{window.Status}'");
            window.OpenFile(notes);
            Ui.Settle();
            window.Perform(AppActions.AddToGitIgnore);
            Ui.WaitFor(() => File.Exists(Path.Combine(folder, ".gitignore")), () => $"Notes.txt ignored, where the status bar says '{window.Status}'");
            Ui.Await(window.Vcs.RefreshAsync(), "the status with Notes.txt ignored");
            Ui.Await(Waited(window.GoToIgnoringLineAsync(notes)), "the line ignoring Notes.txt");
        });
        // A command would ask from the file's own folder; the window looks for its repository from the top as it hears Git move.
        string[] looked = [.. asked.Where(c => c.Contains("--show-toplevel", StringComparison.Ordinal) && !c.StartsWith($"{Path.GetFileName(folder)}: ", StringComparison.Ordinal))];
        Assert.True(asked.Any(c => c.Contains("check-ignore", StringComparison.Ordinal)) && looked.Length == 0,
            $"Commands on files of the one repository there is asked which holds them, by git {Said(looked)}");
        window.Close();
    }

    /// <summary>A folder holding a repository below its own, in one window: each step leaves the files as it found them.
    /// Another in TFVC's own store is none of the person's.</summary>
    [AvaloniaFact]
    public void A_file_is_its_own_repositorys_wherever_it_lies_and_moves()
    {
        TestFolders.Write(folder, "Shop.cs", Code("Shop"));
        TestFolders.Write(folder, ".gitignore", Ignored);
        TestFolders.Write(Lib, "Lib.cs", Code("Lib"));
        string stored = Path.Combine(folder, "$tf", "1");
        TestFolders.Write(stored, "Kept.cs", Code("Kept"));
        TestGit.Init(folder);
        TestGit.Init(Lib);
        TestGit.Init(stored);
        MainWindow window = Ui.OpenFolder(folder, languageServer: false);
        Ui.Landed(() => window.Session.Others.Count == 1 && window.Session.Others[0].Repository is not null, "the second repository found");
        VcsController inner = window.Session.Others[0];
        // Undo of a command on files asks first.
        window.Confirm = (_, _, _) => Task.FromResult(true);

        Flow.Step("a changed file is coloured in the Explorer by its own repository until it is put back", () => A_changed_file_is_coloured_by_its_own_repository_until_it_is_put_back(window, inner));
        Flow.Step("a bar's popup and Rollback Lines put back what the file's own repository has", () => A_bars_popup_and_rollback_lines_put_back_what_the_files_own_repository_has(window, inner));
        Flow.Step("a file moved inside the second repository moves in that ones index alone", () => A_file_moved_inside_the_second_repository_moves_in_that_ones_index_alone(window, inner));
        Flow.Step("a file moved to another repository is in neither index and its bars are of the one it came to", () => A_file_moved_to_another_repository_is_in_neither_index_and_its_bars_are_of_the_one_it_came_to(window, inner));
        Flow.Step("the second repository's Git taken away leaves every file to the folder's own until it is back", () => The_second_repositorys_Git_taken_away_leaves_every_file_to_the_folders_own_until_it_is_back(window, inner));
        Flow.Step("the second repository's Git kept elsewhere is let go and found by the file naming it", () => The_second_repositorys_Git_kept_elsewhere_is_let_go_and_found_by_the_file_naming_it(window, inner));
        Flow.Step("the second repository's folder renamed and put back has its files' bars again", () => The_second_repositorys_folder_renamed_and_put_back_has_its_files_bars_again(window, inner));

        // A branch of one name in each, whose commit in the folder's own has nothing of lib.
        TestGit.Run(folder, "branch", Side);
        string blob = TestGit.Feed(Lib, SideCode, "hash-object", "-w", "--stdin").Trim();
        string tree = TestGit.Feed(Lib, $"100644 blob {blob}\tLib.cs\n", "mktree").Trim();
        TestGit.Run(Lib, "branch", Side, TestGit.Run(Lib, "commit-tree", tree, "-p", "HEAD", "-m", "Side").Trim());
        Flow.Step("Get from Branch takes the version of the file's own repository and trashes no file another holds", () => Get_from_Branch_takes_the_files_own_repositorys_version(window));
        Flow.Step("Compare with Branch compares with the branch of the file's own repository", () => Compare_with_Branch_compares_with_the_files_own_repositorys_branch(window));
        Flow.Step("Compare with Revision lists the commits of the file's own repository", () => Compare_with_Revision_lists_the_files_own_repositorys_commits(window));
        Flow.Step("Stage and Unstage in a file's diff are of the index of its own repository, each one command of Undo", () => Staging_in_a_diff_is_in_the_files_own_repositorys_index(window, inner));
        Flow.Step("Show History and for Selection say which repository a file is in where the Git window has none of it", () => Show_History_says_which_repository_a_file_is_in(window));
        Flow.Step("Add to .gitignore and Go to Ignoring Line are of the .gitignore of the file's own repository", () => Ignoring_is_of_the_files_own_repositorys_gitignore(window, inner));
        Flow.Step("Annotate, its menu item and a blamed line's commit are of the file's own repository", () => Annotations_are_of_the_files_own_repository(window, inner));
        Flow.Step("coming back in front reads every repository and its open files again", () => Coming_back_in_front_reads_every_repository_again(window, inner));
        Flow.Step("an agent's vcs_status and vcs_log answer of the file's own repository, naming it", () => An_agents_status_and_log_are_of_the_files_own_repository(window));
        Flow.Step("an agent's vcs_commit commits in the file's own repository, and refuses files of two", () => An_agents_commit_is_in_the_files_own_repository_and_of_one_alone(window, inner));
        Flow.Step("an agent's vcs_resolve resolves a conflict of the file's own repository", () => An_agents_resolve_is_of_the_files_own_repository(window, inner));
        Flow.Step("a file of a repository the window does not follow is read of it and changed by no command", () => A_file_of_a_repository_not_followed_is_read_of_it_and_changed_by_no_command(window));
        Flow.Step("the folder's own repository, back unheard, is found by an agent's call as the folder's own", () => The_folders_own_repository_back_unheard_is_found_by_an_agents_call(window));
        window.Close();
    }

    private void A_changed_file_is_coloured_by_its_own_repository_until_it_is_put_back(MainWindow window, VcsController inner)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        window.ExplorerView.Reveal(path);
        Ui.Settle();
        ChangeKind? Colour() => window.ExplorerView.Tree.Rows.Single(r => r.Path == path).Change;
        Assert.Null(Colour());
        File.WriteAllText(path, Code("Lib").Replace("count++", "count += 2", StringComparison.Ordinal));
        Ui.Await(inner.RefreshAsync(), "lib's status");
        Ui.WaitFor(() => Colour() == ChangeKind.Modified, () => $"Lib.cs coloured as modified, where the Explorer has it {Colour()?.ToString() ?? "unchanged"}");
        File.WriteAllText(path, Code("Lib"));
        Ui.Await(inner.RefreshAsync(), "lib's status again");
        Ui.WaitFor(() => Colour() is null, () => $"Lib.cs coloured as unchanged once put back, where the Explorer has it {Colour()}");
    }

    private void A_bars_popup_and_rollback_lines_put_back_what_the_files_own_repository_has(MainWindow window, VcsController inner)
    {
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        Ui.Settle();
        CodeEditor editor = window.EditorArea.CodeEditor;
        OpenDocument document = window.EditorArea.Active!;
        TypeOnLineFive(window);
        Ui.Landed(() => document.ChangeMarks.Count == 1, "a change bar on line 5 of Lib.cs");
        int compared = inner.Comparisons;

        // Neither asks git anything: the comparison the bar is drawn from is the one they show and put back.
        string[] asked = Started(null, "cat-file", () =>
        {
            Ui.Click(editor, editor.GutterColumnPoint(editor.Gutter!.Changes, 4), settle: false);
            Ui.Landed(() => window.Popup is ChangePopup, "the popup of the change in Lib.cs");
            Assert.Equal("    void Add() { count++; }", ((ChangePopup)window.Popup!).Before);
            Ui.Press(window, "ESCAPE");
            window.Perform(AppActions.RollbackLines);
            Ui.WaitFor(() => document.Text.Snapshot.ToString() == Code("Lib"), () => $"Rollback Lines to put Lib.cs back as committed, where the status bar says '{window.Status}'");
        });
        Assert.True(asked.Length == 0 && inner.Comparisons <= compared + 1, $"The popup and Rollback Lines read the committed text again: git {Said(asked)}");
        window.EditorArea.SaveAll();
        Ui.Landed(() => document.ChangeMarks.Count == 0 && inner.Changes.Count == 0, "Lib.cs unchanged again");
    }

    private void A_file_moved_inside_the_second_repository_moves_in_that_ones_index_alone(MainWindow window, VcsController inner)
    {
        string at = Path.Combine(Lib, "Lib.cs");
        string to = Path.Combine(Lib, "Book.cs");
        OpenDocument document = window.EditorArea.Active!;
        (string outer, string held) before = (Index(folder), Index(Lib));
        string[] writes = Started(null, "update-index", () =>
        {
            string go = HoldIndexWrites();
            Task<Words?> renaming = window.RenameAsync(at, "Book.cs");
            PassengerTools agents = new(window);
            Task<string> saving = agents.SaveAll();
            try
            {
                // An agent's question asked after it, which waits for no index, is answered while git still writes lib's.
                Ui.AwaitPumped(agents.IdeActions(AppActions.FocusEditor), "an agent's question");
                Assert.False(saving.IsCompleted, "An agent was answered before lib's index had the move, so the git status it runs next may show a file deleted and a new one");
            }
            finally
            {
                File.WriteAllText(go, string.Empty);
            }
            Ui.Await(saving, "an agent's Save All");
            Assert.Null(Ui.Await(renaming, "the rename"));
            // The hook would have every later write in lib wait too.
            File.Delete(Path.Combine(Lib, ".git", "hooks", "post-index-change"));
            Assert.Equal("R  Lib.cs -> Book.cs", TestGit.Run(Lib, "status", "--porcelain").Trim());
        });
        Assert.True(writes.Length == 1 && writes[0].StartsWith("lib:", StringComparison.Ordinal), $"A move inside lib wrote the index by git {Said(writes)}, where lib's own is written once");
        Assert.True(Index(folder) == before.outer, "A move inside lib changed the folder's own index");
        Ui.WaitFor(() => inner.Changes is [{ Kind: ChangeKind.Renamed }], () => $"Book.cs listed as renamed, where lib lists {Listed(inner)}");
        Assert.True(document.Path == to && document.ChangeMarks.Count == 0, "Book.cs, moved and not edited, has change bars");
        TypeOnLineFive(window);
        Ui.Landed(() => document.ChangeMarks is [{ Line: 4 }], "a bar on the one line changed since the commit has it at Lib.cs");
        Ui.Run(window, EditorActions.Undo);
        window.EditorArea.SaveAll();

        TakeBack(window, "the rename", from: to, () => File.Exists(at));
        Ui.WaitFor(() => inner.Changes.Count == 0, () => $"lib unchanged once the rename is undone, where it lists {Listed(inner)}");
        Assert.True(Index(Lib) == before.held, "Undo left the move in lib's index");
    }

    private void A_file_moved_to_another_repository_is_in_neither_index_and_its_bars_are_of_the_one_it_came_to(MainWindow window, VcsController inner)
    {
        string at = Path.Combine(folder, "Shop.cs");
        string to = Path.Combine(Lib, "Shop.cs");
        window.OpenFile(at);
        OpenDocument document = window.EditorArea.Active!;
        Ui.Landed(() => window.Vcs.BlameOf(document) is not null, "Shop.cs blamed for its signposts' authors");
        Assert.True(Ui.Await(window.Vcs.AnnotateAsync(document), "Shop.cs annotated"));
        (string outer, string held) before = (Index(folder), Index(Lib));
        string[] writes = Started(null, "update-index", () =>
        {
            Assert.Single(Ui.Await(window.PutAsync([at], Lib, copy: false), "the move into lib"));
            Ui.Await(window.Session.MovesIndexed, "any move in an index");
            Ui.WaitFor(() => inner.Changes is [{ Kind: ChangeKind.Unversioned }] && window.Vcs.Changes is [{ Kind: ChangeKind.Deleted }],
                () => $"Shop.cs new in lib and gone from the folder's own, where lib lists {Listed(inner)} and the folder's own {Listed(window.Vcs)}");
        });
        Assert.True(writes.Length == 0 && (Index(folder), Index(Lib)) == before, $"A move from one repository to another was written to an index by git {Said(writes)}: a commit there would hold a file the other tracks");
        Assert.True(document.Path == to && window.Session.VcsFor(document) == inner, "Shop.cs, now lib's, still follows the folder's own repository");
        Assert.False(window.Vcs.IsAnnotated(document) || document.GutterAnnotations.Count > 0, "Shop.cs keeps the annotations of the repository it left");
        TypeOnLineFive(window);
        Ui.Settle();
        Assert.Contains("public void Add()", document.Text.Snapshot.ToString(), StringComparison.Ordinal);
        Assert.True(document.ChangeMarks.Count == 0, "Shop.cs, which lib's last commit has not, has bars against another repository's");
        Ui.Run(window, EditorActions.Undo);
        window.EditorArea.SaveAll();

        TakeBack(window, "the move", from: to, () => File.Exists(at));
        Ui.WaitFor(() => inner.Changes.Count == 0 && window.Vcs.Changes.Count == 0, () => $"both unchanged once the move is undone, where lib lists {Listed(inner)} and the folder's own {Listed(window.Vcs)}");
        Assert.True((Index(folder), Index(Lib)) == before, "Undo of a move between repositories changed an index");
        Assert.True(window.Session.VcsFor(document) == window.Vcs, "Shop.cs, back in the folder's own repository, still follows lib");
        Ui.Landed(() => window.Vcs.BlameOf(document) is not null, "Shop.cs blamed again for its signposts' authors once it is back");
    }

    private void The_second_repositorys_Git_taken_away_leaves_every_file_to_the_folders_own_until_it_is_back(MainWindow window, VcsController inner)
    {
        string held = Path.Combine(Lib, "Lib.cs");
        string at = Path.Combine(folder, "Shop.cs");
        string to = Path.Combine(folder, "Store.cs");
        string git = Path.Combine(Lib, ".git");
        string aside = Path.Combine(folder, ".git", "lib");
        window.OpenFile(held);
        OpenDocument left = window.EditorArea.Active!;
        window.OpenFile(at);
        OpenDocument document = window.EditorArea.Active!;
        Assert.True(Ui.Await(window.Vcs.AnnotateAsync(document), "Shop.cs annotated"));
        // The folder's own lists lib's files once they are its to list.
        string ignore = Path.Combine(folder, ".gitignore");
        File.WriteAllText(ignore, Ignored.Replace("/lib/\n", string.Empty, StringComparison.Ordinal));
        Directory.Move(git, aside);
        Ui.WaitFor(() => inner.Repository is null && window.Vcs.Changes.Any(c => c.Path == held), () => $"Lib.cs listed by the folder's own, where that lists {Listed(window.Vcs)} and lib is {(inner.Repository is null ? "gone" : "still found")}");
        Assert.True(window.Session.VcsFor(left) == window.Vcs, "Lib.cs, the folder's own with lib's Git gone, still follows that");

        string[] writes = Started(null, "update-index", () =>
        {
            Assert.Null(Ui.Await(window.RenameAsync(at, "Store.cs"), "the rename"));
            Ui.Await(window.Session.MovesIndexed, "the move in the index");
        });
        Assert.True(writes.Length == 1 && window.Session.VcsFor(document) == window.Vcs && window.Vcs.IsAnnotated(document),
            $"Shop.cs, renamed in the folder's own repository, lost its annotations or follows the one gone, its index written by git {Said(writes)}");
        TakeBack(window, "the rename", from: to, () => File.Exists(at));

        // Back a part at a time, as one copied is, and looked at too early: a save in lib has it looked for again.
        string late = Path.Combine(folder, ".git", "lib-HEAD");
        File.Move(Path.Combine(aside, "HEAD"), late);
        bool heard = false;
        window.FolderWatcher!.Changed += (_, changes) => heard |= changes.Paths.Contains(git);
        Directory.Move(aside, git);
        Ui.WaitFor(() => heard, "lib's Git heard to be back");
        Ui.Await(inner.RefreshAsync(), "the second repository looked for");
        Assert.True(inner.Repository is null, "A second repository was found with its Git half there");
        File.Move(late, Path.Combine(git, "HEAD"));
        window.OpenFile(held);
        TypeOnLineFive(window);
        window.EditorArea.SaveAll();
        Ui.WaitFor(() => inner.Repository is not null, "the second repository found again once a file in it is saved");
        Ui.Run(window, EditorActions.Undo);
        window.EditorArea.SaveAll();
        Assert.True(window.Session.VcsFor(left) == inner && window.Session.VcsFor(document) == window.Vcs, "An open file follows another repository than the one holding it");
        Ui.WaitFor(() => !window.Vcs.Changes.Any(c => c.Path == held), () => $"Lib.cs listed by lib alone again, where the folder's own lists {Listed(window.Vcs)}");
        File.WriteAllText(ignore, Ignored);
    }

    private void The_second_repositorys_Git_kept_elsewhere_is_let_go_and_found_by_the_file_naming_it(MainWindow window, VcsController inner)
    {
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        OpenDocument document = window.EditorArea.Active!;
        string named = Path.Combine(Lib, ".git");
        string elsewhere = Path.Combine(folder, ".git", "lib");
        string aside = Path.Combine(folder, ".git", "lib-named");
        TestGit.Run(Lib, "init", "-q", "--separate-git-dir", elsewhere);
        Ui.WaitFor(() => inner.Repository is { } its && PathNames.Same(its.GitDir, elsewhere), () => $"lib's Git found elsewhere, where it is at {inner.Repository?.GitDir ?? "no place"}");
        File.Move(named, aside);
        Ui.WaitFor(() => inner.Repository is null, "the second repository let go with the file naming its Git gone");
        Assert.True(window.Session.VcsFor(document) == window.Vcs, "Lib.cs, the folder's own with lib's Git gone, still follows that");
        File.Move(aside, named);
        Ui.WaitFor(() => inner.Repository is not null, "the second repository found again once the file naming its Git is back");
        Assert.True(window.Session.VcsFor(document) == inner, "Lib.cs, lib's again, follows another repository");
        File.Delete(named);
        Directory.Move(elsewhere, named);
        Ui.WaitFor(() => inner.Repository is { } its && PathNames.Same(its.GitDir, named), () => $"lib's Git found in lib again, where it is at {inner.Repository?.GitDir ?? "no place"}");
    }

    private void The_second_repositorys_folder_renamed_and_put_back_has_its_files_bars_again(MainWindow window, VcsController inner)
    {
        string away = Path.Combine(folder, "lib2");
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        Ui.Settle();
        OpenDocument document = window.EditorArea.Active!;
        Assert.Null(Ui.Await(window.RenameAsync(Lib, "lib2"), "the folder's rename"));
        Assert.Equal(Path.Combine(away, "Lib.cs"), document.Path);
        Ui.WaitFor(() => inner.Repository is null, "the second repository found gone from its folder");
        Assert.True(window.Session.VcsFor(document) == window.Vcs, "Lib.cs, in a folder of the folder's own repository now, still follows the one gone");

        TakeBack(window, "the folder's rename", from: away, () => Directory.Exists(Lib));
        Ui.WaitFor(() => inner.Repository is not null, "the second repository found again, with nothing in it saved");
        Assert.True(window.Session.VcsFor(document) == inner, "Lib.cs, back in lib, follows another repository");
        TypeOnLineFive(window);
        Ui.Landed(() => document.ChangeMarks is [{ Line: 4 }], "the bar of the line changed once lib is back");
        Ui.Run(window, EditorActions.Undo);
        window.EditorArea.SaveAll();
    }

    private void Get_from_Branch_takes_the_files_own_repositorys_version(MainWindow window)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        window.OpenFile(path);
        Assert.True(window.Perform(AppActions.GetFromBranch), window.Status);
        ChooseSide(window);
        Ui.WaitFor(() => !File.Exists(path) || File.ReadAllText(path) != Code("Lib"), () => $"Lib.cs taken from {Side}, where the status bar says '{window.Status}'");
        Assert.True(File.Exists(path), $"Get from Branch sent Lib.cs to the Trash, as the folder's own {Side} has no such file");
        Assert.Equal(SideCode, File.ReadAllText(path));
        UndoInLib(window, "Get from Branch");

        // From the Git window, whose revisions are the folder's own.
        VcsOutcome other = Ui.Await(window.GetFromAsync(Side, Side, [(path, path, null)]), "Lib.cs asked of the folder's own branch");
        Assert.True(!other.Succeeded && File.Exists(path), $"A revision of the folder's own repository, which has nothing of lib, sent Lib.cs to the Trash: {other.Message}");
        Assert.Equal(InLib, other.Message);
    }

    private void Compare_with_Branch_compares_with_the_files_own_repositorys_branch(MainWindow window)
    {
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        Assert.True(window.Perform(AppActions.CompareWithBranch), window.Status);
        ChooseSide(window);
        IDiffHost diff = OpenDiffs.Landed(window, $"Lib.cs beside {Side}'s");
        Assert.Equal(SideCode, OpenDiffs.ViewOf(diff).Left.Document.Snapshot.ToString());
        diff.Close();
    }

    private void Compare_with_Revision_lists_the_files_own_repositorys_commits(MainWindow window)
    {
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        TypeOnLineFive(window);
        Assert.True(window.Perform(AppActions.CompareWithRevision), window.Status);
        Ui.Settle();
        ChoicePopup popup = Assert.IsType<ChoicePopup>(window.Popup);
        Assert.True(popup.Rows.Count == 1, $"Compare with Revision of Lib.cs, which one commit of lib made, lists {popup.Rows.Count}");
        Ui.Press(window, "ENTER");
        IDiffHost diff = OpenDiffs.Landed(window, "Lib.cs beside its commit's");
        DiffView view = OpenDiffs.ViewOf(diff);
        Assert.True(view.Left.Document.Snapshot.ToString() == Code("Lib") && view.Hunks.Count == 1, "Lib.cs was compared with other than its commit's text");
        diff.Close();
        UndoInLib(window, "what was typed");
    }

    private void Staging_in_a_diff_is_in_the_files_own_repositorys_index(MainWindow window, VcsController inner)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        (string outer, string held) before = (Index(folder), Index(Lib));
        window.OpenFile(path);
        TypeOnLineFive(window);
        window.EditorArea.SaveAll();
        Ui.WaitFor(() => inner.Changes is [{ Staged: StagedState.None }], () => $"Lib.cs listed as changed, where lib lists {Listed(inner)}");
        Assert.True(window.Perform(AppActions.ShowDiff), window.Status);
        IDiffHost diff = OpenDiffs.Landed(window, "Lib.cs's diff");
        DiffView view = OpenDiffs.ViewOf(diff);
        Ui.WaitFor(() => view.HeldAt(0) == false, "the diff to know lib's index holds none of its change");
        view.Right.Focus();
        view.Right.GoTo(new TextPosition(4, 5));
        Ui.Landed(() => view.Right.IsKeyboardFocusWithin, "the diff's side of the file to have the keys");
        Ui.Press(OpenDiffs.KeysOf(diff), Ui.Shortcut(AppActions.Stage));
        Ui.WaitFor(() => view.HeldAt(0) == true, () => $"the change held by lib's index once Stage's keys staged it, where the status bar says '{window.Status}'");
        string staged = Index(Lib);
        Assert.True(staged != before.held && Index(folder) == before.outer, "Stage in Lib.cs's diff left lib's index as it was, or wrote the folder's own");
        Ui.Press(OpenDiffs.KeysOf(diff), Ui.Shortcut(AppActions.Stage));
        Ui.WaitFor(() => view.HeldAt(0) == false, () => $"the change taken out of lib's index by the same keys, where the status bar says '{window.Status}'");
        Assert.Equal(before.held, Index(Lib));
        diff.Close();

        TakeBack(window, "the unstage", from: path, () => inner.Changes is [{ Staged: StagedState.Whole }]);
        Assert.Equal(staged, Index(Lib));
        TakeBack(window, "the stage", from: path, () => inner.Changes is [{ Staged: StagedState.None }]);
        Assert.True((Index(folder), Index(Lib)) == before, "Undo of a stage in Lib.cs's diff left an index changed");
        UndoInLib(window, "what was typed");
        Ui.WaitFor(() => inner.Changes.Count == 0, () => $"lib unchanged again, where it lists {Listed(inner)}");
    }

    private void Show_History_says_which_repository_a_file_is_in(MainWindow window)
    {
        string shop = Path.Combine(folder, "Shop.cs");
        string said = VcsWords.InAnotherRepository("Lib.cs", "lib").Shown;
        foreach (string action in (string[])[AppActions.ShowHistory, AppActions.ShowHistoryForSelection])
        {
            window.OpenFile(shop);
            Assert.NotNull(Ui.Await(window.ShowHistoryAsync(shop), "Shop.cs's history"));
            window.OpenFile(Path.Combine(Lib, "Lib.cs"));
            Assert.NotEqual(said, window.Status);
            Assert.True(window.Perform(action), window.Status);
            Ui.WaitFor(() => window.Status == said, () => $"{action} of Lib.cs, none of the Git window's repository, refused saying so, where the status bar says '{window.Status}'");
        }
        Assert.Null(Ui.Await(window.ShowHistoryAsync(Path.Combine(Lib, "Lib.cs")), "Lib.cs's history"));
    }

    private void Ignoring_is_of_the_files_own_repositorys_gitignore(MainWindow window, VcsController inner)
    {
        string notes = TestFolders.Write(Lib, "Notes.txt", "notes\n");
        string ignore = Path.Combine(Lib, ".gitignore");
        Ui.Await(inner.RefreshAsync(), "lib's status");
        window.OpenFile(notes);
        Assert.True(window.Perform(AppActions.AddToGitIgnore), $"Add to .gitignore is greyed on a file lib does not track: {window.Status}");
        Ui.WaitFor(() => File.Exists(ignore), () => $"a line of lib's own .gitignore, where the status bar says '{window.Status}'");
        Assert.Equal("/Notes.txt\n", File.ReadAllText(ignore));
        Assert.Equal(Ignored, File.ReadAllText(Path.Combine(folder, ".gitignore")));
        Ui.WaitFor(() => inner.Changes is [{ Name: ".gitignore" }], () => $"Notes.txt ignored by lib, where it lists {Listed(inner)}");

        window.OpenFile(notes);
        Assert.True(window.Perform(AppActions.GoToIgnoringLine), window.Status);
        Ui.WaitFor(() => window.EditorArea.Active?.Name == ".gitignore", () => $"the line ignoring Notes.txt opened, where the status bar says '{window.Status}'");
        Assert.True(window.EditorArea.Active!.Path == ignore, $"Go to Ignoring Line went to {window.EditorArea.Active.Path}, which decides nothing in lib");
        // lib's top is a folder of the folder's own, whose .gitignore leaves it out.
        Ui.Await(Waited(window.GoToIgnoringLineAsync(Lib)), "the line ignoring lib");
        Assert.Equal(Path.Combine(folder, ".gitignore"), window.EditorArea.Active!.Path);

        TakeBack(window, "the line added", from: notes, () => !File.Exists(ignore));
        File.Delete(notes);
        Ui.Await(inner.RefreshAsync(), "lib's status again");
        Ui.WaitFor(() => inner.Changes.Count == 0, () => $"lib unchanged again, where it lists {Listed(inner)}");
    }

    private void Annotations_are_of_the_files_own_repository(MainWindow window, VcsController inner)
    {
        window.OpenFile(Path.Combine(Lib, "Lib.cs"));
        Ui.Settle();
        CodeEditor editor = window.EditorArea.CodeEditor;
        OpenDocument document = window.EditorArea.Active!;
        Assert.True(window.Perform(AppActions.Annotate), window.Status);
        Ui.Landed(() => inner.IsAnnotated(document) && document.GutterAnnotations.Count > 0, $"Lib.cs's annotations, where the status bar says '{window.Status}'");
        string commit = TestGit.Run(Lib, "rev-parse", "HEAD").Trim();
        Assert.Equal(commit, inner.BlameOf(document)![0].Hash);

        Ui.Click(editor, new Avalonia.Point(10, editor.PointOf(0).Y + (editor.LineHeight / 2)), settle: false);
        Ui.WaitFor(() => window.Status?.Contains(GitHashes.Short(commit)!, StringComparison.Ordinal) == true, () => $"the commit of Lib.cs's first line said, where the status bar says '{window.Status}'");
        Assert.True(window.GitLog.Selected?.Hash != commit, "The Git window's log, the folder's own repository's, chose a commit of lib's");

        // The gutter's menu, whose last item closes them, as they are open in lib.
        Ui.RightClick(editor, editor.GutterColumnPoint(editor.Gutter!.Changes, 1));
        ContextMenu menu = window.OpenContextMenu ?? throw new Xunit.Sdk.XunitException("A right-click on the gutter opened no menu");
        Ui.Choose(menu, VcsWords.CloseAnnotations.Shown);
        Ui.WaitFor(() => !inner.IsAnnotated(document) && document.GutterAnnotations.Count == 0, "Lib.cs's annotations closed from the gutter's menu");
    }

    private void Coming_back_in_front_reads_every_repository_again(MainWindow window, VcsController inner)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        window.OpenFile(path);
        OpenDocument document = window.EditorArea.Active!;
        window.Hide();
        using (window.FolderWatcher!.Deaf())
        {
            File.WriteAllText(path, SideCode);
            window.Show();
            window.Activate();
            Ui.WaitFor(() => document.Text.Snapshot.ToString() == SideCode && inner.Changes is [{ Kind: ChangeKind.Modified }],
                () => $"Lib.cs, written while the window was behind and unheard, taken from disk and listed as changed as the window came back, where lib lists {Listed(inner)}");
            File.WriteAllText(path, Code("Lib"));
        }
        window.Activate();
        Ui.WaitFor(() => document.Text.Snapshot.ToString() == Code("Lib") && inner.Changes.Count == 0, () => $"Lib.cs as committed again, where lib lists {Listed(inner)}");
    }

    private void An_agents_status_and_log_are_of_the_files_own_repository(MainWindow window)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        string named = Path.Combine("lib", "Lib.cs");
        PassengerTools agents = new(window);
        // Open, its text would be the editor's, which follows the disk in a while.
        window.EditorArea.CloseAll();
        File.WriteAllText(path, SideCode);
        string diff = Assert.IsType<string>(Ui.Await(agents.VcsStatus(named), "vcs_status of Lib.cs"));
        Assert.True(diff.Contains(Lib, StringComparison.Ordinal) && diff.Contains("-    void Add() { count++; }", StringComparison.Ordinal),
            $"vcs_status of a file of lib is not its change since lib's last commit, or names no other repository:\n{diff}");
        Passenger.App.Mcp.VcsStatus held = Assert.IsType<Passenger.App.Mcp.VcsStatus>(Ui.Await(agents.VcsStatus("lib"), "vcs_status of lib"));
        Assert.True(held.Repository == Lib && held.Changes is [{ Kind: "modified" }], $"vcs_status of lib is of {held.Repository ?? "the folder's own"}, with {held.Changes.Count} changes");
        Assert.Null(Assert.IsType<Passenger.App.Mcp.VcsStatus>(Ui.Await(agents.VcsStatus(), "the folder's own status")).Repository);
        File.WriteAllText(path, Code("Lib"));

        ModelContextProtocol.Protocol.CallToolResult log = Ui.Await(agents.VcsLog(path: named), "vcs_log of Lib.cs");
        string said = string.Join('\n', log.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        Assert.True(said.Contains(TestGit.Run(Lib, "rev-parse", "HEAD").Trim()[..7], StringComparison.Ordinal), $"vcs_log of a file of lib lists no commit of lib's: {said}");
    }

    private void An_agents_commit_is_in_the_files_own_repository_and_of_one_alone(MainWindow window, VcsController inner)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        string named = Path.Combine("lib", "Lib.cs");
        string own = TestGit.Run(folder, "rev-parse", "HEAD");
        string first = TestGit.Run(Lib, "rev-parse", "HEAD");
        PassengerTools agents = new(window);
        // Open, its text would be the editor's, which follows the disk in a while.
        window.EditorArea.CloseAll();
        File.WriteAllText(path, SideCode);
        Assert.Equal(VcsWords.InAnotherRepository("Shop.cs", Path.GetFileName(folder)).English,
            Refused(() => Ui.Await(agents.VcsCommit("Both", paths: [named, "Shop.cs"]), "a commit of two repositories' files")));
        Assert.True(TestGit.Run(Lib, "rev-parse", "HEAD") == first, "A commit refused was made in lib");
        Ui.Await(agents.VcsCommit(paths: [named], stage: true), "Lib.cs staged");
        Assert.Equal("M  Lib.cs", TestGit.Run(Lib, "status", "--porcelain").Trim());
        Ui.Await(agents.VcsCommit("The agent's", paths: [named]), "the agent's commit");
        Assert.Equal("The agent's", TestGit.Run(Lib, "log", "-1", "--format=%s").Trim());
        Assert.True(TestGit.Run(folder, "rev-parse", "HEAD") == own, "A commit of lib's file moved the folder's own HEAD");
        TestGit.Run(Lib, "reset", "-q", "--hard", first.Trim());
        Ui.Await(inner.RefreshAsync(), "lib's status again");
        Assert.True(inner.Changes.Count == 0 && File.ReadAllText(path) == Code("Lib"), $"lib is not as it was, listing {Listed(inner)}");
    }

    private void An_agents_resolve_is_of_the_files_own_repository(MainWindow window, VcsController inner)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        string mine = TestGit.Run(Lib, "rev-parse", "HEAD:Lib.cs").Trim();
        string theirs = TestGit.Run(Lib, "rev-parse", $"{Side}:Lib.cs").Trim();
        TestGit.Feed(Lib, $"0 {new string('0', mine.Length)}\tLib.cs\n100644 {mine} 1\tLib.cs\n100644 {mine} 2\tLib.cs\n100644 {theirs} 3\tLib.cs\n", "update-index", "--index-info");
        PassengerTools agents = new(window);
        window.EditorArea.CloseAll();
        Ui.Await(agents.VcsResolve(Path.Combine("lib", "Lib.cs"), take: "theirs"), "Lib.cs resolved");
        Assert.True(File.ReadAllText(path) == SideCode && inner.Conflicts.Count == 0, "vcs_resolve left Lib.cs in conflict, or as it was");
        TestGit.Run(Lib, "reset", "-q", "--hard");
        Ui.Await(inner.RefreshAsync(), "lib's status again");
        Assert.True(inner.Changes.Count == 0, $"lib is not as it was, listing {Listed(inner)}");
    }

    private void A_file_of_a_repository_not_followed_is_read_of_it_and_changed_by_no_command(MainWindow window)
    {
        string late = Path.Combine(folder, "late");
        string path = TestFolders.Write(late, "Late.cs", Code("Late"));
        string named = Path.Combine("late", "Late.cs");
        TestGit.Init(late);
        TestFolders.Write(late, "Late.cs", Code("Later"));
        string elsewhere = VcsWords.InAnotherRepository("Late.cs", "late").English;
        window.OpenFile(path);
        Assert.True(window.Perform(AppActions.GetFromBranch), window.Status);
        Ui.WaitFor(() => window.Popup is ChoicePopup || window.Status == VcsWords.InAnotherRepository("Late.cs", "late").Shown, () => $"Get from Branch answered, where the status bar says '{window.Status}'");
        Assert.True(window.Popup is null, "Get from Branch offers the folder's own branches for a file that repository has nothing of");
        VcsOutcome taken = Ui.Await(window.GetFromAsync(Side, Side, [(path, path, null)]), "Late.cs asked of the folder's own branch");
        Assert.True(!taken.Succeeded && taken.Message == elsewhere && File.Exists(path), $"Get from Branch of a file the folder's own repository has nothing of: {taken.Message}");
        PassengerTools agents = new(window);
        Assert.Contains("class Later", Assert.IsType<string>(Ui.Await(agents.VcsStatus(named), "vcs_status of Late.cs")), StringComparison.Ordinal);
        Assert.Equal(elsewhere, Refused(() => Ui.Await(agents.VcsCommit("Late", paths: [named]), "a commit of Late.cs")));
        Assert.Equal(elsewhere, Refused(() => Ui.Await(agents.VcsResolve(named, take: "yours"), "Late.cs resolved")));
        window.EditorArea.CloseAll();
        TestFolders.Delete(late);
    }

    private void The_folders_own_repository_back_unheard_is_found_by_an_agents_call(MainWindow window)
    {
        string git = Path.Combine(folder, ".git");
        string aside = Path.Combine(folder, "$tf", "own-git");
        PassengerTools agents = new(window);
        foreach (string? path in (string?[])[null, "Shop.cs"])
        {
            using (window.FolderWatcher!.Deaf())
            {
                Directory.Move(git, aside);
                Ui.Await(window.Vcs.RefreshAsync(), "the folder's own repository looked for");
                Assert.True(window.Vcs.Repository is null, "The folder's own repository is held with its Git gone");
                Assert.NotEmpty(Refused(() => Ui.Await(agents.VcsStatus(path), "vcs_status with no repository")));
                Directory.Move(aside, git);
                object said = Ui.Await(agents.VcsStatus(path), "vcs_status once its Git is back");
                Assert.True(window.Vcs.Repository is not null, $"vcs_status of {path ?? "the folder"} left the window without the repository git reads again");
                Assert.True(said is Passenger.App.Mcp.VcsStatus { Repository: null } or string && !$"{said}".Contains(folder, StringComparison.Ordinal),
                    $"vcs_status of {path ?? "the folder"} took the folder's own repository for another: {said}");
            }
        }
    }

    /// <summary>The branch both repositories have, and lib's text of Lib.cs there.</summary>
    private const string Side = "side";
    private static readonly string SideCode = Code("Lib").Replace("count++", "count += 3", StringComparison.Ordinal);

    /// <summary>What a command of the folder's own repository says of lib's file.</summary>
    private static string InLib => VcsWords.InAnotherRepository("Lib.cs", "lib").English;

    /// <summary>What an agent's call was refused with.</summary>
    private static string Refused(Action call) => Assert.Throws<ModelContextProtocol.McpException>(call).Message;

    private static async Task<bool> Waited(Task work)
    {
        await work;
        return true;
    }

    /// <summary>Chooses <see cref="Side"/> in the popup of branches and tags just asked for.</summary>
    private static void ChooseSide(MainWindow window)
    {
        Ui.Settle();
        Assert.IsType<ChoicePopup>(window.Popup);
        window.KeyTextInput(Side);
        Ui.Settle();
        Ui.Press(window, "ENTER");
    }

    /// <summary>Types into the open file, whichever part of the window had the keys.</summary>
    private static void TypeOnLineFive(MainWindow window)
    {
        window.Perform(AppActions.FocusEditor);
        window.EditorArea.CodeEditor.GoTo(new TextPosition(4, 4));
        window.KeyTextInput("public ");
    }

    /// <summary>Undo with the file's row in the Explorer chosen, where it takes back the last command on files.</summary>
    private static void TakeBack(MainWindow window, string what, string from, Func<bool> back)
    {
        window.ExplorerView.Reveal(from);
        Ui.Settle();
        Ui.ClickRow(window, window.ExplorerView.Tree.Rows.Single(r => r.Path == from));
        Ui.Run(window, EditorActions.Undo);
        Ui.WaitFor(back, () => $"Undo to take {what} back, where the status bar says '{window.Status}'");
    }

    /// <summary>Undo in the editor of Lib.cs, whose own step a change of it alone is, saved as it was.</summary>
    private void UndoInLib(MainWindow window, string what)
    {
        string path = Path.Combine(Lib, "Lib.cs");
        window.OpenFile(path);
        window.Perform(AppActions.FocusEditor);
        Ui.Run(window, EditorActions.Undo);
        window.EditorArea.SaveAll();
        Ui.WaitFor(() => File.ReadAllText(path) == Code("Lib"), () => $"Undo to take {what} back in Lib.cs, where the status bar says '{window.Status}'");
    }

    /// <summary>Has lib's git, its index written, wait for a file, a minute at most, which is given: the write is surely
    /// under way while a test acts.</summary>
    private string HoldIndexWrites()
    {
        // Git runs a hook in the working tree's top folder.
        string hook = TestFolders.Write(Lib, ".git/hooks/post-index-change", "#!/bin/sh\ni=0\nwhile [ ! -f .git/go ] && [ $i -lt 600 ]; do sleep 0.1; i=$((i + 1)); done\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return Path.Combine(Lib, ".git", "go");
    }

    /// <summary>What a repository's index holds.</summary>
    private static string Index(string tree) => TestGit.Run(tree, "ls-files", "--stage");

    private static string Listed(VcsController vcs) => $"[{string.Join(", ", vcs.Changes.Select(c => $"{c.Name} ({c.Kind})"))}]";

    private static string Said(string[] commands) => $"[{string.Join("; ", commands)}]";

    /// <summary>The gits holding <paramref name="named"/> on their command line started while <paramref name="act"/> runs, in
    /// order, in one repository or, given none, in any of the test's (another class may run beside this one), each after its
    /// folder's name.</summary>
    private string[] Started(string? tree, string named, Action act)
    {
        ConcurrentQueue<string> heard = [];
        void Heard(object? sender, ChildStart start)
        {
            if (start.Folder.Length > 0 && start.Command.Contains(named, StringComparison.Ordinal) && PathNames.Canonical(start.Folder) is { } at
                && (tree is null ? PathNames.Within(at, folder) : PathNames.Same(at, tree)))
            {
                string command = start.Command[start.Command.IndexOf(named, StringComparison.Ordinal)..];
                heard.Enqueue(tree is null ? $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(start.Folder))}: {command}" : command);
            }
        }
        ChildProcesses.Started += Heard;
        try
        {
            act();
        }
        finally
        {
            ChildProcesses.Started -= Heard;
        }
        return [.. heard];
    }
}
