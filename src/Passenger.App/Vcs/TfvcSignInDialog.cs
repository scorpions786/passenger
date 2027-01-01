using Avalonia.Controls;
using Avalonia.Layout;
using Passenger.App.Containers;
using Passenger.App.State;
using Passenger.Core;
using Passenger.Editor;
using Passenger.Tfvc;

namespace Passenger.App.Vcs;

/// <summary>Signs in to a TFVC server as the person asks, never by itself and never for an agent: the collection's address
/// (given, or typed where none is), what they sign in with, and the name, password or token that takes. Sign In asks the
/// server once and closes as it takes the sign-in (<see cref="SignedIn"/>); a refusal is said and kept nowhere, and a
/// refused password or token is typed again before it can go again, as a domain counts each toward locking the account.</summary>
public sealed class TfvcSignInDialog : IdeWindow
{
    /// <summary>The ways in the drop-down's order.</summary>
    private static readonly TfvcSignInWay[] Ways = [TfvcSignInWay.Token, TfvcSignInWay.Account, TfvcSignInWay.Own];

    private readonly TfvcAccounts accounts;
    private readonly Uri? given;
    private readonly TextBox server = new() { Name = "TfvcServer", [ShownWords.PlaceholderTextProperty] = TfvcAppWords.AddressLike };
    private readonly FormDropDown way = new() { Name = "TfvcSignInWay", ItemsSource = DropDown.Choices([TfvcAppWords.WayToken, TfvcAppWords.WayAccount, TfvcAppWords.WayOwn]), SelectedIndex = 0 };
    private readonly TextBox user = new() { Name = "TfvcUser", [ShownWords.PlaceholderTextProperty] = TfvcAppWords.UserLike };
    private readonly TextBox secret = new() { Name = "TfvcSecret", PasswordChar = '•' };
    private readonly TextBlock secretLabel;
    private readonly Grid userRow;
    private readonly Grid secretRow;
    private readonly TextBlock about = MutedText.Wrapped(string.Empty);
    private readonly TextBlock progress = MutedText.Wrapped(string.Empty);
    private readonly TextBlock error = new WrappingWords { Name = "TfvcSignInError", VerticalAlignment = VerticalAlignment.Center, Classes = { StyleClasses.Error } };
    private readonly Button signIn = DialogFooter.Default(TfvcAppWords.SignIn);
    private readonly CancellationTokenSource closing = new();

    /// <summary>The server the person agreed here to sign in to over http, not asked of again.</summary>
    private string? agreed;

    /// <summary>Whether the person chose the way, which then no longer follows the address typed.</summary>
    private bool chosen;
    private bool following;

    /// <summary>Whether a sign-in is under way, which another waits for.</summary>
    private bool signing;

    /// <param name="given">The collection a workspace names, or null for one the person types.</param>
    /// <param name="known">How they signed in to it before.</param>
    public TfvcSignInDialog(TfvcAccounts accounts, Uri? given = null, TfvcKnownServer? known = null)
    {
        this.accounts = accounts;
        this.given = given is null ? null : TfvcServersState.Address(given);
        this[ShownWords.TitleProperty] = TfvcAppWords.SignInTitle;
        DialogWidths.Fix(this, DialogWidths.Form);
        Closed += (_, _) => closing.Cancel();
        progress.Name = "TfvcSignInProgress";
        signIn.Name = "TfvcSignIn";
        user.Text = known?.Account;

        userRow = FormRows.Of(TfvcAppWords.UserLabel, user);
        secretRow = FormRows.Of(TfvcAppWords.TokenLabel, secret, out secretLabel);
        StackPanel fields = new()
        {
            Spacing = FormRows.Between,
            Children =
            {
                this.given is { } address ? FormRows.Read(TfvcAppWords.ServerLabel, Words.Verbatim(address.AbsoluteUri)) : FormRows.Of(TfvcAppWords.ServerLabel, server),
                FormRows.Of(TfvcAppWords.WayLabel, way), userRow, secretRow,
            },
        };
        FormRows.Scope(fields);
        way.SelectionChanged += (_, _) =>
        {
            chosen |= !following;
            ShowWay();
        };
        TypedText.Hear(server, FollowAddress);
        foreach (TextBox typed in (TextBox[])[user, secret])
        {
            TypedText.Hear(typed, () => Say(WhyNot()));
        }
        signIn.Click += (_, _) => IdeErrors.Observe(SignInAsync());
        Content = DialogFooter.Page(new StackPanel { [DialogFooter.InsetProperty] = true, Spacing = FormRows.Between, Children = { fields, about, progress } },
            DialogFooter.OkCancel(signIn, () => Close(false), error));
        progress.IsVisible = false;
        chosen = known is not null;
        Choose(known?.Way ?? Usual(this.given));
        ShowWay();
        FirstKeys = this.given is null ? server : Way switch
        {
            TfvcSignInWay.Account when string.IsNullOrEmpty(user.Text) => user,
            TfvcSignInWay.Own => signIn,
            _ => secret,
        };
    }

    /// <summary>The sign-in the server took, once it did; null until then, and as the person cancelled.</summary>
    public TfvcSignedIn? SignedIn { get; private set; }

    /// <summary>The way chosen.</summary>
    public TfvcSignInWay Way => Ways[Math.Max(0, way.SelectedIndex)];

    private Uri? Address => given ?? (WebAddress.Of(server.Text?.Trim()) is { Host.Length: > 0 } typed ? TfvcServersState.Address(typed) : null);

    /// <summary>What a server is usually signed in to with: a token where it is Azure DevOps Services', by its name as nothing
    /// was asked yet, and the person's own account at a company's own.</summary>
    private static TfvcSignInWay Usual(Uri? address) => address is null || address.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
        || address.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase) ? TfvcSignInWay.Token : TfvcSignInWay.Own;

    private void FollowAddress()
    {
        if (!chosen)
        {
            Choose(Usual(Address));
        }
        ShowWay();
    }

    private void Choose(TfvcSignInWay chosenWay)
    {
        following = true;
        way.SelectedIndex = Array.IndexOf(Ways, chosenWay);
        following = false;
    }

    /// <summary>Shows what the way takes, and why it can't go to the address where it can't.</summary>
    private void ShowWay()
    {
        userRow.IsVisible = Way == TfvcSignInWay.Account;
        secretRow.IsVisible = Way != TfvcSignInWay.Own;
        ShownWords.Set(secretLabel, TextBlock.TextProperty, Way == TfvcSignInWay.Token ? TfvcAppWords.TokenLabel : TfvcAppWords.PasswordLabel);
        string where = SystemCredentials.Kept ? "store" : "session";
        ShownWords.Set(about, TextBlock.TextProperty, Way switch
        {
            TfvcSignInWay.Token => TfvcAppWords.TokenAbout(where),
            TfvcSignInWay.Account => TfvcAppWords.AccountAbout(where),
            _ => TfvcAppWords.OwnAbout,
        });
        ToolButtons.Grey(signIn, signing ? Refusals.UnderWay : WhyNot());
        Say(WhyNot());
    }

    /// <summary>Why nothing goes to the address by the way chosen: a token would be read on its way over plain http.</summary>
    private Words? WhyNot() =>
        Way == TfvcSignInWay.Token && Address is { } address && !WebAddress.Secure(address) ? TfvcWords.TokenOverHttp(Words.Verbatim(address.Authority)) : null;

    private async Task SignInAsync()
    {
        if (!signIn.IsEnabled)
        {
            return;
        }
        if (AgentAsks.PersonsAlone(Refusals.TfvcSignInIsThePersons))
        {
            Say(Refusals.TfvcSignInIsThePersons);
            return;
        }
        TfvcSignInWay by = Way;
        string account = by == TfvcSignInWay.Account ? user.Text?.Trim() ?? string.Empty : string.Empty;
        string typed = by == TfvcSignInWay.Own ? string.Empty : by == TfvcSignInWay.Token ? secret.Text?.Trim() ?? string.Empty : secret.Text ?? string.Empty;
        ContainerSecrets.Mark(typed);
        if (Address is not { } address)
        {
            Lacks(server, TfvcAppWords.NoAddress);
            return;
        }
        if (by == TfvcSignInWay.Account && account.Length == 0)
        {
            Lacks(user, TfvcAppWords.NoUser);
            return;
        }
        if (by != TfvcSignInWay.Own && typed.Length == 0)
        {
            Lacks(secret, by == TfvcSignInWay.Token ? TfvcAppWords.NoToken : TfvcAppWords.NoPassword);
            return;
        }
        signing = true;
        ToolButtons.Grey(signIn, Refusals.UnderWay);
        Say(null);
        try
        {
            bool overHttp = !WebAddress.Secure(address);
            if (overHttp && !await AgreedAsync(address))
            {
                return;
            }
            Progress(TfvcAppWords.SigningIn(address.Authority));
            SignedIn = await accounts.SignInAsync(address, by, account, typed, overHttp, closing.Token);
            Close(true);
        }
        catch (TfvcFailure failed)
        {
            if (failed.Kind == TfvcFailureKind.SignInRefused)
            {
                TypedText.Set(secret, string.Empty);
                secret.Focus();
            }
            Say(failed.Why);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
        }
        finally
        {
            signing = false;
            ToolButtons.Grey(signIn, WhyNot());
            Progress(null);
        }
    }

    /// <summary>Whether the person lets a Windows sign-in go to a server over plain http, asked once for each server.</summary>
    private async Task<bool> AgreedAsync(Uri address)
    {
        if (agreed == address.Authority || (await accounts.ServersAsync()).AgreedOverHttp(address))
        {
            return true;
        }
        ConfirmDialog asked = new(TfvcAppWords.OverHttpTitle, TfvcAppWords.OverHttpSays, TfvcAppWords.OverHttpAllow,
            detail: FormRows.Asked(new AskedRow(TfvcAppWords.ServerLabel, Words.Verbatim(address.Authority), StyleClasses.Strong)))
        {
            Lasting = true, EnterAgrees = false, PersonsAlone = Refusals.TfvcSignInIsThePersons,
        };
        if (!await asked.ShowDialog<bool>(this))
        {
            return false;
        }
        agreed = address.Authority;
        return true;
    }

    private void Lacks(TextBox field, Words why)
    {
        Say(why);
        field.Focus();
    }

    /// <summary>Why it can't sign in, at the footer's start as every dialog's problem stands; nothing for null.</summary>
    private void Say(Words? why)
    {
        ShownWords.Set(error, TextBlock.TextProperty, why is null ? null : ContainerSecrets.InSaid(why));
        error.IsVisible = why is not null;
    }

    private void Progress(Words? words)
    {
        ShownWords.Set(progress, TextBlock.TextProperty, words);
        progress.IsVisible = words is not null;
    }
}
