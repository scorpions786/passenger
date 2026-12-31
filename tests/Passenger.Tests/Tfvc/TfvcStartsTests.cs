using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Passenger.App;
using Passenger.App.Mcp;
using Passenger.App.State;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Vcs;

namespace Passenger.Tests.Tfvc;

/// <summary>How a folder of a TFVC workspace opens, over one start and the next: what is shown before the server answers, or
/// where it does not, and what is never asked: a folder not trusted, a local workspace, a sign-in refused before.</summary>
public sealed class TfvcStartsTests : IDisposable
{
    private readonly string settings = TestFolders.Create("tfvc-settings-");

    public void Dispose() => TestFolders.Delete(settings);

    [AvaloniaFact]
    public void The_next_start_shows_the_last_list_at_once_and_a_sign_in_refused_is_sent_once_however_often_it_starts()
    {
        using TfvcRig rig = new(new StandInTfvcOptions { SignIn = StandInSignIn.Token("stand-in-token-1") }, StandInChange.Put("$/Shop/a.txt", "a\n"), StandInChange.Put("$/Shop/b.txt", "b\n"));
        rig.Pend(StandInChange.Put("$/Shop/a.txt", "edited\n"));
        MainWindow window = Ui.Keeping(rig.Folder, settings);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true });
            Ui.Await(window.TfvcAccounts.SignInAsync(rig.Server.Collection, TfvcSignInWay.Token, string.Empty, "stand-in-token-1", overHttp: false, TestContext.Current.CancellationToken), "the sign-in");
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            DateTimeOffset? read = TfvcWindowTests.Workspace(window).ReadAt;

            Flow.Step("started again with its server stopped, the last list is there, dated, until the person asks again", () =>
            {
                rig.Server.Away = true;
                window = Restarted(window, rig);
                TfvcController workspace = TfvcWindowTests.Workspace(window);
                Ui.Landed(() => workspace.Standing is TfvcStanding.Offline, "the server found stopped");
                Assert.Equal((read, 1), (workspace.ReadAt, workspace.Changes.Count));
                rig.Server.Away = false;
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.Landed(() => workspace.Standing is TfvcStanding.Current, "the workspace read again");
            });

            Flow.Step("a token the server no longer takes is refused once, over three starts and an agent's question", () =>
            {
                rig.Server.SignIn = StandInSignIn.Token("stand-in-token-2");
                int before = rig.Server.FailedLogOns;
                for (int start = 0; start < 3; start++)
                {
                    window = Restarted(window, rig);
                    Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.SignedOut, "the sign-in known as refused");
                    Assert.Single(TfvcWindowTests.Workspace(window).Changes);
                    Ui.Await(new PassengerTools(window).VcsStatus(), "an agent's vcs_status");
                }
                Assert.Equal(before + 1, rig.Server.FailedLogOns);
            });

            Flow.Step("a folder left while its sign-in is refused waits for that, so the next start sends none", () =>
            {
                Ui.Await(window.TfvcAccounts.TryAgainAsync(TestContext.Current.CancellationToken), "the sign-in let go again");
                Ui.Settle();
                int before = rig.Server.FailedLogOns;
                using (StandInHeldAnswer held = rig.Server.Hold(StandInTfvc.RefusedSignIn))
                {
                    Ui.AwaitPumped(window.TfvcAccounts.TryAgainAsync(TestContext.Current.CancellationToken), "the sign-in let go again");
                    Ui.AwaitPumped(held.Reached, "the refusal on its way");
                    window.Close();
                }
                window = Restarted(window, rig);
                Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.SignedOut, "the sign-in known as refused");
                Assert.Equal(before + 1, rig.Server.FailedLogOns);
            });
        }
        finally
        {
            rig.Server.Away = false;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_folder_not_trusted_and_a_local_workspace_are_asked_nothing_and_say_why()
    {
        using TfvcRig rig = new(StandInChange.Put("$/Shop/a.txt", "a\n"));
        rig.Pend(StandInChange.Put("$/Shop/a.txt", "edited\n"));
        MainWindow window = Ui.Keeping(rig.Folder, settings);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true });
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");

            Flow.Step("not trusted, the server is asked nothing, and it is once the person trusts the folder", () =>
            {
                using IDisposable asks = WorkspaceTrust.Ask(rig.Folder);
                Assert.Empty(rig.Requests(() =>
                {
                    window = Restarted(window, rig);
                    Assert.Equal(TfvcStanding.Untrusted, TfvcWindowTests.Workspace(window).Standing);
                    Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                }));
                Assert.Contains("QueryPendingSets", rig.Requests(() =>
                {
                    asks.Dispose();
                    window.Session.Trust();
                }));
                Assert.Equal(TfvcStanding.Current, TfvcWindowTests.Workspace(window).Standing);
            });

            Flow.Step("a Git repository in no workspace is shown as ever, no server asked", () =>
            {
                string repository = TestFolders.Create("tfvc-none-");
                try
                {
                    File.WriteAllText(Path.Combine(repository, "Notes.txt"), "notes\n");
                    TestGit.Init(repository);
                    window.Close();
                    Assert.Empty(rig.Requests(() =>
                    {
                        window = Ui.Keeping(repository, settings);
                        window.ApplySettings(window.Settings with { Tfvc = true });
                        window.OpenFile(Path.Combine(repository, "Notes.txt"));
                        Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                    }));
                    Assert.True(window.Session.Tfvc.Open.Count == 0 && window.Vcs.Repository is not null && !window.FindControl<Button>("TfvcButton")!.IsVisible, "A Git repository is shown as a TFVC workspace");
                    Assert.Null(window.CommitView.Pending);
                }
                finally
                {
                    window.Close();
                    TestFolders.Delete(repository);
                }
            });

            Flow.Step("a local workspace is named as one, and its server asked nothing", () =>
            {
                rig.Change(workspace => workspace.IsLocal = true);
                Assert.Empty(rig.Requests(() => window = Restarted(window, rig)));
                TfvcController workspace = TfvcWindowTests.Workspace(window);
                Assert.Equal((TfvcStanding.Local, TfvcAppWords.LocalWorkspace("WORK").Shown, 0), (workspace.Standing, workspace.Why?.Shown, workspace.Changes.Count));
                Assert.Empty(rig.Requests(() => window.OpenFile(rig.PathOf("$/Shop/a.txt"))));
                Assert.Empty(window.EditorArea.Active!.ChangeMarks);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void A_workspace_its_server_no_longer_has_gives_way_to_the_one_made_in_its_place()
    {
        using TfvcRig rig = new(StandInChange.Put("$/Shop/a.txt", "a\n"));
        PassedClock clock = new();
        MainWindow window = TfvcWindowTests.Opened(rig, settings, clock);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            rig.Server.AddWorkspace("ANEW", rig.Workspace.Owner, rig.Workspace.Computer, (TfvcRig.Project, rig.Folder)).Get();
            string[] asked = rig.Requests(() =>
            {
                rig.Server.FaultOnce("QueryPendingSets", "WorkspaceNotFoundException", "TF14061: The workspace WORK does not exist.");
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
            });
            TfvcController made = TfvcWindowTests.Workspace(window);
            Assert.Equal(("ANEW", TfvcStanding.Current), (made.Workspace.Name.Name, made.Standing));
            Assert.Single(asked, "QueryWorkspaces");

            // Where what else the server has can't be told, what it had said stays known, and an agent is told no old list as current.
            clock.Pass(TfvcController.AsksAgainAfter + TimeSpan.FromMinutes(1));
            rig.Server.FaultOnce("QueryPendingSets", "WorkspaceNotFoundException", "TF14061: The workspace ANEW does not exist.");
            rig.Server.FaultOnce("QueryWorkspaces", "TeamFoundationServerException", "Too busy.");
            TfvcStatus told = (TfvcStatus)Ui.Await(new PassengerTools(window).VcsStatus(), "an agent's vcs_status");
            Assert.True(told.State != "current" && told.Why is { Length: > 0 }, $"An agent is told {told.State}, {told.Why}");
            Ui.Landed(() => window.Session.Tfvc.Open.Count == 0, "the workspace gone");
            Assert.False(window.FindControl<Button>("TfvcButton")!.IsVisible, "A workspace its server no longer has is shown still");
            Assert.Contains(Ui.Await(window.TfvcAccounts.ServersAsync(), "the servers signed in to").Workspaces(), known => known.Name.Name == "ANEW");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Back_from_another_program_the_server_is_asked_only_once_five_minutes_passed_and_what_changed_meanwhile_is_shown()
    {
        using TfvcRig rig = new(StandInChange.Put("$/Shop/a.txt", "a\n"), StandInChange.Put("$/Shop/b.txt", "b\n"));
        PassedClock clock = new();
        MainWindow window = TfvcWindowTests.Opened(rig, settings, clock);
        try
        {
            TfvcWindowTests.SignIn(window, rig);
            Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
            Assert.Empty(rig.Requests(() => window.Activate()));

            clock.Pass(TfvcController.AsksAgainAfter - TimeSpan.FromSeconds(30));
            Assert.Empty(rig.Requests(() => window.Activate()));

            rig.Pend(StandInChange.Delete("$/Shop/b.txt"));
            clock.Pass(TimeSpan.FromMinutes(1));
            Assert.NotEmpty(rig.Requests(() => window.Activate()));
            Assert.Equal(ChangeKind.Deleted, Assert.Single(TfvcWindowTests.Workspace(window).Changes).Kind);
            Assert.Empty(rig.Requests(() => window.Activate()));

            // The same answer is a newer one, and dated as that.
            clock.Pass(TimeSpan.FromMinutes(6));
            Assert.NotEmpty(rig.Requests(() => window.Activate()));
            Assert.Contains(Moments.Words(TfvcWindowTests.Workspace(window).ReadAt!.Value, MomentParts.Recent).Shown, TfvcWindowTests.Tip(window), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The system's clock with time passed on it that nobody waited for.</summary>
    internal sealed class PassedClock : TimeProvider
    {
        private TimeSpan passed;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + passed;

        public override long GetTimestamp() => base.GetTimestamp() + (long)(passed.TotalSeconds * TimestampFrequency);

        public void Pass(TimeSpan by) => passed += by;
    }

    private MainWindow Restarted(MainWindow window, TfvcRig rig)
    {
        window.Close();
        MainWindow next = Ui.Keeping(rig.Folder, settings);
        next.ApplySettings(next.Settings with { Tfvc = true });
        Ui.Settle();
        return next;
    }
}
