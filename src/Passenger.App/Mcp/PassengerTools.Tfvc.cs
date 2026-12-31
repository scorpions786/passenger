using System.Globalization;
using ModelContextProtocol.Protocol;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Tfvc;
using Passenger.Vcs;

namespace Passenger.App.Mcp;

/// <summary>vcs_status and vcs_log in a TFVC workspace, as the window shows it: a server is asked where it was not for a
/// while, and what is not known of it is refused, never answered as nothing changed. What Git alone does is refused
/// there. An agent signs in to no server.</summary>
public sealed partial class PassengerTools
{
    /// <summary>The workspaces a call is about: that of <paramref name="path"/>, or those within it where it is a folder; with
    /// none named, the folder's own where Git does not keep it. None where the call is Git's. While there is one, a path of the
    /// server's own ($/Project/File.cs) is refused by name.</summary>
    private async Task<(IReadOnlyList<TfvcController> Workspaces, string? Full)> WorkspacesAsync(string? path)
    {
        await Session.Vcs.Opened;
        await Session.Tfvc.Opened;
        if (Session.Tfvc.Open.Count == 0)
        {
            return ([], null);
        }
        if (path is null)
        {
            return (Session.Vcs.Repository is null ? Session.Tfvc.Open : [], null);
        }
        string full = path.StartsWith("$/", StringComparison.Ordinal) ? throw new ArgumentException($"{path} is the TFVC server's path: give the one on this computer", nameof(path)) : Resolve(path);
        return (Holding(full), full);
    }

    private IReadOnlyList<TfvcController> Holding(string full) =>
        Session.TfvcFor(full) is { } workspace ? [workspace]
        : Session.VcsFor(full).RootOf(full) is not null ? []
        : [.. Session.Tfvc.Open.Where(within => within.Workspace.Folders.Any(top => PathNames.Within(top, full)))];

    /// <summary>Refuses what Git alone does in a folder that a TFVC workspace has and Git has not.</summary>
    private async Task GitAloneAsync(string tool)
    {
        if ((await WorkspacesAsync(null)).Workspaces is [{ } workspace, ..])
        {
            throw new InvalidOperationException($"{tool} is Git's alone, and this folder is in the TFVC workspace {workspace.Workspace.Name.Name}: vcs_status and vcs_log answer there, and Passenger changes nothing in it yet");
        }
    }

    /// <summary>The state of a workspace's changes as last read, asked anew where that is a while ago; refused with why
    /// where no answer ever came.</summary>
    private static async Task ReadAsync(TfvcController workspace, CancellationToken cancel)
    {
        AgentCall.Say($"Asking {workspace.Server}");
        await workspace.AskIfDueAsync().WaitAsync(cancel);
        AgentCall.Say(null);
        if (workspace.WhyUnknown is { } unknown)
        {
            throw new InvalidOperationException(unknown.English);
        }
    }

    private async Task<object> TfvcStatusAsync(IReadOnlyList<TfvcController> workspaces, string? full, CancellationToken cancel)
    {
        foreach (TfvcController workspace in workspaces)
        {
            await ReadAsync(workspace, cancel);
        }
        // What is gone from here is what the changes say it was.
        VersionedChange[] gone = full is null || Path.Exists(full) ? [] : [.. workspaces.SelectMany(workspace => workspace.Changes.Concat(workspace.NotPending))];
        if (full is null || Directory.Exists(full) || gone.Any(change => IsFolder(change, change.Path) || (change.From is { } from && IsFolder(change, from))))
        {
            TfvcStatus[] answers = [.. workspaces.Select(workspace => StatusOf(workspace, full))];
            return answers.Length == 1 ? answers[0] : answers;
        }
        string file = File.Exists(full) ? full
            : (gone.FirstOrDefault(change => PathNames.Same(change.Path, full)) ?? gone.FirstOrDefault(change => change.From is { } from && PathNames.Same(from, full)))?.Path
            ?? throw new ArgumentException($"No file or folder {Relative(full)} is here, and no change names it");
        return await TfvcDiffAsync(workspaces[0], file, cancel);

        bool IsFolder(VersionedChange change, string path) => PathNames.IsUnder(path, full) || (change.IsFolder && PathNames.Same(path, full));
    }

    private TfvcStatus StatusOf(TfvcController workspace, string? scope)
    {
        (IReadOnlyList<VersionedChange> pending, string? more) = Kept(workspace.Changes);
        (IReadOnlyList<VersionedChange> loose, string? moreLoose) = Kept(workspace.NotPending);
        bool current = workspace.Standing is TfvcStanding.Current;
        return new TfvcStatus("TFVC", workspace.Workspace.Name.Name, workspace.Server, current ? "current" : workspace.Standing is TfvcStanding.Offline ? "offline" : "stale",
            $"{Moments.Said(workspace.ReadAt!.Value, MomentParts.DayAndClockSeconds)}; ide_action {AppActions.CommitRefresh} asks the server again", [.. pending.Select(Said)])
        {
            Why = workspace.Why?.English,
            More = more,
            NotPending = loose.Count == 0 ? null : [.. loose.Select(Said)],
            MoreNotPending = moreLoose,
        };

        (IReadOnlyList<VersionedChange>, string?) Kept(IReadOnlyList<VersionedChange> changes) => AgentAnswers.Listed(
            scope is null || workspace.RootOf(scope) is null ? changes : [.. changes.Where(change => PathNames.Within(change.Path, scope) || (change.From is { } from && PathNames.Within(from, scope)))],
            AgentAnswers.MostFiles, "change", "vcs_status with a folder's path lists its own");
    }

    private VcsChange Said(VersionedChange change) => new(Shown(change.Path), ChangedFileRow.WordsOf(change).English, change.From is { } from ? Shown(from) : null);

    /// <summary>A path as answers give it, a server's own where the file is nowhere on this computer.</summary>
    private string Shown(string path) => path.StartsWith("$/", StringComparison.Ordinal) ? path : Relative(path);

    /// <summary>vcs_status of a file in a workspace: its changes from the version the workspace has of it.</summary>
    private async Task<string> TfvcDiffAsync(TfvcController workspace, string full, CancellationToken cancel)
    {
        if (await workspace.WhyNoVersionAsync(full).WaitAsync(cancel) is { } unread)
        {
            throw new InvalidOperationException(unread.English);
        }
        VersionedChange? change = workspace.ChangeOf(full);
        string of = $"From {workspace.VersionOf(full) ?? "nothing"} in the TFVC workspace {workspace.Workspace.Name.Name}{(change is null ? string.Empty : $", {ChangedFileRow.WordsOf(change).English}")}"
            + (workspace.Standing is TfvcStanding.Current ? string.Empty : $", as {workspace.Server} last said, {Moments.Said(workspace.ReadAt!.Value)}: {workspace.Why?.English ?? "it has not answered since"}");
        (_, string?[] said) = await DiffedAsync(workspace, full, change?.From is { } from && !from.StartsWith("$/", StringComparison.Ordinal) ? from : null, cancel);
        return said.Any(part => part is not null) ? Joined([of, .. said]) : $"{of}: no changes";
    }

    private async Task<CallToolResult> TfvcLogAsync(IReadOnlyList<TfvcController> workspaces, string? full, int count, bool lines, string? before, CancellationToken cancel)
    {
        TfvcController workspace = workspaces.Count == 1 ? workspaces[0]
            : throw new ArgumentException($"{Relative(full ?? Session.Folder!)} holds {Plural.Of(workspaces.Count, "TFVC workspace")}: give a path in one of them, {Plural.Either([.. workspaces.SelectMany(one => one.Workspace.Folders.Take(1)).Select(Relative)])}");
        if (lines)
        {
            throw new ArgumentException($"{Relative(full ?? Session.Folder!)} is in the TFVC workspace {workspace.Workspace.Name.Name}, where vcs_log has a file's changesets, not a line's: leave out startLine and endLine");
        }
        int? after = before is null ? null
            : int.TryParse(before.AsSpan(before.StartsWith('C') ? 1 : 0), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number
            : throw new ArgumentException($"before names {before}, which is no changeset: it takes one vcs_log listed, such as C1234", nameof(before));
        // A path names what the window opened, or the workspace's own folder within it.
        string path = full ?? (workspace.RootOf(Session.Folder!) is not null ? Session.Folder! : workspace.Workspace.Folders.First(top => PathNames.Within(top, Session.Folder!)));
        int most = Math.Min(count, 500);
        AgentCall.Say($"Asking {workspace.Server}");
        List<ItemChangeset> found = [];
        while (found.Count < most)
        {
            int asked = Math.Min(most - found.Count, ItemHistory.Page);
            IReadOnlyList<ItemChangeset> page = await workspace.HistoryAsync(path, found.Count > 0 ? found[^1].Number : after, asked, cancel, ifDue: true);
            found.AddRange(page);
            if (page.Count < asked)
            {
                break;
            }
        }
        AgentCall.Say(null);
        return Held([.. found.Select(made => new VcsCommit(TfvcController.Named(made.Number), made.Comment, made.By, Moments.Said(made.Date), [],
            made.Item is null ? null : [new VcsChange(made.Item, KindsOf(made.Change), null)]))], "changeset", "a path within narrows them to its own", readOn: last => $"before {last.Hash} reads on");
    }

    private static string KindsOf(ChangeKinds change) => (change & ~ChangeKinds.Lock).ToString().ToLowerInvariant();
}

/// <summary>vcs_status of a TFVC workspace: whether its server says so now (<paramref name="State"/>: current, stale or
/// offline) and when it last did, and the changes pending.</summary>
public sealed record TfvcStatus(string VersionControl, string Workspace, string Server, string State, string AsOf, IReadOnlyList<VcsChange> Pending)
{
    /// <summary>Why it is not current.</summary>
    public string? Why { get; init; }

    /// <summary>How many pending changes past the first ones listed were left out, and how to read them.</summary>
    public string? More { get; init; }

    /// <summary>The files changed or gone on this computer with no change pending; null for none.</summary>
    public IReadOnlyList<VcsChange>? NotPending { get; init; }

    /// <summary><see cref="More"/>, of <see cref="NotPending"/>.</summary>
    public string? MoreNotPending { get; init; }
}
