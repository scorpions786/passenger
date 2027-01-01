using System.Collections.Specialized;
using Avalonia.Headless.XUnit;
using Passenger.App;
using Passenger.App.ToolWindows;
using Passenger.App.Vcs;

namespace Passenger.Tests.Tfvc;

/// <summary>A TFVC workspace with 10,000 files checked out, as a person who works in many branches at once has: what one
/// change more costs the window's thread, held against a workspace of 100, and what a Refresh that finds nothing new does.</summary>
[Collection(Alone.Name)]
public sealed class TfvcManyChangesTests
{
    private const int Few = 100;
    private const int Many = 10_000;

    /// <summary>The bytes one change more may cost for each that is pending already.</summary>
    private const long Most = 48;

    [AvaloniaFact]
    public void One_change_more_costs_the_windows_thread_much_the_same_among_ten_thousand_as_among_a_hundred()
    {
        long few = OneMore(Few);
        long many = OneMore(Many);
        // A few lists of them all are passed on, 8 bytes for each: an object for each would be more.
        Assert.True(many - few <= Most * (Many - Few), $"One change more allocated {many:N0} bytes on the window's thread among {Many:N0} pending and {few:N0} among {Few}, so each costs the whole list again");
    }

    /// <summary>The least that one file checked out more allocates on the window's thread as a Refresh brings it, the Commit
    /// window showing the changes.</summary>
    private static long OneMore(int pending)
    {
        using TfvcRig rig = new([.. Enumerable.Range(0, pending + 4).Select(n => StandInChange.Put(Named(n), "one\n"))]);
        rig.Pend([.. Enumerable.Range(0, pending).Select(n => StandInChange.Put(Named(n), "two\n"))]);
        MainWindow window = Ui.OpenFolder(rig.Folder, languageServer: false);
        try
        {
            window.ApplySettings(window.Settings with { Tfvc = true });
            TfvcWindowTests.SignIn(window, rig);
            Assert.True(window.Perform(AppActions.ShowPendingChanges), Ui.Said(window));
            Ui.Landed(() => Files(window).Length == pending, $"the {pending:N0} pending changes in the Commit window");
            TfvcController workspace = TfvcWindowTests.Workspace(window);

            int events = 0;
            void Heard(object? sender, NotifyCollectionChangedEventArgs e) => events++;
            INotifyCollectionChanged rows = (INotifyCollectionChanged)window.CommitView.Pending!.Rows;
            rows.CollectionChanged += Heard;
            IReadOnlyList<PendingFile> before = Files(window);
            Refreshed(window, workspace);
            Refreshed(window, workspace);
            Assert.True(events == 0, $"A Refresh that found the same {pending:N0} changes changed the list {events} times");

            long least = long.MaxValue;
            for (int n = 0; n < 4; n++)
            {
                rig.Pend(StandInChange.Put(Named(pending + n), "two\n"));
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                Refreshed(window, workspace);
                Ui.Landed(() => Files(window).Length == pending + n + 1, "the change more in the Commit window");
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - allocated);
            }
            // The folder's watcher hears each file first, which is listed apart until the server says that it is pending.
            Assert.True(events <= 12, $"Four changes more changed the list {events} times");
            Assert.Equal(pending, before.Intersect(Files(window)).Count());
            rows.CollectionChanged -= Heard;
            return least;
        }
        finally
        {
            window.Close();
        }

        static string Named(int n) => $"$/Shop/part{n % 40:00}/File{n:00000}.txt";
    }

    private static void Refreshed(MainWindow window, TfvcController workspace)
    {
        int reads = workspace.Reads;
        Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
        Ui.Landed(() => workspace.Reads > reads && !workspace.Asks, "the server asked again");
    }

    private static PendingFile[] Files(MainWindow window) => [.. window.CommitView.Pending!.Rows.OfType<PendingFile>()];
}
