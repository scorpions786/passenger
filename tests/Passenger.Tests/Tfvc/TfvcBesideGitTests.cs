using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Passenger.App;
using Passenger.App.Explorer;
using Passenger.App.Settings;
using Passenger.App.ToolWindows;
using Passenger.App.Vcs;
using Passenger.App.Workspace;
using Passenger.Core;
using Passenger.Vcs;

namespace Passenger.Tests.Tfvc;

/// <summary>A TFVC workspace and a Git repository in one folder, either within the other or on the same one: whose colours,
/// versions and Refresh a file has. A workspace that is not known yet takes nothing from Git.</summary>
public sealed class TfvcBesideGitTests
{
    private const string A = "$/Shop/a.txt";
    private const string B = "$/Shop/b.txt";

    [AvaloniaFact]
    public void A_workspace_within_a_repository_has_its_own_files_once_it_is_known_and_Git_all_others()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        string outer = PathNames.Canonical(TestFolders.Create("tfvc-within-"));
        string own = Path.Combine(outer, "own.txt");
        string lib = Path.Combine(outer, "lib");
        (string a, string b) = (Path.Combine(lib, "a.txt"), Path.Combine(lib, "b.txt"));
        File.WriteAllText(own, "own\n");
        TestGit.Init(outer);
        File.WriteAllText(own, "edited\n");
        rig.Change(workspace =>
        {
            workspace.Folders = [new StandInFolder(TfvcRig.Project, StandInTfvc.Wire(lib))];
            workspace.Get();
        });
        rig.Pend(StandInChange.Put(A, "edited\n"));
        MainWindow window = Ui.OpenFolder(outer, languageServer: false);
        try
        {
            window.ExplorerView.Tree.Reveal(a);
            Ui.Landed(() => window.Vcs.Repository is not null, "the repository read");
            (string?, ChangeKind)[] gits = Coloured(window);

            Flow.Step("not signed in, nothing is known of the workspace's files, which stay Git's", () =>
            {
                window.ApplySettings(window.Settings with { Tfvc = true });
                Ui.Settle();
                Assert.Equal(TfvcStanding.SignedOut, TfvcWindowTests.Workspace(window).Standing);
                Assert.Equal([a, b, own], gits.Select(file => file.Item1));
                Assert.Equal(gits, Coloured(window));
                Assert.IsType<VcsController>(window.Session.VersionedBy(a));
            });

            Flow.Step("known, its files are coloured by its server's word alone", () =>
            {
                TfvcWindowTests.SignIn(window, rig);
                Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
                Assert.Equal([(a, ChangeKind.Modified), (own, ChangeKind.Modified)], Coloured(window));
                Assert.Same(TfvcWindowTests.Workspace(window), window.Session.VersionedBy(a));
                Assert.IsType<VcsController>(window.Session.VersionedBy(own));
            });

            Flow.Step("Refresh is of what the Commit window shows, and an agent's, who sees no window, of both", () =>
            {
                Assert.True(window.Perform(AppActions.ShowCommit), Ui.Said(window));
                window.CommitView.Show(CommitView.Page.Changes);
                Assert.Empty(rig.Requests(() => Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window))));
                Assert.Contains("QueryPendingSets", rig.Requests(() => Assert.Null(window.Actions.RunForAgent(AppActions.CommitRefresh))));

                Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
                Assert.Contains("QueryPendingSets", rig.Requests(() => Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window))));
                window.DockHost.Hide(ToolWindowIds.Commit);
                Assert.Empty(rig.Requests(() => Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window))));
            });

            Flow.Step("turned off, they are Git's again", () =>
            {
                window.ApplySettings(window.Settings with { Tfvc = false });
                Ui.Settle();
                Assert.Equal(gits, Coloured(window));
            });
        }
        finally
        {
            window.Close();
            TestFolders.Delete(outer);
        }
    }

    [AvaloniaFact]
    public void A_file_of_both_is_compared_with_the_version_of_whose_list_it_was_chosen_in()
    {
        const string Item = "$/Shop/vendor/x.txt";
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(Item, "the server's\n"));
        string file = rig.PathOf(Item);
        rig.Pend(StandInChange.Put(A, "edited\n"), StandInChange.Put(Item, "Git's\n"));
        TestGit.Init(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "mine\n");
        MainWindow window = Ui.OpenFolder(rig.Folder, languageServer: false);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true, OpenDiffsIn = DiffPlace.Tab });
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            Ui.WaitFor(() => window.Session.Others.Count == 1, "the repository within the workspace to be found");
            Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
            Ui.Settle();

            PendingChangesView pending = window.CommitView.Pending!;
            Assert.True(pending.Choose(file), "The file has no row among the workspace's changes");
            pending.FocusRows();
            Ui.Press(window, "ENTER");
            OpenDiffs.Landed(window, "the diff of the file chosen among the workspace's changes");
            Assert.Equal("the server's\n", Compared());

            Flow.Step("the tab that follows the choice takes the other version as the file is chosen in the other list", () =>
            {
                window.CommitView.Show(CommitView.Page.Changes);
                Ui.Landed(() => window.CommitView.Rows.OfType<CommitRow>().Any(), "the repository's changes");
                ListBox changes = window.CommitView.GetVisualDescendants().OfType<ListBox>().First(list => ReferenceEquals(list.ItemsSource, window.CommitView.Rows));
                Ui.Click(Ui.Row(changes, window.CommitView.Rows.OfType<CommitRow>().Single()));
                Ui.WaitFor(() => Compared() == "Git's\n", "the following diff to take Git's version");
                window.CommitView.Show(CommitView.Page.Pending);
                Ui.Settle();
                Assert.True(pending.Choose(rig.PathOf(A)) && pending.Choose(file), "A file has no row among the workspace's changes");
                Ui.WaitFor(() => Compared() == "the server's\n", "the following diff to take the workspace's version");
            });

            Flow.Step("Refresh of a repository within the workspace, its changes shown, asks the workspace's server nothing", () =>
            {
                window.CommitView.Show(CommitView.Page.Changes);
                Ui.Settle();
                Assert.Empty(rig.Requests(() => Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window))));
            });

            Flow.Step("opened again once the workspace is no longer shown, it is compared with Git's", () =>
            {
                Ui.Run(window, AppActions.CloseTab);
                window.ApplySettings(window.Settings with { Tfvc = false });
                Ui.Settle();
                Assert.True(window.Perform(AppActions.ReopenClosedTab), Ui.Said(window));
                OpenDiffs.Landed(window, "the diff opened again");
                Assert.Equal("Git's\n", Compared());
            });

            string Compared() => OpenDiffs.ViewOf(OpenDiffs.Shown(window)!).Left.Document.Snapshot.ToString();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_repository_made_on_the_workspaces_folder_takes_its_place()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        rig.Pend(StandInChange.Put(A, "edited\n"));
        MainWindow window = Ui.OpenFolder(rig.Folder, languageServer: false);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true });
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            window.OpenFile(rig.PathOf(A));
            Ui.Landed(() => window.EditorArea.Active!.ChangeMarks.Count == 1, "the file's bars by its workspace's version");

            TestGit.Init(rig.Folder);
            Ui.WaitFor(() => window.Vcs.Repository is not null && window.Session.Tfvc.Open.Count == 0, "the repository to take the workspace's place");
            Ui.Settle();
            Assert.Empty(window.EditorArea.Active!.ChangeMarks);
            Assert.Equal(CommitView.Page.Changes, window.CommitView.Shown);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The folder opened lies over the one mapped, whose files alone the workspace has.</summary>
    [AvaloniaFact]
    public void A_repository_made_around_a_workspace_asks_its_server_nothing_nor_do_changes_the_watcher_lost_which_are_looked_for()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        string outer = PathNames.Canonical(TestFolders.Create("tfvc-around-"));
        string lib = Path.Combine(outer, "lib");
        rig.Change(workspace =>
        {
            workspace.Folders = [new StandInFolder(TfvcRig.Project, StandInTfvc.Wire(lib))];
            workspace.Get();
        });
        foreach (string file in Directory.GetFiles(lib))
        {
            // As long as it was, so that only reading it tells.
            File.SetAttributes(file, FileAttributes.Normal);
            File.WriteAllText(file, "x\n");
        }
        MainWindow window = Ui.OpenFolder(outer, languageServer: false);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true });
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).NotPending.Count == 2, "both files known as changed");
            TfvcController workspace = TfvcWindowTests.Workspace(window);
            int before = workspace.Hashed;
            Assert.Empty(rig.Requests(() => window.Session.Tfvc.FolderChanged(new FolderChanges(new HashSet<string> { outer }, Structure: false, Projects: false, Git: false) { Lost = true })));
            Assert.Equal(2, workspace.Hashed - before);

            Assert.Empty(rig.Requests(() =>
            {
                TestGit.Init(outer);
                Ui.WaitFor(() => window.Vcs.Repository is not null, "the repository found");
            }));
            Assert.Same(workspace, TfvcWindowTests.Workspace(window));
        }
        finally
        {
            window.Close();
            TestFolders.Delete(outer);
        }
    }

    private static (string?, ChangeKind)[] Coloured(MainWindow window) =>
        [.. window.ExplorerView.Tree.Rows.Where(node => node.Kind is NodeKind.File && node.Change is not null).Select(node => (node.Path, node.Change!.Value)).Order()];
}
