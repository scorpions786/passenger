using Passenger.App.Settings;
using Passenger.App.State;
using Passenger.App.Vcs;
using Passenger.Core;

namespace Passenger.App;

/// <summary>TFVC in the window: Sign In to TFVC Server…, and Try TFVC Sign-in Again, which lets the servers that refused a
/// sign-in be asked once more. Both are the person's alone, and only while Settings shows TFVC.</summary>
public partial class MainWindow
{
    /// <summary>The TFVC servers the person signed in to, kept with their state in a window of theirs.</summary>
    public TfvcAccounts TfvcAccounts => field ??= new TfvcAccounts(() => StateFolder, () => keepsWorkspace ? Store().TfvcServers : null);

    /// <summary>The sign-in to a TFVC server the window asks; null once it closed.</summary>
    public TfvcSignInDialog? TfvcSignIn { get; private set; }

    private void AddTfvc()
    {
        string[] words = ["TFVC", "TFS", "Team Foundation", "Azure DevOps", "Login", "Token", "Password"];
        actions!.Add(new IdeAction(AppActions.SignInToTfvc, ActionTitles.SignInToTfvc, ActionGroups.Ide, _ => IdeErrors.Observe(AskTfvcSignInAsync()))
        {
            WhyNot = WhyNotSignInToTfvc,
            Words = words,
            Menus = [new MenuPlace("Git", 4, 3)],
        });
        actions.Add(new IdeAction(AppActions.TryTfvcAgain, ActionTitles.TryTfvcAgain, ActionGroups.Ide, _ => IdeErrors.Observe(TryTfvcAgainAsync()))
        {
            WhyNot = WhyNotSignInToTfvc,
            Words = words,
        });
    }

    private Words? WhyNotSignInToTfvc(ActionContext context) =>
        AskedByAgent(context) ? Refusals.TfvcSignInIsThePersons : settings.Tfvc ? null : Refusals.TfvcIsOff;

    /// <summary>Asks the person to sign in to a TFVC collection, which nothing but their own asking opens; true once the
    /// server took the sign-in, which <see cref="TfvcAccounts"/> then connects by.</summary>
    public async Task<bool> SignInToTfvcAsync(Uri collection)
    {
        UiThread.Check();
        return MayAskTfvcSignIn() && await AskTfvcSignInAsync(collection, (await TfvcAccounts.ServersAsync()).Of(collection)?.Server);
    }

    private bool MayAskTfvcSignIn() => !RefusedToAgentsInput(Refusals.TfvcSignInIsThePersons) && !AgentActs && settings.Tfvc;

    /// <summary>Shows the sign-in to a collection (null for one the person types) by the way they signed in before, if they
    /// did; whether the server took it.</summary>
    private async Task<bool> AskTfvcSignInAsync(Uri? collection = null, TfvcKnownServer? known = null)
    {
        if (!MayAskTfvcSignIn())
        {
            return false;
        }
        if (TfvcSignIn is { } open)
        {
            open.Activate();
            return false;
        }
        TfvcSignInDialog dialog = new(TfvcAccounts, collection, known);
        TfvcSignIn = dialog;
        try
        {
            await dialog.ShowDialog(Frontmost);
        }
        finally
        {
            TfvcSignIn = null;
        }
        if (dialog.SignedIn is not { } signed)
        {
            return false;
        }
        IReadOnlyList<TfvcListedWorkspace> here = signed.Server.Workspaces;
        Say(TfvcAppWords.SignedIn(server: signed.Collection.Authority, user: signed.Server.User, count: here.Count,
            workspaces: Plural.Listed(Words.Names([.. here.Select(w => w.Name)])), kept: signed.Lasts ? "lasts" : "session"));
        return true;
    }

    private async Task TryTfvcAgainAsync()
    {
        if (RefusedToAgentsInput(Refusals.TfvcSignInIsThePersons))
        {
            return;
        }
        Say(TfvcAppWords.AskedAgain(await TfvcAccounts.TryAgainAsync()));
    }

    /// <summary>TFVC turned on looks for the folder's workspaces; turned off it shows none and asks no server, and a sign-in
    /// still asked goes.</summary>
    private void FollowTfvc(AppSettings before, AppSettings next)
    {
        if (!next.Tfvc)
        {
            TfvcSignIn?.Close();
        }
        if (next.Tfvc != before.Tfvc)
        {
            IdeErrors.Observe(session.Tfvc.LookAgainAsync());
        }
    }
}
