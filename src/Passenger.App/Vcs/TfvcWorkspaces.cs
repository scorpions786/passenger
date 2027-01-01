using Passenger.App.State;
using Passenger.App.Workspace;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.App.Vcs;

/// <summary>The TFVC server workspaces an opened folder is in or holds, found on this machine: where Visual Studio wrote them
/// down, and where a server listed them as the person signed in to it. None while Settings shows no TFVC, when nothing of it
/// is read or asked. A UI-thread object.</summary>
public sealed class TfvcWorkspaces
{
    private readonly string? folder;
    private readonly TfvcAccounts accounts;
    private readonly Func<bool> on;
    private readonly Func<bool> trusted;
    private readonly VcsController git;
    private readonly TimeProvider clock;
    private readonly TfvcContents contents;
    private readonly KeptReadings kept;

    /// <summary>The workspaces their servers said they no longer have, which may still be written down here.</summary>
    private readonly List<TfvcController> vanished = [];

    private bool ended;

    internal TfvcWorkspaces(string? folder, string stateFolder, TfvcAccounts accounts, Func<bool> on, Func<bool> trusted, VcsController git, TimeProvider clock)
    {
        (this.folder, this.accounts, this.on, this.trusted, this.git, this.clock) = (folder, accounts, on, trusted, git, clock);
        contents = new TfvcContents(StateStore.CacheIn(stateFolder, "tfvc", "contents"), IdeErrors.Write);
        kept = new KeptReadings(StateStore.CacheIn(stateFolder, "tfvc", "workspaces"), IdeErrors.Write);
        TfvcAccounts.Changed += OnSignedIn;
    }

    private void OnSignedIn(object? sender, EventArgs e) => IdeErrors.Observe(LookAgainAsync(signedIn: true));

    /// <summary>The workspaces, as last looked for.</summary>
    public IReadOnlyList<TfvcController> Open { get; private set; } = [];

    /// <summary>Done once it is known which workspaces there are: a question asked straight after a folder opens waits for
    /// that rather than hearing there is none. No server is waited for.</summary>
    public Task Opened { get; private set; } = Task.CompletedTask;

    /// <summary>How many files' contents a server was asked for.</summary>
    public int Downloads => contents.Downloads;

    /// <summary>A workspace came or went, came to be known or no more, maps other folders (<see cref="TfvcController.Mapped"/>),
    /// or its server is asked by another sign-in.</summary>
    public event EventHandler? CameOrWent;

    /// <summary>What is shown of a workspace is another (<see cref="TfvcController.Changed"/>).</summary>
    public event EventHandler<TfvcController>? Changed;

    /// <summary>A workspace's server answered, be it the same as before.</summary>
    public event EventHandler<TfvcController>? Answered;

    /// <summary>What the person is told of a server that failed.</summary>
    public event EventHandler<Words>? Message;

    /// <summary>The workspace a path is in, or null.</summary>
    public TfvcController? For(string path) => Open.Where(workspace => workspace.RootOf(path) is not null).MaxBy(workspace => workspace.RootOf(path)!.Length);

    /// <summary>Looks again for the folder's workspaces, and has the servers asked of those that came, or that are asked by
    /// another sign-in or trust than before: as the folder opens, as Settings shows TFVC or not, as the folder's trust is given
    /// or taken, and by a new sign-in where <paramref name="signedIn"/>.</summary>
    public Task LookAgainAsync(bool signedIn = false)
    {
        UiThread.Check();
        if (ended)
        {
            return Task.CompletedTask;
        }
        if (signedIn)
        {
            // Before looking, which takes a while: what the sign-in before is still told is heard no more.
            vanished.Clear();
            foreach (TfvcController workspace in Open)
            {
                workspace.SignInAgain();
            }
        }
        return Opened = LookAsync(Opened, signedIn);
    }

    private async Task LookAsync(Task before, bool signedIn)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        IReadOnlyList<KnownWorkspace> found = ended || folder is null || !on() ? [] : await FindAsync(folder);
        List<TfvcController> come = [.. found.Where(one => !Open.Any(workspace => workspace.Is(one))).Select(one => Made(one, folder!))];
        foreach (TfvcController one in come)
        {
            await one.BeginAsync();
        }
        if (ended)
        {
            EndAll(come);
            return;
        }
        TfvcController[] gone = [.. Open.Where(workspace => !found.Any(workspace.Is))];
        Open = [.. Open.Except(gone), .. come];
        if (gone.Length + come.Count > 0 || signedIn)
        {
            // The open files leave a workspace before it ends.
            CameOrWent?.Invoke(this, EventArgs.Empty);
        }
        EndAll(gone);
        foreach (TfvcController workspace in Open)
        {
            if (come.Contains(workspace) || workspace.AsksOtherwise)
            {
                IdeErrors.Observe(workspace.AskAsync());
            }
        }
    }

    private static void EndAll(IEnumerable<TfvcController> gone)
    {
        foreach (TfvcController workspace in gone)
        {
            IdeErrors.Observe(workspace.EndAsync());
        }
    }

    private TfvcController Made(KnownWorkspace found, string opened)
    {
        TfvcController workspace = new(found, opened, accounts, contents, kept, trusted, clock);
        Mappings? known = null;
        workspace.Changed += (_, _) =>
        {
            if (!ReferenceEquals(known, workspace.Mapped))
            {
                known = workspace.Mapped;
                CameOrWent?.Invoke(this, EventArgs.Empty);
            }
            Changed?.Invoke(this, workspace);
        };
        workspace.Answered += (_, _) => Answered?.Invoke(this, workspace);
        workspace.Message += (_, message) => Message?.Invoke(this, message);
        workspace.Gone += (_, others) =>
        {
            vanished.Add(workspace);
            IdeErrors.Observe(LoseAsync(workspace, others));
        };
        return workspace;
    }

    private async Task LoseAsync(TfvcController gone, IReadOnlyList<WorkspaceInfo>? others)
    {
        if (others is not null)
        {
            await accounts.ListedAsync(gone.Workspace.Collection, others);
        }
        await LookAgainAsync();
    }

    /// <summary>The workspaces with a folder over the opened one or under it, each once and by the address its server was
    /// signed in to: what Visual Studio wrote down before what a server listed once. One whose every folder there is Git's too,
    /// by the same folder or one within it, is left out: Git's is what is shown.</summary>
    private async Task<IReadOnlyList<KnownWorkspace>> FindAsync(string opened)
    {
        await git.Opened;
        TfvcServersState servers = await accounts.ServersAsync();
        KnownWorkspace[] all = await BackgroundWork.Run(() => KnownWorkspaces.Read().Concat(servers.Workspaces()).Select(KnownWorkspaces.Resolved).ToArray());
        List<KnownWorkspace> found = [];
        foreach (KnownWorkspace known in all)
        {
            string[] tops = [.. known.Folders.Where(top => (PathNames.Within(opened, top) || PathNames.Within(top, opened)) && !IsGits(top, opened))];
            if (tops.Length == 0 || !known.Computer.Equals(TfvcServer.Computer, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            KnownWorkspace one = servers.Known(known);
            // One folder is mapped by one workspace: another that says so was written down before that one was made.
            if (!found.Any(other => other.Folders.Any(folder => tops.Contains(folder, PathNames.Comparer))) && !vanished.Any(workspace => workspace.Is(one)))
            {
                found.Add(one);
            }
        }
        return found;
    }

    private bool IsGits(string top, string opened) =>
        git.RootOf(PathNames.Within(top, opened) ? top : opened) is { } root && PathNames.Within(root, top);

    /// <summary>Refresh: every server is asked and the disk looked at whole, as the person asks (<paramref name="anew"/>), or
    /// as an agent does what may be otherwise.</summary>
    public Task RefreshAsync(bool anew = true) => Task.WhenAll(Open.Select(workspace => workspace.AskAsync(anew)));

    /// <summary>Back from another program: the open files take what is on disk, and a server not asked for a while is.</summary>
    public void CameToFront()
    {
        foreach (TfvcController workspace in Open)
        {
            workspace.TakeOpenFilesFromDisk();
            IdeErrors.Observe(workspace.AskIfDueAsync());
        }
    }

    /// <summary>What the folder's watcher heard: the disk is looked at there, and no server asked.</summary>
    public void FolderChanged(FolderChanges changes)
    {
        bool unnamed = changes.Lost || changes.Overflowed;
        if (folder is null || (changes.Paths.Count == 0 && !unnamed))
        {
            return;
        }
        foreach (TfvcController workspace in Open)
        {
            IdeErrors.Observe(workspace.LookAsync(unnamed ? null : changes.Paths, changes.ComeOrGone));
        }
    }

    /// <summary>Ends with the folder: what is asked is given up, and the task ends once a sign-in on its way has, so that a
    /// refused password is known as refused by the next start.</summary>
    public Task EndAsync()
    {
        UiThread.Check();
        ended = true;
        TfvcAccounts.Changed -= OnSignedIn;
        return Task.WhenAll(Open.Select(workspace => workspace.EndAsync()));
    }
}
