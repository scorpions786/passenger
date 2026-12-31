using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Passenger.App;
using Passenger.App.Mcp;
using Passenger.App.State;
using Passenger.App.ToolWindows;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Text;
using Passenger.Tfvc;
using Passenger.Vcs;

namespace Passenger.Tests.Tfvc;

/// <summary>A folder of a TFVC server workspace in the window, against a server of the test's own: what is pending there and
/// changed beside it, in the Commit window, the Explorer, the status bar and a file's bars; a file's diff and history; an
/// agent's answers; and what is left of it all once the server stops. Each step counts what the server was asked, as an
/// edit, a save or another program's write must ask nothing. No file here changes by any of it.</summary>
public sealed class TfvcWindowTests
{
    private const string Before = "one\ntwo\nthree\n";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public void A_server_workspace_is_shown_as_its_server_says_and_left_standing_and_marked_once_that_stops()
    {
        using TfvcRig rig = new(StandInChange.Put("$/Shop/src/Edited.txt", Before), StandInChange.Put("$/Shop/src/Same.txt", Before), StandInChange.Put("$/Shop/src/Gone.txt", Before),
            StandInChange.Put("$/Shop/src/Was.txt", Before), StandInChange.Put("$/Shop/src/Later.txt", Before));
        rig.Server.Commit("Counts further\nand says so", StandInChange.Put("$/Shop/src/Same.txt", Before + "four\n"));
        rig.Change(workspace => workspace.Get());
        rig.Pend(StandInChange.Put("$/Shop/src/Edited.txt", "one\n2\nthree\n"), StandInChange.Put("$/Shop/src/New.txt", "new\n"), StandInChange.Delete("$/Shop/src/Gone.txt"),
            StandInChange.Rename("$/Shop/src/Was.txt", "$/Shop/src/Is.txt"));
        MainWindow window = Ui.OpenFolder(rig.Folder, languageServer: false);
        PassengerTools agent = new(window);
        string edited = rig.PathOf("$/Shop/src/Edited.txt");
        string same = rig.PathOf("$/Shop/src/Same.txt");
        string later = rig.PathOf("$/Shop/src/Later.txt");
        window.ExplorerView.Tree.Reveal(edited);
        try
        {
            Flow.Step("nothing of TFVC is shown or asked while its setting is off", () =>
            {
                Assert.Empty(window.Session.Tfvc.Open);
                Assert.False(Button(window).IsVisible);
                Assert.Equal(Refusals.TfvcIsOff.Shown, Greyed(window, AppActions.ShowPendingChanges));
                Assert.Equal(Refusals.NoRepository.Shown, Greyed(window, AppActions.CommitRefresh));
                Assert.Null(window.CommitView.Pending);
                Assert.Empty(rig.Server.Asked);
                Assert.True(window.Perform(AppActions.ShowGit) && window.Perform(AppActions.ShowCommit), Ui.Said(window));
                Ui.Settle();
                Assert.True(Offers(window.CommitView) && Offers(window.GitLog), "Outside every repository none is offered");
            });

            Flow.Step("turned on, the workspace is found on this computer and says that the person is not signed in, its server asked nothing", () =>
            {
                Assert.Empty(rig.Requests(() => window.ApplySettings(window.Settings with { Tfvc = true })));
                TfvcController workspace = Assert.Single(window.Session.Tfvc.Open);
                Assert.Equal((TfvcStanding.SignedOut, null), (workspace.Standing, workspace.ReadAt));
                Assert.True(Button(window).IsVisible && Asks(window), "Nothing says that the server must be signed in to");
                Assert.Equal(Refusals.InTfvcWorkspace("WORK").Shown, Greyed(window, AppActions.CreateRepository));
                Assert.False(Offers(window.CommitView) || Offers(window.GitLog), "A repository is offered in a TFVC workspace");
                Assert.Equal(Refusals.NoFile.Shown, Greyed(window, AppActions.ShowDiff));
                Banner banner = window.FindControl<Banner>("TfvcBanner")!;
                for (int pressed = 0; pressed < 20 && !banner.IsKeyboardFocusWithin; pressed++)
                {
                    Ui.Run(window, AppActions.NextRegion);
                }
                Assert.True(banner.IsKeyboardFocusWithin, "Next Region never comes to the note that asks for a sign-in");
                Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
                Ui.Settle();
                Ui.ClickButton(window.CommitView, TfvcAppWords.SignInLink.Shown);
                TfvcSignInDialog asked = window.TfvcSignIn ?? throw new Xunit.Sdk.XunitException("Sign In… in the Commit window asks for no sign-in");
                asked.Close();
                Ui.Settle();
                McpException refused = Assert.Throws<McpException>(() => Ui.Await(agent.VcsStatus(), "an agent's vcs_status"));
                Assert.Contains(workspace.Why!.English, refused.Message, StringComparison.Ordinal);

                window.OpenFile(same);
                Assert.True(window.Perform(AppActions.NextChange), Ui.Said(window));
                Assert.Equal(workspace.Why.Shown, window.Status);
            });

            Flow.Step("signed in, the pending changes come at once, in the Commit window, the Explorer and the status bar", () =>
            {
                string[] asked = rig.Requests(() => SignIn(window, rig));
                Assert.Single(asked, "QueryPendingSets");
                TfvcController workspace = Workspace(window);
                Assert.Equal((TfvcStanding.Current, null), (workspace.Standing, workspace.Why));
                Assert.False(Asks(window));
                Assert.Equal(TfvcAppWords.StatusPending(4).Shown, Said(window));
                Assert.Contains(Moments.Words(workspace.ReadAt!.Value, MomentParts.Recent).Shown, Tip(window), StringComparison.Ordinal);

                Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
                Ui.Settle();
                Assert.Equal(CommitView.Page.Pending, window.CommitView.Shown);
                Assert.Equal(["Edited.txt Modified", "Gone.txt Deleted", "Is.txt Renamed", "New.txt Added"], Listed(window));
                Assert.Equal([(edited, ChangeKind.Modified), (rig.PathOf("$/Shop/src/Is.txt"), ChangeKind.Renamed), (rig.PathOf("$/Shop/src/New.txt"), ChangeKind.Added)],
                    window.ExplorerView.Tree.Rows.Where(node => node.Change is not null).Select(node => (node.Path!, node.Change!.Value)).Order());
            });

            Flow.Step("an open file's bars are the workspace's version's, asked for once, one not checked out asks nothing, nor does an edit or a save", () =>
            {
                Assert.Equal(["QueryPendingSets", "Download"], rig.Requests(() => window.OpenFile(edited)));
                Assert.Equal([(1, 1, ChangeMarkKind.Modified)], Marks(window));
                Assert.Empty(rig.Requests(() => window.OpenFile(same)));
                Assert.Empty(Marks(window));
                Assert.Empty(rig.Requests(() =>
                {
                    window.OpenFile(edited);
                    Ui.Press(window, "END");
                    Ui.Type(window, "shift+1", "!");
                    Assert.True(window.Perform(AppActions.Save), Ui.Said(window));
                }));
                Assert.Equal([(0, 2, ChangeMarkKind.Modified)], Marks(window));
            });

            Flow.Step("a file written with no change pending is listed apart once the folder's watcher hears of it, the server asked nothing", () =>
            {
                Assert.Empty(rig.Requests(() =>
                {
                    File.SetAttributes(later, FileAttributes.Normal);
                    File.WriteAllText(later, "another program's\n");
                    Ui.WaitFor(() => Workspace(window).NotPending.Count == 1, "the file changed with no change pending to be listed");
                }));
                Assert.Equal(["Edited.txt Modified", "Gone.txt Deleted", "Is.txt Renamed", "New.txt Added", "Later.txt Modified"], Listed(window));
                Assert.Equal(ChangeKind.Modified, window.ExplorerView.Tree.Rows.Single(node => node.Path == later).Change);
            });

            Flow.Step("a group folded stays so while the one over it folds and opens", () =>
            {
                PendingChangesView pending = window.CommitView.Pending!;
                string[] listed = Listed(window);
                Assert.True(pending.Choose(later), "The file changed with no change pending has no row to choose");
                pending.FocusRows();
                Ui.Press(window, "LEFT");
                Ui.Press(window, "LEFT");
                Assert.Equal((listed.Length - 1, 2), (Listed(window).Length, pending.Rows.OfType<PendingGroup>().Count()));
                Ui.Press(window, "HOME");
                Ui.Press(window, "LEFT");
                Assert.Single(pending.Rows);
                Ui.Press(window, "RIGHT");
                Assert.Equal((listed.Length - 1, 2), (Listed(window).Length, pending.Rows.OfType<PendingGroup>().Count()));
                Ui.Press(window, "END");
                Ui.Press(window, "RIGHT");
                Assert.Equal(listed, Listed(window));
            });

            Flow.Step("Show Diff compares a file with the version its workspace has, by its changeset", () =>
            {
                IDiffHost? shown = Ui.Await(window.ShowDiffAsync(edited), "the diff of the edited file");
                Assert.Equal(Before, OpenDiffs.ViewOf(shown!).Left.Document.Snapshot.ToString());
                shown!.Close();
                shown = Ui.Await(window.ShowDiffAsync(rig.PathOf("$/Shop/src/New.txt")), "the diff of the file added");
                OpenDiffs.ShowsNoFile(OpenDiffs.ViewOf(shown!), MergeSide.Left);
                shown!.Close();
                shown = Ui.Await(window.ShowDiffAsync(rig.PathOf("$/Shop/src/Gone.txt")), "the diff of the file deleted");
                OpenDiffs.ShowsNoFile(OpenDiffs.ViewOf(shown!), MergeSide.Right);
                shown!.Close();
            });

            Flow.Step("a file's history is its changesets, one chosen shown beside the one before or the file", () =>
            {
                TfvcController workspace = Workspace(window);
                ChoicePopup changesets = Ui.Await(window.ShowChangesetsAsync(workspace, same), "the file's changesets")!;
                ItemChangeset[] listed = [.. changesets.Rows.Select(choice => choice.Value).OfType<ItemChangeset>()];
                Assert.Equal(["Counts further\nand says so", "Starts"], listed.Select(one => one.Comment));
                Ui.Press(window, "ENTER");
                IDiffHost diff = OpenDiffs.Landed(window, "what the changeset did to the file");
                Assert.Equal((Before, Before + "four\n"), (OpenDiffs.ViewOf(diff).Left.Document.Snapshot.ToString(), OpenDiffs.ViewOf(diff).Right.Document.Snapshot.ToString()));
                diff.Close();

                Assert.NotNull(Ui.Await(window.ShowCompareWithRevisionAsync(same), "the file's versions"));
                Ui.Press(window, "DOWN");
                Ui.Press(window, "ENTER");
                diff = OpenDiffs.Landed(window, "the file as its first changeset left it");
                Assert.Equal((Before, Before + "four\n"), (OpenDiffs.ViewOf(diff).Left.Document.Snapshot.ToString(), OpenDiffs.ViewOf(diff).Right.Document.Snapshot.ToString()));
                diff.Close();
                window.OpenFile(same);
                Assert.Equal(Refusals.NotForTfvc("WORK").Shown, Greyed(window, AppActions.CompareWithBranch));
            });

            Flow.Step("an agent is told the same, by the workspace and as of when, and what is Git's alone is refused", () =>
            {
                TfvcStatus status = (TfvcStatus)Ui.Await(agent.VcsStatus(), "an agent's vcs_status");
                Assert.Equal(("TFVC", "WORK", "current", null), (status.VersionControl, status.Workspace, status.State, status.Why));
                Assert.Equal(new[] { "Edited.txt", "Gone.txt", "Is.txt", "New.txt" }.Select(name => Path.Combine("src", name)), status.Pending.Select(change => change.Path));
                Assert.Equal(Path.Combine("src", "Was.txt"), status.Pending[2].From);
                Assert.Equal([Path.Combine("src", "Later.txt")], status.NotPending!.Select(change => change.Path));
                string diff = (string)Ui.Await(agent.VcsStatus(edited), "a file's diff");
                Assert.True(diff.Contains("\n-two", StringComparison.Ordinal) && diff.Contains("\n+2", StringComparison.Ordinal), $"The diff an agent is given: {diff}");
                Assert.Contains("WORK", diff, StringComparison.Ordinal);

                CallToolResult log = (CallToolResult)Ui.Await(agent.VcsLog(path: same), "a file's changesets");
                Assert.Contains("Counts further", Assert.IsType<TextContentBlock>(log.Content[0]).Text, StringComparison.Ordinal);
                Assert.Throws<McpException>(() => Ui.Await(agent.VcsStatus("$/Shop/src"), "a server's path"));
                Assert.Throws<McpException>(() => Ui.Await(agent.VcsCommit("Commits"), "an agent's commit in a TFVC workspace"));
                Assert.Throws<McpException>(() => Ui.Await(agent.VcsStash(), "an agent's stashes in a TFVC workspace"));
            });

            Flow.Step("Refresh takes what was checked out elsewhere, and the files listed stay the same rows", () =>
            {
                PendingRow[] rows = [.. window.CommitView.Pending!.Rows];
                rig.Pend(StandInChange.Put("$/Shop/src/Later.txt", "another program's\n"));
                Assert.Single(rig.Requests(() => Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window))), "QueryPendingSets");
                Assert.Equal(["Edited.txt Modified", "Gone.txt Deleted", "Is.txt Renamed", "Later.txt Modified", "New.txt Added"], Listed(window));
                Assert.Equal(5, rows.Intersect(window.CommitView.Pending!.Rows).Count());
            });

            Flow.Step("a stopped server leaves the last list, marked and dated, for the person and for an agent", () =>
            {
                string[] listed = Listed(window);
                DateTimeOffset? read = Workspace(window).ReadAt;
                rig.Server.Away = true;
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.Landed(() => Workspace(window).Standing is TfvcStanding.Offline, "the server found stopped");
                Assert.Equal(listed, Listed(window));
                Assert.Equal((read, true), (Workspace(window).ReadAt, window.FindControl<PathIcon>("TfvcIcon")!.IsVisible));
                Assert.Equal(Workspace(window).Why!.Shown, Assert.Single(window.CommitView.Pending!.Notes).Said);
                Assert.Equal((TfvcAppWords.StatusPending(5).Shown, false), (Said(window), Asks(window)));

                TfvcStatus status = (TfvcStatus)Ui.Await(agent.VcsStatus(), "an agent's vcs_status with the server stopped");
                Assert.Equal(("offline", Workspace(window).Why!.English, 5), (status.State, status.Why, status.Pending.Count));
                window.OpenFile(edited);
                Assert.NotEmpty(Marks(window));

                rig.Server.Away = false;
                Ui.ClickButton(window.CommitView, TfvcAppWords.TryAgain.Shown);
                Ui.Landed(() => Workspace(window).Standing is TfvcStanding.Current, "the server asked again");
                Assert.Empty(window.CommitView.Pending!.Notes);
            });

            Flow.Step("turned off, nothing of it is left", () =>
            {
                Assert.Empty(rig.Requests(() => window.ApplySettings(window.Settings with { Tfvc = false })));
                Assert.Empty(window.Session.Tfvc.Open);
                Assert.False(Button(window).IsVisible || window.CommitView.Shown is CommitView.Page.Pending);
                Assert.DoesNotContain(window.ExplorerView.Tree.Rows, node => node.Change is not null);
                Assert.Empty(Marks(window));
                Assert.True(Offers(window.CommitView), "With TFVC off no repository is offered, as it is outside every one");
            });

            Flow.Step("turned on again, the file still open has its bars back with no download", () =>
            {
                string[] asked = rig.Requests(() => window.ApplySettings(window.Settings with { Tfvc = true }));
                Assert.DoesNotContain("Download", asked);
                Assert.Equal((TfvcStanding.Current, 5), (Workspace(window).Standing, Workspace(window).Changes.Count));
                Assert.NotEmpty(Marks(window));
            });
        }
        finally
        {
            rig.Server.Away = false;
            window.Close();
        }
    }

    internal static MainWindow Opened(TfvcRig rig, string settings, TimeProvider? clock = null)
    {
        MainWindow window = new() { Width = 1200, Height = 800, StateFolder = settings, StartsLanguageServer = false, Clock = clock ?? TimeProvider.System };
        window.Show();
        window.KeepLayout();
        window.OpenFolder(rig.Folder);
        window.ApplySettings(window.Settings with { Tfvc = true });
        Ui.Settle();
        return window;
    }

    internal static void SignIn(MainWindow window, TfvcRig rig) =>
        Ui.Await(window.TfvcAccounts.SignInAsync(rig.Server.Collection, TfvcSignInWay.Own, string.Empty, string.Empty, overHttp: true, Cancel), "the sign-in");

    internal static TfvcController Workspace(MainWindow window) => Assert.Single(window.Session.Tfvc.Open);

    /// <summary>The files the Pending Changes tab lists, each with how it changed.</summary>
    internal static string[] Listed(MainWindow window) => [.. window.CommitView.Pending!.Rows.OfType<PendingFile>().Select(file => $"{Path.GetFileName(file.Change.Path)} {file.Change.Kind}")];

    private static (int Line, int Count, ChangeMarkKind Kind)[] Marks(MainWindow window) => [.. window.EditorArea.Active!.ChangeMarks.Select(mark => (mark.Line, mark.Count, mark.Kind))];

    private static Button Button(MainWindow window) => window.FindControl<Button>("TfvcButton")!;

    /// <summary>What resting on the status bar's button says.</summary>
    internal static string Tip(MainWindow window) => ToolTip.GetTip(Button(window)) as string ?? string.Empty;

    /// <summary>Whether an empty view offers to create a Git repository, where it is shown.</summary>
    private static bool Offers(Control view) =>
        view.GetVisualDescendants().OfType<Button>().Any(button => button.IsVisible && button.Content as string == ActionTitles.CreateRepository.Shown);

    private static string? Said(MainWindow window) => window.FindControl<TextBlock>("TfvcText")!.Text;

    /// <summary>Whether the window asks the person to sign in.</summary>
    private static bool Asks(MainWindow window) => window.FindControl<Banner>("TfvcBanner")!.IsVisible;

    private static string? Greyed(MainWindow window, string action) => window.Actions.WhyNot(action, window.Actions.Context())?.Shown;
}
