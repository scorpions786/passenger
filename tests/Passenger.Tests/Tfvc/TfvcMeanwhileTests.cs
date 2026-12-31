using Avalonia.Headless.XUnit;
using ModelContextProtocol;
using Passenger.App;
using Passenger.App.Mcp;
using Passenger.App.State;
using Passenger.App.Vcs;
using Passenger.App.Workspace;
using Passenger.Core;

namespace Passenger.Tests.Tfvc;

/// <summary>A TFVC workspace in the window while something else is under way or went wrong: a sign-in made as the server is
/// asked, one whose answer is lost, a workspace turned local, a content destroyed at the server. Each says what is known by
/// then, and nothing is asked that nobody asked for.</summary>
public sealed class TfvcMeanwhileTests : IDisposable
{
    private const string A = "$/Shop/src/a.txt";
    private const string B = "$/Shop/src/b.txt";

    private readonly string settings = TestFolders.Create("tfvc-settings-");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => TestFolders.Delete(settings);

    [AvaloniaFact]
    public void A_sign_in_whose_answer_is_lost_goes_again_only_as_the_person_asks()
    {
        using TfvcRig rig = new(new StandInTfvcOptions { SignIn = StandInSignIn.Token("stand-in-token-1") }, StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        rig.Pend(StandInChange.Put(A, "edited\n"));
        TfvcStartsTests.PassedClock clock = new();
        MainWindow window = Opened(rig, clock);
        try
        {
            Ui.Await(SignIn(window, rig), "the sign-in");
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            window.Close();

            rig.Server.SignIn = StandInSignIn.Token("stand-in-token-2");
            rig.Server.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After);
            window = Opened(rig, clock);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Offline, "the answer known as lost");
            int sent = rig.Server.LogOns;

            Flow.Step("a file opened, an agent and the window coming to the front send it no more", () =>
            {
                PassengerTools agent = new(window);
                window.OpenFile(rig.PathOf(A));
                Ui.Await(agent.VcsStatus(), "an agent's vcs_status");
                Assert.Throws<McpException>(() => Ui.Await(agent.VcsLog(path: rig.PathOf(B)), "an agent's vcs_log"));
                Assert.Null(window.Actions.RunForAgent(AppActions.CommitRefresh));
                clock.Pass(TfvcController.AsksAgainAfter + TimeSpan.FromMinutes(1));
                window.Activate();
                Ui.Settle();
                Assert.Equal((sent, 1), (rig.Server.LogOns, TfvcWindowTests.Workspace(window).Changes.Count));
            });

            Flow.Step("nor does a sign-in to another server", () =>
            {
                using TfvcRig other = new(new StandInTfvcOptions { SignIn = StandInSignIn.Token("stand-in-token-1") }, StandInChange.Put(A, "a\n"));
                Ui.Await(SignIn(window, other), "the sign-in to another server");
                Ui.Settle();
                Assert.Equal((sent, TfvcStanding.Offline), (rig.Server.LogOns, TfvcWindowTests.Workspace(window).Standing));
            });

            Flow.Step("nor a Refresh asked for before it was known as lost", () =>
            {
                TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task reached = rig.Server.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After, lost.Task);
                Ui.AwaitPumped(window.TfvcAccounts.TryAgainAsync(Cancel), "the sign-in let go again");
                Ui.AwaitPumped(reached, "the sign-in on its way");
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                lost.SetResult();
                Ui.Settle();
                Assert.Equal((++sent, TfvcStanding.Offline), (rig.Server.LogOns, TfvcWindowTests.Workspace(window).Standing));
            });

            Flow.Step("Try Again beside the list sends it once, though not by an agent's click, nor Refresh by one", () =>
            {
                Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
                Ui.Settle();
                AgentAsks.Input(() => Ui.ClickButton(window.CommitView, TfvcAppWords.TryAgain.Shown));
                Ui.Settle();
                AgentAsks.Input(() => window.Perform(AppActions.CommitRefresh));
                Ui.Settle();
                Assert.Equal(sent, rig.Server.LogOns);
                rig.Server.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After);
                Ui.ClickButton(window.CommitView, TfvcAppWords.TryAgain.Shown);
                Ui.Settle();
                Assert.Equal((++sent, TfvcStanding.Offline), (rig.Server.LogOns, TfvcWindowTests.Workspace(window).Standing));
            });

            Flow.Step("the person's Refresh sends it once, and it is known as refused", () =>
            {
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.SignedOut, "the sign-in known as refused");
                Assert.Equal(sent + 1, rig.Server.LogOns);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Signed_in_again_while_the_server_is_asked_it_is_asked_by_the_new_sign_in()
    {
        using TfvcRig rig = new(new StandInTfvcOptions { SignIn = StandInSignIn.Token("stand-in-token-1") }, StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        StandInHeldAnswer? before = null;
        // Told before the window is, so that this answer is the first thing its thread comes to after the new sign-in.
        void SignedIn(object? sender, EventArgs e)
        {
            if (before is { } held)
            {
                held.Dispose();
                Ui.Stall(TimeSpan.FromMilliseconds(200), "the answer to the sign-in before comes in while the window's thread is busy");
            }
        }
        TfvcAccounts.Changed += SignedIn;
        MainWindow window = Opened(rig);
        try
        {
            Assert.Equal(TfvcStanding.SignedOut, TfvcWindowTests.Workspace(window).Standing);
            using (StandInHeldAnswer held = rig.Server.Hold("QueryPendingSets"))
            {
                Ui.AwaitPumped(SignIn(window, rig), "the sign-in");
                Ui.AwaitPumped(held.Reached, "the server asked");
                Assert.Equal((TfvcStanding.Looking, null), (TfvcWindowTests.Workspace(window).Standing, TfvcWindowTests.Workspace(window).Why));
            }
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            rig.Pend(StandInChange.Put(A, "edited\n"));
            using (StandInHeldAnswer held = rig.Server.Hold("QueryPendingSets"))
            {
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.AwaitPumped(held.Reached, "the server asked");
                Ui.AwaitPumped(SignIn(window, rig), "the sign-in made again");
            }
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read by the new sign-in");
            Assert.Single(TfvcWindowTests.Workspace(window).Changes);

            // Nor is it taken for gone by what the sign-in before is told, tried more than once as either may land first.
            foreach (bool asTaken in (bool[])[false, true, true, true, true])
            {
                using (StandInHeldAnswer held = rig.Server.Hold("QueryWorkspaces"))
                {
                    rig.Server.FaultOnce("QueryPendingSets", "WorkspaceNotFoundException", "TF14061: The workspace WORK does not exist.");
                    Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                    Ui.AwaitPumped(held.Reached, "the server asked which workspaces it has");
                    before = asTaken ? held : null;
                    Ui.AwaitPumped(SignIn(window, rig), "the sign-in made again");
                    before = null;
                }
                Ui.Settle();
                Assert.Equal(TfvcStanding.Current, TfvcWindowTests.Workspace(window).Standing);
            }
        }
        finally
        {
            TfvcAccounts.Changed -= SignedIn;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void An_open_file_whose_folder_the_workspace_maps_no_more_is_no_longer_its()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put("$/Shop/c.txt", "c\n"));
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            window.OpenFile(rig.PathOf(A));
            Ui.Settle();
            OpenDocument open = window.EditorArea.Active!;
            Assert.Same(TfvcWindowTests.Workspace(window), window.Session.VersionedBy(open));

            // At the server alone, so that nothing but its answer says it.
            rig.Workspace.Folders = [.. rig.Workspace.Folders, new StandInFolder("$/Shop/src", null)];
            Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
            Ui.Landed(() => window.Session.VersionedBy(open) is VcsController, "the file given up");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_server_that_was_away_as_the_window_opened_is_asked_again_by_who_wants_a_files_history()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            window.Close();
            rig.Server.Away = true;
            window = Opened(rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Offline, "the server found away");
            rig.Server.Away = false;
            Ui.Await(new PassengerTools(window).VcsLog(path: rig.PathOf(B)), "an agent's vcs_log");
            Assert.Equal(TfvcStanding.Current, TfvcWindowTests.Workspace(window).Standing);
        }
        finally
        {
            rig.Server.Away = false;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_workspace_turned_local_at_its_server_is_named_as_one_and_nothing_is_told_as_pending()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        rig.Pend(StandInChange.Put(A, "edited\n"));
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            // At the server alone: what this computer wrote down of it still says a server workspace.
            rig.Workspace.IsLocal = true;
            Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
            Ui.Settle();

            TfvcController workspace = TfvcWindowTests.Workspace(window);
            Assert.Equal((TfvcStanding.Local, null, 0), (workspace.Standing, workspace.ReadAt, workspace.Changes.Count));
            Assert.Equal(TfvcAppWords.WorkspaceOn("WORK", workspace.Server).Shown, TfvcWindowTests.Tip(window).Split('\n')[0]);
            McpException refused = Assert.Throws<McpException>(() => Ui.Await(new PassengerTools(window).VcsStatus(), "an agent's vcs_status"));
            Assert.Contains(TfvcAppWords.LocalWorkspace("WORK").English, refused.Message, StringComparison.Ordinal);
            Assert.Empty(rig.Requests(() => window.OpenFile(rig.PathOf(A))));
            Assert.Empty(window.EditorArea.Active!.ChangeMarks);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_version_the_server_destroyed_is_asked_for_once_and_said_where_it_is_wanted()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        rig.Pend(StandInChange.Put(A, "edited\n"));
        rig.Server.DestroyContent(A);
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            // Asked anew what is pending, as an address of the content there may have run out, it has none to bring it by.
            Assert.Equal(["QueryPendingSets"], rig.Requests(() => window.OpenFile(rig.PathOf(A))));
            Assert.Empty(rig.Requests(() =>
            {
                Ui.Type(window, "shift+1", "!");
                Assert.True(window.Perform(AppActions.Save), Ui.Said(window));
                Assert.Empty(window.EditorArea.Active!.ChangeMarks);
                string? why = Ui.Await(TfvcWindowTests.Workspace(window).WhyNoVersionAsync(rig.PathOf(A)), "why there is no version")?.Shown;
                Assert.All((string[])[AppActions.RollbackLines, AppActions.NextChange], action =>
                {
                    Assert.True(window.Perform(action), Ui.Said(window));
                    Ui.Settle();
                    Assert.Equal(why, window.Status);
                });
            }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_folder_named_beside_a_file_saved_in_it_is_not_looked_through()
    {
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        foreach (string file in (string[])[rig.PathOf(A), rig.PathOf(B)])
        {
            // As long as it was, so that only reading it tells.
            File.SetAttributes(file, FileAttributes.Normal);
            File.WriteAllText(file, "x\n");
        }
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).NotPending.Count == 2, "both files known as changed");
            TfvcController workspace = TfvcWindowTests.Workspace(window);
            string folder = Path.GetDirectoryName(rig.PathOf(A))!;
            foreach ((HashSet<string> cameOrWent, int read) in ((HashSet<string>, int)[])[([], 1), ([folder], 2)])
            {
                int before = workspace.Hashed;
                window.Session.Tfvc.FolderChanged(new FolderChanges(new HashSet<string> { rig.PathOf(A), folder }, Structure: false, Projects: false, Git: false) { ComeOrGone = cameOrWent });
                Ui.Settle();
                Assert.Equal(read, workspace.Hashed - before);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_workspace_mapped_through_a_link_is_the_one_of_the_folder_the_link_leads_to()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link needs a right on Windows that a test run may lack");
        using TfvcRig rig = new(StandInChange.Put(A, "a\n"), StandInChange.Put(B, "b\n"));
        string beside = TestFolders.Create("tfvc-link-");
        string link = Path.Combine(beside, "shop");
        // A file of the person's own, so the folder stays as its others are got through the link.
        File.WriteAllText(Path.Combine(rig.Folder, "own.txt"), "own");
        Directory.CreateSymbolicLink(link, rig.Folder);
        rig.Change(workspace =>
        {
            workspace.Folders = [new StandInFolder(TfvcRig.Project, StandInTfvc.Wire(link))];
            workspace.Get();
        });
        rig.Pend(StandInChange.Put(A, "edited\n"));
        MainWindow window = Opened(rig);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            Assert.Equal(rig.PathOf(A), Assert.Single(TfvcWindowTests.Workspace(window).Changes).Path);
            window.OpenFile(rig.PathOf(A));
            Ui.Landed(() => window.EditorArea.Active!.ChangeMarks.Count == 1, "the file's bars");
        }
        finally
        {
            window.Close();
            TestFolders.Delete(beside);
        }
    }

    private static Task<TfvcSignedIn> SignIn(MainWindow window, TfvcRig rig) =>
        window.TfvcAccounts.SignInAsync(rig.Server.Collection, TfvcSignInWay.Token, string.Empty, "stand-in-token-1", overHttp: false, Cancel);

    private MainWindow Opened(TfvcRig rig, TimeProvider? clock = null) => TfvcWindowTests.Opened(rig, settings, clock);
}
