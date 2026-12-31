using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Vcs;

namespace Passenger.App.ToolWindows;

/// <summary>A row of the Commit window's Pending Changes: a workspace, those of its files changed with no change pending, or
/// a file of either.</summary>
public abstract class PendingRow(TfvcController workspace, int depth) : Observable, ITreeRow
{
    private bool isExpanded = true;

    public TfvcController Workspace { get; } = workspace;

    public int Depth { get; } = depth;

    public bool Expands => this is not PendingFile;

    public bool IsExpanded
    {
        get => isExpanded && Expands;
        set => Set(ref isExpanded, value);
    }

    /// <summary>What the row says is another, though the row is the same.</summary>
    internal void SaysOther() => Raise(nameof(Workspace));
}

/// <summary>A workspace, or, where <paramref name="loose"/>, its files changed with no change pending.</summary>
public sealed class PendingGroup(TfvcController workspace, bool loose) : PendingRow(workspace, loose ? 1 : 0)
{
    public bool IsLoose { get; } = loose;
}

public sealed class PendingFile(TfvcController workspace, VersionedChange change) : PendingRow(workspace, change.Is(ChangeTraits.NotPending) ? 2 : 1)
{
    public VersionedChange Change { get; } = change;

    /// <summary>Why there is no text of it here to show beside another; null where there may be.</summary>
    public Words? WhyNoText => Change.Is(ChangeTraits.Elsewhere) ? TfvcAppWords.NowhereHere : Change.IsFolder ? TfvcAppWords.IsFolder : null;
}

/// <summary>The Commit window's Pending Changes: each TFVC workspace the folder is in, under it what is pending there and then
/// the files changed with no change pending; over them, while a workspace is not as its server says now, why, and what
/// can be done. It asks no server, and works out which rows are others off the window's thread, only while it shows.</summary>
public sealed class PendingChangesView : DockPanel
{
    /// <summary>The most places the list changes in one by one; past them it is shown anew.</summary>
    private const int MostRuns = 32;

    private readonly TreeList list;
    private readonly TreeRows<PendingRow> rows = [];
    private readonly StackPanel notes = new();
    private List<Section> sections = [];
    private bool filling;
    private bool stale;

    public PendingChangesView()
    {
        // It holds the keys only where its list has no row to give them to, never as a stop of Tab's.
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false);
        list = new TreeList { Classes = { StyleClasses.Tree }, ItemsSource = rows };
        ReusedRows.Use(list, Row);
        TreeKeys.Attach<PendingRow>(list, Toggle, row =>
        {
            if (row is PendingFile file)
            {
                AskDiff(file);
            }
            return row is PendingFile;
        }, new ListActs
        {
            Source = () =>
            {
                if (Chosen is { } file && WhyNotOpen(file) is null)
                {
                    OpenRequested?.Invoke(this, file.Change.Path);
                }
            },
            Keys = e =>
            {
                bool diff = TakesKey(e);
                if (diff)
                {
                    AskDiff(Chosen!);
                }
                return diff;
            },
        });
        list.SelectionChanged += (_, _) =>
        {
            if (Chosen is { WhyNoText: null } file)
            {
                ChoiceMoved?.Invoke(this, (file.Workspace, file.Change.Path));
            }
        };
        ListMenus.Attach(list, Menu);
        Tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = Gaps.Hair,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                ToolButtons.Of(AppActions.CommitRefresh, IconKeys.Rerun, ActionTitles.CommitRefresh, action => ActionRequested?.Invoke(this, action)),
                ToolButtons.Of(AppActions.ShowDiff, IconKeys.Diff, ActionTitles.ShowDiff, _ =>
                {
                    if (Chosen is { } file)
                    {
                        AskDiff(file);
                    }
                }),
            },
        };
        SetDock(notes, Dock.Top);
        Children.Add(notes);
        Children.Add(list);
        AttachedToVisualTree += (_, _) => Follow();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
            {
                Follow();
            }
        };
    }

    /// <summary>The buttons the Commit window's toolbar shows while this page does: Refresh, Show Diff.</summary>
    public StackPanel Tools { get; }

    /// <summary>The rows shown, top to bottom.</summary>
    public IReadOnlyList<PendingRow> Rows => rows;

    /// <summary>The file chosen, if one is.</summary>
    public PendingFile? Chosen => list.SelectedItem as PendingFile;

    /// <summary>What it says of each workspace not as its server says now, those shown.</summary>
    public IReadOnlyList<Banner> Notes => [.. notes.Children.OfType<Banner>().Where(note => note.Said is not null)];

    /// <summary>A file to show beside the version its workspace has of it, a repository in the workspace holding it or not.</summary>
    public event EventHandler<(TfvcController Workspace, string Path)>? DiffRequested;

    /// <summary>Another file chosen, which a diff that follows the choice shows.</summary>
    public event EventHandler<(TfvcController Workspace, string Path)>? ChoiceMoved;

    /// <summary>A file to open in the editor.</summary>
    public event EventHandler<string>? OpenRequested;

    /// <summary>A file or folder whose changesets are asked for.</summary>
    public event EventHandler<(TfvcController Workspace, string Path)>? HistoryRequested;

    /// <summary>A workspace whose server is to be signed in to, or asked again as things are.</summary>
    public event EventHandler<TfvcController>? SignInRequested;

    /// <inheritdoc cref="SignInRequested"/>
    public event EventHandler<TfvcController>? TryAgainRequested;

    /// <summary>Why what was asked of a row can't be done, to be said.</summary>
    public event EventHandler<Words>? Refused;

    /// <summary>One of the window's actions asked for by its button.</summary>
    public event EventHandler<string>? ActionRequested;

    /// <summary>Lists these workspaces from now on, those listed already as they are.</summary>
    public void Show(IReadOnlyList<TfvcController> open)
    {
        sections = [.. open.Select(workspace => sections.Find(section => section.Workspace == workspace) ?? Made(workspace))];
        notes.Children.Clear();
        notes.Children.AddRange(sections.Select(section => section.Note));
        rows.ShowWhole(sections.SelectMany(section => section.Rows()));
        foreach (Section section in sections)
        {
            section.Say();
        }
        Follow();
    }

    /// <summary>What is shown of a workspace is another: its changes, how it stands, or both.</summary>
    public void Changed(TfvcController workspace)
    {
        Say(workspace);
        Follow();
    }

    /// <summary>Says again how a workspace stands and since when, its changes as they were.</summary>
    public void Say(TfvcController workspace) => sections.Find(section => section.Workspace == workspace)?.Say();

    /// <summary>Gives the chosen row the keys, as a click on it does, the first where none is chosen.</summary>
    public void FocusRows()
    {
        if (!ListKeys.Hold(list, chooseFirst: true))
        {
            Focus();
        }
    }

    /// <summary>Chooses a file's row by its path; whether there is one shown.</summary>
    public bool Choose(string path)
    {
        if (rows.OfType<PendingFile>().FirstOrDefault(file => PathNames.Same(file.Change.Path, path)) is not { } row)
        {
            return false;
        }
        list.SelectedItem = row;
        return true;
    }

    /// <summary>Moves the choice to the next (1) or previous (-1) file with a text, the diff following it; false where the
    /// choice is no file, or none comes after it that way.</summary>
    public bool StepChoice(int step)
    {
        for (int at = list.SelectedItem is PendingFile chosen ? rows.IndexOf(chosen) : -1; at >= 0 && at + step >= 0 && at + step < rows.Count;)
        {
            at += step;
            if (rows[at] is PendingFile { WhyNoText: null } next)
            {
                list.SelectedItem = next;
                list.ScrollIntoView(next);
                return true;
            }
        }
        return false;
    }

    /// <summary>Show Diff's keys while the list has the keys and a file is chosen, ahead of what they run elsewhere
    /// (<see cref="AppActions.KeysIn"/>).</summary>
    public bool TakesKey(KeyEventArgs e) => list.IsKeyboardFocusWithin && Chosen is not null && AppActions.Presses(AppActions.ShowDiff, e);

    private void AskDiff(PendingFile file)
    {
        if (file.WhyNoText is { } why)
        {
            Refused?.Invoke(this, why);
        }
        else
        {
            DiffRequested?.Invoke(this, (file.Workspace, file.Change.Path));
        }
    }

    private static Words? WhyNotOpen(PendingFile file) => file.WhyNoText ?? (file.Change.Kind is ChangeKind.Deleted ? Refusals.FileDeleted : null);

    private IReadOnlyList<Control> Menu() => Chosen is not { } file ? [] :
    [
        ListMenus.Open(ActionTitles.ShowDiff, () => AskDiff(file), file.WhyNoText),
        ListMenus.Item(ActionTitles.ShowHistory, () => HistoryRequested?.Invoke(this, (file.Workspace, file.Change.Path)), file.Change.Is(ChangeTraits.Elsewhere) ? TfvcAppWords.NowhereHere : null),
        ListMenus.Source(() => OpenRequested?.Invoke(this, file.Change.Path), WhyNotOpen(file)),
        new Separator(),
        ListMenus.Item(SharedWords.CopyPath, () => IdeErrors.Observe(ClipboardText.CopyAsync(list, file.Change.Path))),
    ];

    private Section Made(TfvcController workspace) =>
        new(workspace, signIn: () => SignInRequested?.Invoke(this, workspace), tryAgain: () => TryAgainRequested?.Invoke(this, workspace));

    private void Toggle(PendingRow row)
    {
        if (row is PendingGroup group && sections.Find(section => section.Workspace == group.Workspace) is { } section)
        {
            group.IsExpanded = !group.IsExpanded;
            rows.Follow(group, () => section.Under(group));
        }
    }

    private void Follow()
    {
        stale = true;
        if (!filling && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null)
        {
            IdeErrors.Observe(FillAsync());
        }
    }

    /// <summary>Brings the rows to what the workspaces' lists hold, and again where those moved on meanwhile.</summary>
    private async Task FillAsync()
    {
        filling = true;
        try
        {
            while (stale && IsEffectivelyVisible)
            {
                stale = false;
                foreach (Section section in sections.Where(section => section.IsBehind).ToArray())
                {
                    TfvcController workspace = section.Workspace;
                    (Files pending, Files loose) = (section.Pending, section.Loose);
                    (IReadOnlyList<VersionedChange> changes, IReadOnlyList<VersionedChange> notPending) = (workspace.Changes, workspace.NotPending);
                    (Files Pending, Files Loose) next = await BackgroundWork.Run(() => (pending.Next(workspace, changes), loose.Next(workspace, notPending)));
                    if (sections.Contains(section))
                    {
                        Take(section, next.Pending, next.Loose);
                    }
                }
            }
        }
        finally
        {
            filling = false;
        }
    }

    /// <summary>Shows a workspace's rows as worked out: the runs that differ, or the whole list where they are many.</summary>
    private void Take(Section section, Files pending, Files loose)
    {
        string? chosen = Chosen?.Change.Path;
        bool hadLoose = section.Loose.Rows.Count > 0;
        section.Take(pending, loose);
        if (pending.Runs.Count + loose.Runs.Count > MostRuns)
        {
            rows.ShowWhole(sections.SelectMany(each => each.Rows()));
        }
        else if (section.Head.IsExpanded && rows.IndexOf(section.Head) is >= 0 and int head)
        {
            Put(head + 1, pending);
            int group = head + 1 + pending.Rows.Count;
            if (hadLoose != loose.Rows.Count > 0)
            {
                if (hadLoose)
                {
                    rows.RemoveRange(group, 1 + (section.LooseHead.IsExpanded ? loose.Runs.Sum(run => run.Gone) : 0));
                }
                else
                {
                    rows.InsertRange(group, section.LooseRows);
                }
            }
            else if (hadLoose && section.LooseHead.IsExpanded)
            {
                Put(group + 1, loose);
            }
        }
        section.Head.SaysOther();
        section.LooseHead.SaysOther();
        if (chosen is not null && Chosen is null)
        {
            Choose(chosen);
        }
    }

    private void Put(int from, Files files)
    {
        foreach ((int at, int gone, IReadOnlyList<PendingRow> come) in files.Runs)
        {
            rows.RemoveRange(from + at, gone);
            rows.InsertRange(from + at, come);
        }
    }

    private Control Row() => ChangedFileRow.Under<PendingRow>(Toggle, (shown, file) =>
    {
        VersionedChange change = ((PendingFile)shown).Change;
        file.Show(change, change.Is(ChangeTraits.Elsewhere) ? null : shown.Workspace.RootOf(change.Path));
    }, (shown, name, detail) =>
    {
        bool loose = shown is PendingGroup { IsLoose: true };
        ShownWords.Set(name, TextBlock.TextProperty, loose ? TfvcAppWords.NotPendingGroup : Words.Verbatim(shown.Workspace.Workspace.Name.Name));
        ShownWords.Set(detail, TextBlock.TextProperty, loose ? ToolWindowWords.FilesCounted(shown.Workspace.NotPending.Count) : Said(shown.Workspace));
    });

    /// <summary>What a workspace's row says beside its name: its server, how many changes are pending, and when it said so.</summary>
    private static Words Said(TfvcController workspace)
    {
        Words server = Words.Verbatim(workspace.Server);
        return workspace.Standing is TfvcStanding.Looking ? TfvcAppWords.WorkspaceLooking(server)
            : workspace.ReadAt is not { } read ? server
            : TfvcAppWords.WorkspaceAsOf(server: server, count: workspace.Changes.Count, when: Moments.Words(read, MomentParts.Recent));
    }

    /// <summary>A workspace's part of the list: its rows as last worked out, and the words over the list while it is not as its
    /// server says now.</summary>
    private sealed class Section(TfvcController workspace, Action signIn, Action tryAgain)
    {
        private IReadOnlyList<VersionedChange>? taken;
        private IReadOnlyList<VersionedChange>? takenLoose;

        public TfvcController Workspace { get; } = workspace;

        public PendingGroup Head { get; } = new(workspace, loose: false);

        public PendingGroup LooseHead { get; } = new(workspace, loose: true);

        public Files Pending { get; private set; } = Files.None;

        public Files Loose { get; private set; } = Files.None;

        public Banner Note { get; } = Banner.Wrapping();

        public Button TryAgain => field ??= Note.Link(TfvcAppWords.TryAgain, tryAgain);

        public Button SignIn => field ??= Note.Link(TfvcAppWords.SignInLink, signIn);

        /// <summary>Whether the workspace's lists are others than its rows are of.</summary>
        public bool IsBehind => !ReferenceEquals(taken, Workspace.Changes) || !ReferenceEquals(takenLoose, Workspace.NotPending);

        public void Take(Files pending, Files loose) => (Pending, Loose, taken, takenLoose) = (pending, loose, pending.Of, loose.Of);

        /// <summary>Its rows, those of its open groups among them.</summary>
        public IEnumerable<PendingRow> Rows() => Head.IsExpanded ? [Head, .. Under(Head)] : [Head];

        /// <summary>Every row under a group while it is open, those of an open group in it among them.</summary>
        public IEnumerable<PendingRow> Under(PendingGroup group) => group.IsLoose ? Loose.Rows
            : Loose.Rows.Count == 0 ? Pending.Rows : [.. Pending.Rows, .. LooseRows];

        /// <summary>The group of the files with no change pending, and those while it is open.</summary>
        public IReadOnlyList<PendingRow> LooseRows => LooseHead.IsExpanded ? [LooseHead, .. Loose.Rows] : [LooseHead];

        public void Say()
        {
            TfvcStanding standing = Workspace.Standing;
            // The folder's own banner says that it is not trusted, with what trusts it.
            Note.Say(standing is TfvcStanding.Untrusted ? null : Workspace.Why);
            SignIn.IsVisible = standing is TfvcStanding.SignedOut;
            TryAgain.IsVisible = standing is TfvcStanding.Offline or TfvcStanding.Stale;
            Head.SaysOther();
        }
    }

    /// <summary>The rows of one list of changes, and where they differ from the rows before them: from the last place to the
    /// first, so that each holds as those after it are put in.</summary>
    private sealed record Files(IReadOnlyList<VersionedChange> Of, IReadOnlyList<PendingRow> Rows, IReadOnlyList<(int At, int Gone, IReadOnlyList<PendingRow> Come)> Runs)
    {
        public static readonly Files None = new([], [], []);

        /// <summary>The rows of a later list, each row whose change stays the same row. Both lists are by path.</summary>
        public Files Next(TfvcController workspace, IReadOnlyList<VersionedChange> next)
        {
            if (ReferenceEquals(next, Of))
            {
                return this with { Runs = [] };
            }
            List<PendingRow> made = new(next.Count);
            List<(int At, int Gone, IReadOnlyList<PendingRow> Come)> runs = [];
            for (int was = 0, now = 0; was < Of.Count || now < next.Count;)
            {
                if (was < Of.Count && now < next.Count && ReferenceEquals(Of[was], next[now]))
                {
                    made.Add(Rows[was++]);
                    now++;
                    continue;
                }
                int at = was;
                List<PendingRow> come = [];
                while ((was < Of.Count || now < next.Count) && !(was < Of.Count && now < next.Count && ReferenceEquals(Of[was], next[now])))
                {
                    int order = was == Of.Count ? 1 : now == next.Count ? -1 : PathNames.Comparer.Compare(Of[was].Path, next[now].Path);
                    was += order <= 0 ? 1 : 0;
                    if (order >= 0)
                    {
                        come.Add(new PendingFile(workspace, next[now++]));
                    }
                }
                made.AddRange(come);
                runs.Add((at, was - at, come));
            }
            runs.Reverse();
            return new Files(next, made, runs);
        }
    }
}
