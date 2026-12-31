using Avalonia.Interactivity;
using Passenger.App.Editors;
using Passenger.App.State;
using Passenger.App.ToolWindows;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Text;
using Passenger.Tfvc;
using Passenger.Vcs;

namespace Passenger.App;

/// <summary>The TFVC workspaces of the folder in the window: how many changes are pending, in the status bar, with their
/// tab of the Commit window; a banner while a server must be signed in to; and the changesets of a file or folder, to see
/// what one did or to compare a file with it. All of it shows what <see cref="TfvcController"/> read last, and what fails
/// is said in the status bar.</summary>
public partial class MainWindow
{
    /// <summary>The workspace whose server the banner asks to sign in to.</summary>
    private TfvcController? signedOut;

    private void AddPendingChanges()
    {
        actions!.Add(new IdeAction(AppActions.ShowPendingChanges, ActionTitles.ShowPendingChanges, ActionGroups.Git, _ => ShowPendingChanges())
        {
            WhyNot = context => NeedsFolder(context) ?? (session.Tfvc.Open.Count > 0 ? null : settings.Tfvc ? Refusals.NoTfvcWorkspace : Refusals.TfvcIsOff),
            Words = ["TFVC", "TFS", "Source Control"],
        });
        TfvcBanner.Link(TfvcAppWords.SignInLink, () =>
        {
            if (signedOut is { } workspace)
            {
                SignInTo(workspace);
            }
        });
        HideLink(TfvcBanner, () => signedOut is { } workspace ? HiddenAs(workspace) : null, ShowTfvcBanner);
    }

    /// <summary>A session's TFVC workspaces in the window while it is the window's: none of what they say reaches what Git's
    /// changes alone show.</summary>
    private void BindTfvc(ProjectSession next)
    {
        next.Tfvc.CameOrWent += (_, _) => WhileBound(next, ShowWorkspaces);
        next.Tfvc.Changed += (_, workspace) => WhileBound(next, () =>
        {
            ShowColours();
            commitView?.Pending?.Changed(workspace);
            ShowTfvcStatus();
        });
        next.Tfvc.Answered += (_, workspace) => WhileBound(next, () =>
        {
            commitView?.Pending?.Say(workspace);
            ShowTfvcStatus();
        });
        next.Tfvc.Message += (_, message) => WhileBound(next, () => status.Text = message);
        ShowWorkspaces();
    }

    private void ShowWorkspaces()
    {
        ShowColours();
        commitView?.ShowWorkspaces(session.Tfvc.Open, FollowPending);
        gitView?.Log.OfferRepository();
        ShowTfvcStatus();
    }

    private void FollowPending(PendingChangesView view)
    {
        view.DiffRequested += (_, file) => IdeErrors.Observe(ShowChosenDiffAsync(file.Path, file.Workspace));
        view.ChoiceMoved += (_, file) => FollowCommitChoice(file.Path, file.Workspace);
        view.OpenRequested += (_, path) => OpenFile(path);
        view.HistoryRequested += (_, file) => IdeErrors.Observe(ShowChangesetsAsync(file.Workspace, file.Path));
        view.SignInRequested += (_, workspace) => SignInTo(workspace);
        view.TryAgainRequested += (_, workspace) => IdeErrors.Observe(workspace.AskAsync(anew: !AgentActs));
        view.Refused += (_, why) => status.Text = why;
    }

    private void SignInTo(TfvcController workspace) => IdeErrors.Observe(SignInToTfvcAsync(workspace.Workspace.Collection));

    /// <summary>The Commit window at its Pending Changes, the keys on its rows.</summary>
    public void ShowPendingChanges()
    {
        ShowToolWindow(ToolWindowIds.Commit);
        CommitView.Show(CommitView.Page.Pending);
        CommitView.Pending?.FocusRows();
    }

    private void OnTfvcClicked(object? sender, RoutedEventArgs e) => ShowPendingChanges();

    /// <summary>The status bar's count of pending changes, marked while a workspace is not as its server says now, its tip
    /// saying of each how many it has and why it is marked.</summary>
    private void ShowTfvcStatus()
    {
        IReadOnlyList<TfvcController> open = session.Tfvc.Open;
        TfvcButton.IsVisible = open.Count > 0;
        if (open.Count > 0)
        {
            TfvcIcon.IsVisible = open.Any(workspace => workspace.Standing is not (TfvcStanding.Current or TfvcStanding.Looking));
            ShownWords.SetText(TfvcText, open.Any(workspace => workspace.ReadAt is not null) ? TfvcAppWords.StatusPending(open.Sum(workspace => workspace.Changes.Count)) : Words.Verbatim("TFVC"));
            TfvcButton[ShownWords.TipProperty] = open.Select(Said).Aggregate(Clauses.Below);
        }
        ShowTfvcBanner();

        static Words Said(TfvcController workspace)
        {
            Words named = workspace.ReadAt is not { } read ? TfvcAppWords.WorkspaceOn(workspace: workspace.Workspace.Name.Name, server: workspace.Server)
                : TfvcAppWords.PendingIn(count: workspace.Changes.Count, workspace: workspace.Workspace.Name.Name, server: workspace.Server, when: Moments.Words(read, MomentParts.Recent));
            return workspace.Why is { } why ? Clauses.Below(named, why) : named;
        }
    }

    private void ShowTfvcBanner()
    {
        signedOut = session.Tfvc.Open.FirstOrDefault(workspace => workspace.Standing is TfvcStanding.SignedOut && !BannerHidden(HiddenAs(workspace)));
        TfvcBanner.Say(signedOut?.Why);
    }

    private static string HiddenAs(TfvcController workspace) => HiddenBanner.Key(HiddenBanner.Tfvc, $"{workspace.Workspace.Collection}:{workspace.Why?.English}");

    /// <summary>Whether Refresh reads a server's pending changes: those are what the Commit window shows, or there is no Git.</summary>
    private bool RefreshesPending => session.Tfvc.Open.Count > 0
        && (session.Vcs.Repository is null || (Dock.IsShown(ToolWindowIds.Commit) && commitView?.Shown is CommitView.Page.Pending));

    /// <summary>The repository within a workspace whose changes the Commit window shows, the folder itself in none.</summary>
    private VcsController? WithinShown => session.Vcs.Repository is null && Dock.IsShown(ToolWindowIds.Commit)
        && commitView is { Shown: CommitView.Page.Changes, Vcs: { Repository: not null } within } ? within : null;

    /// <summary>Refresh: what the Commit window shows is read again, or, as an agent sees no window, both what Git and what
    /// the TFVC servers say.</summary>
    private Task RefreshChangesAsync(bool byAgent) =>
        byAgent && session.Tfvc.Open.Count > 0 && session.Vcs.Repository is not null ? Task.WhenAll(session.Vcs.RefreshAsync(), RefreshPendingAsync(anew: false))
        : !byAgent && WithinShown is { } within ? within.RefreshAsync()
        : RefreshesPending ? RefreshPendingAsync(anew: !byAgent && !AgentActs) : session.Vcs.RefreshAsync();

    /// <param name="anew">As the person asks, whom an agent's input into the window is not.</param>
    private Task RefreshPendingAsync(bool anew) => WorkingAsync(AppActions.CommitRefresh, TfvcAppWords.ReadingPending, async () =>
    {
        TfvcWorkspaces workspaces = session.Tfvc;
        await workspaces.RefreshAsync(anew);
        Words? why = workspaces.Open.Select(workspace => workspace.Why).FirstOrDefault(said => said is not null);
        Words said = why ?? TfvcAppWords.PendingRead(workspaces.Open.Sum(workspace => workspace.Changes.Count));
        status.Text = said;
        return (why is null, said);
    });

    /// <summary>What a server is asked for the person: null, said in the status bar, where it can't be had.</summary>
    private async Task<T?> AskTfvcAsync<T>(Func<Task<T>> ask)
        where T : class
    {
        try
        {
            return await ask();
        }
        catch (Exception failed) when (failed is TfvcFailure or RefusedOperationException)
        {
            status.Text = RefusedException.Of(failed);
        }
        catch (OperationCanceledException)
        {
            // The folder was left.
        }
        return null;
    }

    /// <summary>Show History in a TFVC workspace: a file's or folder's changesets to choose from; the one chosen shows what it
    /// did to the file, or of a folder's says its whole comment.</summary>
    public Task<ChoicePopup?> ShowChangesetsAsync(TfvcController workspace, string path) =>
        ChooseChangesetAsync(workspace, path, AppActions.ShowHistory, TfvcAppWords.ChangesetsOf(NamedAt(path)), [], (chosen, listed) => ShowChangesetDiffAsync(workspace, path, chosen, listed));

    /// <summary>Compare with Revision in a TFVC workspace: the file's changesets to choose from; the one chosen shows the file
    /// as it left it beside the file as it is.</summary>
    private Task<ChoicePopup?> ShowCompareWithChangesetAsync(TfvcController workspace, string path) =>
        ChooseChangesetAsync(workspace, path, AppActions.CompareWithRevision, VcsWords.CompareWithRevisionTitle(NamedAt(path)), [], (chosen, _) => CompareWithChangesetAsync(workspace, path, chosen));

    private static string NamedAt(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path));

    /// <summary>Offers a path's changesets, the newest first, a page after those <paramref name="listed"/>; the last choice
    /// while there may be more asks for the next page.</summary>
    private async Task<ChoicePopup?> ChooseChangesetAsync(TfvcController workspace, string path, string action, Words title, IReadOnlyList<ItemChangeset> listed,
        Func<ItemChangeset, IReadOnlyList<ItemChangeset>, Task> take)
    {
        using Working? reading = BeginWork(action, VcsWords.ReadingHistoryOf(NamedAt(path)));
        if (reading is null || await AskTfvcAsync(() => workspace.HistoryAsync(path, listed.Count == 0 ? null : listed[^1].Number, ItemHistory.Page, CancellationToken.None)) is not { } found)
        {
            return null;
        }
        IReadOnlyList<ItemChangeset> all = [.. listed, .. found];
        List<Choice> choices = [.. all.Select(made => new Choice(FirstLine(made), VcsWords.RevisionDetail(TfvcController.Named(made.Number), made.By, Moments.Words(made.Date, MomentParts.Recent)), made))];
        if (found.Count == ItemHistory.Page)
        {
            choices.Add(new Choice(TfvcAppWords.OlderChangesets, Words.Verbatim(string.Empty), all));
        }
        ChoicePopup popup = new(title, TfvcAppWords.SearchChangesets, choices, all.Count == 0 ? TfvcAppWords.NoChangesetsOf(NamedAt(path)) : VcsWords.NoRevisionMatches);
        popups.Show(popup, chosen =>
        {
            if (chosen?.Value is ItemChangeset changeset)
            {
                IdeErrors.Observe(take(changeset, all));
            }
            else if (chosen is not null)
            {
                IdeErrors.Observe(ChooseChangesetAsync(workspace, path, action, title, all, take));
            }
        });
        return popup;
    }

    private static Words FirstLine(ItemChangeset changeset) =>
        SubjectOf(changeset) is { Length: > 0 } subject ? Words.Verbatim(subject) : TfvcAppWords.NoComment;

    private static string SubjectOf(ItemChangeset changeset) => changeset.Comment.Trim().Split('\r', '\n')[0];

    /// <summary>What a changeset did to a file: how the one before left it beside how it did, both read-only.</summary>
    private async Task ShowChangesetDiffAsync(TfvcController workspace, string path, ItemChangeset chosen, IReadOnlyList<ItemChangeset> listed)
    {
        string version = TfvcController.Named(chosen.Number);
        if (chosen.Item is null)
        {
            status.Text = Clauses.Then(Words.Verbatim(version), chosen.Comment.Length == 0 ? TfvcAppWords.NoComment : Words.Verbatim(chosen.Comment));
            return;
        }
        string name = NamedAt(path);
        using Working? reading = BeginWork(AppActions.ShowHistory, VcsWords.ReadingHistoryOf(name));
        if (reading is null)
        {
            return;
        }
        ChangesetSides? sides = await AskTfvcAsync(async () =>
        {
            ItemChangeset? was = listed.FirstOrDefault(made => made.Number < chosen.Number)
                ?? (await workspace.HistoryAsync(path, chosen.Number, 1, CancellationToken.None)).FirstOrDefault();
            return new ChangesetSides(was, was is { Leaves: true } ? await workspace.VersionAsync(was.Item!, was.Number, path, CancellationToken.None) : null,
                chosen.Leaves ? await workspace.VersionAsync(chosen.Item, chosen.Number, path, CancellationToken.None) : null);
        });
        if (sides is null)
        {
            return;
        }
        if (sides.Before is { Text: null } || sides.After is { Text: null })
        {
            status.Text = VcsWords.BinaryInVersion(name, version);
            return;
        }
        TextDocument after = new(sides.After?.Text ?? string.Empty);
        FileDiff diff = await ComparedAsync(sides.Before?.Text ?? string.Empty, after.Snapshot);
        MergeSide? noFile = sides.Before is null ? MergeSide.Left : sides.After is null ? MergeSide.Right : null;
        (Words Left, Words Right) titles = (sides.Was is { } was ? Words.Verbatim(TfvcController.Named(was.Number)) : TfvcAppWords.BeforeFirstChangeset, Words.Verbatim(version));
        ShowDiff(new DiffContent(SubjectOf(chosen) is { Length: > 0 } subject ? VcsWords.CommitDiffTitle(name, version, subject) : TfvcAppWords.ChangesetDiffTitle(file: name, changeset: version), $"{version}\n{sides.Was?.Item}\n{path}", path, null,
            () => Diffs.ForFile(name, diff, after, null, titles, path, path, (null, null), noFile)));
    }

    /// <summary>A file as a changeset left it beside the file as it is now.</summary>
    private async Task<IDiffHost?> CompareWithChangesetAsync(TfvcController workspace, string path, ItemChangeset changeset)
    {
        string version = TfvcController.Named(changeset.Number);
        ChangesetSides? sides = await AskTfvcAsync(async () =>
            new ChangesetSides(null, changeset.Leaves ? await workspace.VersionAsync(changeset.Item!, changeset.Number, path, CancellationToken.None) : null, null));
        return sides is null ? null : await BesideVersionAsync(path, sides.Before, NamedAt(path), version, added: false, _ => Task.FromResult(false),
            () => CompareWithChangesetAsync(workspace, path, changeset), null);
    }

    /// <summary>A file before and after a changeset, null where it was not there, and the changeset it was as before from.</summary>
    private sealed record ChangesetSides(ItemChangeset? Was, FileVersion? Before, FileVersion? After);
}
