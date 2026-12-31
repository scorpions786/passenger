using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Passenger.App;
using Passenger.App.Settings;
using Passenger.App.State;
using Passenger.App.Vcs;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>Signing in to a TFVC server from the window (<see cref="TfvcSignInDialog"/>, <see cref="TfvcAccounts"/>) against
/// a server of the test's own (<see cref="StandInTfvc"/>): each way of signing in, what becomes of a sign-in the server
/// refuses, what is kept of one it takes and where, and that only the person ever signs in.</summary>
public sealed class TfvcSignInTests : IDisposable
{
    private const string Token = "stand-in-token-4711";
    private const string Wrong = "stand-in-token-mistyped";
    private const string Password = "stand-in-password-4711";
    private const string User = @"CORP\anna";

    private readonly string folder = TestFolders.Create("tfvc-shop-");
    private readonly string settings = TestFolders.Create("tfvc-settings-");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        TestFolders.Delete(folder);
        TestFolders.Delete(settings);
    }

    /// <summary>A person signs in by each way in turn, over a restart, a refusal and a server reached over http, an agent
    /// asking for none of it.</summary>
    [AvaloniaFact]
    public async Task A_person_signs_in_to_a_TFVC_server_by_each_way_and_only_what_it_takes_is_kept_never_a_secret_in_a_file()
    {
        await using StandInTfvc tfvc = new(new StandInTfvcOptions { User = User, SignIn = StandInSignIn.Token(Token) });
        tfvc.AddWorkspace("WORK", User, TfvcServer.Computer, ("$/Shop", folder), ("$/Shop/obj", null));
        tfvc.AddWorkspace("LAPTOP", User, "ANOTHER", ("$/Shop", folder));
        MainWindow window = Ui.Keeping(folder, settings);
        int changed = 0;
        void Heard(object? accounts, EventArgs e) => changed++;
        TfvcAccounts.Changed += Heard;
        try
        {
            Flow.Step("the actions are greyed while the setting is off, and an agent opens no sign-in once it is on", () =>
            {
                foreach (string action in (string[])[AppActions.SignInToTfvc, AppActions.TryTfvcAgain])
                {
                    Assert.Equal(Refusals.TfvcIsOff.Shown, window.Actions.WhyNot(action, window.Actions.Context())?.Shown);
                }
                window.ApplySettings(window.Settings with { Tfvc = true });
                Assert.Null(window.Actions.WhyNot(AppActions.SignInToTfvc, window.Actions.Context()));
                Assert.Equal(Refusals.TfvcSignInIsThePersons.Shown, window.Actions.WhyNot(AppActions.SignInToTfvc, window.Actions.Context().ForAgent())?.Shown);
                Task<bool>? asked = null;
                AgentAsks.Act(() => asked = window.SignInToTfvcAsync(tfvc.Collection));
                Assert.False(Ui.Await(asked!, "the sign-in an agent asked for"), "An agent signed in to a TFVC server");
                Assert.Null(window.TfvcSignIn);
                Assert.Empty(tfvc.Asked);
            });

            Flow.Step("a refused token is said in the dialog, sent once and kept nowhere, and the right one closes it", () =>
            {
                Assert.True(window.Perform(AppActions.SignInToTfvc), Ui.Said(window));
                TfvcSignInDialog dialog = Opened(window);
                Assert.Equal(TfvcSignInWay.Token, dialog.Way);
                Ui.Press(dialog, "ENTER");
                Assert.Equal(TfvcAppWords.NoAddress.Shown, Problem(dialog));
                dialog.KeyTextInput(tfvc.Collection.AbsoluteUri);
                Ui.Settle();
                Assert.Equal(TfvcSignInWay.Own, dialog.Way);
                Chosen(dialog, TfvcSignInWay.Token);
                Typed(dialog, "TfvcSecret", Wrong);
                Assert.Equal(Refusals.TfvcSignInIsThePersons.Shown, AgentAsks.Input(() => Ui.ClickButton(dialog, "Sign In")));
                Assert.Empty(tfvc.Asked);

                Ui.Press(dialog, "ENTER");
                Ui.PumpUntil(() => Problem(dialog) is { Length: > 0 }, "the refusal said");
                DialogButtonsTests.Check(dialog);
                Ui.Press(dialog, "ENTER");
                Assert.Equal((1, TfvcAppWords.NoToken.Shown), (tfvc.LogOns, Problem(dialog)));
                Assert.Empty(Servers(window).Servers);
                Assert.Null(Kept(Named(tfvc)));

                dialog.KeyTextInput(Token);
                Ui.Press(dialog, "ENTER");
                Taken(window, dialog);
                Assert.EndsWith($"\n{Token}", Kept(Named(tfvc)), StringComparison.Ordinal);
                Assert.True(window.Status!.Contains("WORK", StringComparison.Ordinal) && !window.Status.Contains("LAPTOP", StringComparison.Ordinal),
                    $"The status bar names this computer's workspace alone, not: {window.Status}");
            });

            window.Close();
            window = Ui.Keeping(folder, settings);
            window.ApplySettings(window.Settings with { Tfvc = true });
            // The folder's workspace is found and read by itself first, which is no part of what is counted.
            Ui.Settle();
            await Flow.StepAsync("after a restart the server, its workspaces of this computer and the token are there, asked only for a folder trusted", async () =>
            {
                TfvcServersState servers = await window.TfvcAccounts.ServersAsync();
                TfvcKnownServer known = servers.Of(tfvc.Collection)!.Value.Server;
                Assert.Equal((TfvcSignInWay.Token, string.Empty, false, tfvc.InstanceId, "Anna Lind"), (known.Way, known.Account, known.OverHttp, known.Instance, known.User));
                KnownWorkspace workspace = Assert.Single(servers.Workspaces());
                Assert.Equal((tfvc.InstanceId, new WorkspaceName("WORK", User), false), (workspace.Id, workspace.Name, workspace.Local));
                Assert.Equal([folder], workspace.Folders);
                Assert.Equal(servers.Servers.Keys, (await new TfvcAccounts(() => settings, () => null).ServersAsync()).Servers.Keys);

                await ConnectsAsync(window, tfvc);
                Assert.Null(await window.TfvcAccounts.ConnectionAsync(folder, new Uri(tfvc.Collection, "../Another/")));
                // Reached by another name, it is asked where the person signed in.
                foreach ((Uri named, Guid? id) in ((Uri, Guid?)[])[(new Uri(tfvc.Collection.AbsoluteUri.ToUpperInvariant()), null), (new Uri("https://tfs.example.invalid/Shop"), tfvc.InstanceId)])
                {
                    using TfvcConnection connection = (await window.TfvcAccounts.ConnectionAsync(folder, named, id))!;
                    Assert.Equal(TfvcServersState.Address(tfvc.Collection), connection.Collection);
                }
                using IDisposable asked = WorkspaceTrust.Ask(folder);
                int before = tfvc.Asked.Count;
                Assert.Equal(TfvcFailureKind.Untrusted, await RefusedAsync(window, tfvc));
                Assert.Equal(before, tfvc.Asked.Count);
            });

            await Flow.StepAsync("a kept token the server no longer takes is sent once, until the person asks for it to be tried again", async () =>
            {
                tfvc.SignIn = StandInSignIn.Token("stand-in-token-newer");
                Assert.Equal(TfvcFailureKind.SignInRefused, await RefusedAsync(window, tfvc));
                int before = tfvc.Asked.Count;
                Assert.Equal(TfvcFailureKind.SignInRefused, await RefusedAsync(window, tfvc));
                Assert.Equal(before, tfvc.Asked.Count);
                // Another way chosen, which isn't taken either, lets go of nothing refused before.
                int refused = tfvc.FailedLogOns;
                await Assert.ThrowsAsync<TfvcFailure>(() => window.TfvcAccounts.SignInAsync(tfvc.Collection, TfvcSignInWay.Own, string.Empty, string.Empty, overHttp: true, Cancel));
                Assert.Equal((TfvcFailureKind.SignInRefused, refused), (await RefusedAsync(window, tfvc), tfvc.FailedLogOns));
                tfvc.SignIn = StandInSignIn.Token(Token);
                string said = window.Status!;
                Assert.True(window.Perform(AppActions.TryTfvcAgain), Ui.Said(window));
                Ui.Landed(() => window.Status != said, "Try TFVC Sign-in Again's word");
                await ConnectsAsync(window, tfvc);
            });

            Flow.Step("a Windows account the server refuses is one failed logon, and one it takes is kept in place of the token", () =>
            {
                tfvc.SignIn = StandInSignIn.Account(User);
                int before = tfvc.FailedLogOns;
                Task<bool> asked = window.SignInToTfvcAsync(tfvc.Collection);
                TfvcSignInDialog dialog = Opened(window);
                Chosen(dialog, TfvcSignInWay.Account);
                Typed(dialog, "TfvcUser", @"CORP\ben");
                Typed(dialog, "TfvcSecret", Wrong);
                Ui.Press(dialog, "ENTER");
                Ui.PumpUntil(() => Problem(dialog) is { Length: > 0 }, "the refusal said");
                Ui.Press(dialog, "ENTER");
                Assert.Equal((before + 1, TfvcAppWords.NoPassword.Shown), (tfvc.FailedLogOns, Problem(dialog)));
                Assert.Equal(TfvcSignInWay.Token, Known(window, tfvc).Way);

                Typed(dialog, "TfvcUser", User);
                Typed(dialog, "TfvcSecret", Password);
                Ui.Press(dialog, "ENTER");
                Assert.True(Ui.Await(asked, "the sign-in"), "The one who asked was not told that the server took the sign-in");
                Assert.Equal((TfvcSignInWay.Account, User), (Known(window, tfvc).Way, Known(window, tfvc).Account));
                Assert.Null(Kept(Named(tfvc)));
                Assert.EndsWith($"\n{Password}", Kept($"{User} {tfvc.Collection.Authority}"), StringComparison.Ordinal);
                Assert.Equal(before + 1, tfvc.FailedLogOns);
            });

            await Flow.StepAsync("this computer's account needs nothing typed and leaves no password behind, and a sign-in forgotten connects no more", async () =>
            {
                tfvc.SignIn = StandInSignIn.Anyone;
                Task<bool> asked = window.SignInToTfvcAsync(tfvc.Collection);
                TfvcSignInDialog dialog = Opened(window);
                Assert.Equal(User, Field<TextBox>(dialog, "TfvcUser").Text);
                Chosen(dialog, TfvcSignInWay.Own);
                Ui.ClickButton(dialog, "Sign In");
                Assert.True(Ui.Await(asked, "the sign-in"), "This computer's account was not taken");
                Assert.Null(Kept($"{User} {tfvc.Collection.Authority}"));
                await ConnectsAsync(window, tfvc);
                await window.TfvcAccounts.ForgetAsync(tfvc.Collection);
                Assert.Null(await window.TfvcAccounts.ConnectionAsync(folder, tfvc.Collection));
                Assert.True(changed == 5, $"Three sign-ins taken, one tried again and one forgotten were told {changed} times to what is connected");
            });

            Flow.Step("a server over http is sent no token, and an account only once the person agrees", () =>
            {
                // Agreed to, it would be asked for: a name no server has, and the person declines.
                Task<bool> asked = window.SignInToTfvcAsync(new Uri("http://tfs.example.invalid:8080/tfs/Shop"));
                TfvcSignInDialog dialog = Opened(window);
                Assert.Equal(TfvcSignInWay.Own, dialog.Way);
                Chosen(dialog, TfvcSignInWay.Token);
                Assert.False(Field<Button>(dialog, "TfvcSignIn").IsEnabled, "A token may go to a server over http, where anyone on the way reads it");
                Chosen(dialog, TfvcSignInWay.Own);
                Ui.ClickButton(dialog, "Sign In");
                Ui.PumpUntil(() => dialog.OwnedWindows.OfType<ConfirmDialog>().Any(d => d.IsVisible), "the question whether to sign in over http");
                ConfirmDialog question = DialogButtonsTests.Check(dialog.OwnedWindows.OfType<ConfirmDialog>().Single(d => d.IsVisible));
                Assert.Equal(Refusals.TfvcSignInIsThePersons.Shown, AgentAsks.Input(() => Ui.ClickButton(question, "Sign In over http")));
                Assert.True(question.IsVisible, "An agent's input agreed to a sign-in over http");
                Ui.ClickButton(question, "Cancel");
                Ui.PumpUntil(() => Field<Button>(dialog, "TfvcSignIn").IsEnabled, "the sign-in declined");
                Assert.True(dialog is { IsVisible: true, SignedIn: null }, "A sign-in the person did not let go over http went");
                window.ApplySettings(window.Settings with { Tfvc = false });
                Assert.False(Ui.Await(asked, "the sign-in closed as TFVC was turned off"));
            });
        }
        finally
        {
            TfvcAccounts.Changed -= Heard;
            window.Close();
        }

        string[] kept = [.. new[] { settings, StateStore.DefaultRoot }.SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)).Select(Ui.Shared), Ui.IdeLog()];
        Assert.All((string[])[Token, Wrong, Password], secret => Assert.DoesNotContain(kept, text => text.Contains(secret, StringComparison.Ordinal)));
    }

    /// <summary>What a hand edit, a later build or another computer left in the file: a server Passenger can't sign in to
    /// goes, an address keeps no name or password, and only this computer's workspaces are its own.</summary>
    [Fact]
    public void Kept_servers_are_read_whatever_wrote_them()
    {
        TfvcListedWorkspace here = new("WORK", User, string.Empty, TfvcServer.Computer, Local: false, [folder, "shop", folder]);
        TfvcKnownServer server = new() { Way = TfvcSignInWay.Own, OverHttp = true, Workspaces = [here, here with { Name = "LAPTOP", Computer = "ANOTHER" }, here with { Name = string.Empty }, null!] };
        TfvcServersState read = new TfvcServersState
        {
            Servers = new Dictionary<string, TfvcKnownServer>
            {
                ["http://anna:secret@tfs.example.invalid:8080/tfs/Shop?a=b"] = server,
                ["http://TFS.example.invalid:8080/tfs/shop/"] = server,
                ["https://dev.azure.com/shop/"] = new() { Way = TfvcSignInWay.Token, Account = User, OverHttp = true, Workspaces = null! },
                ["https://dev.azure.com/none/"] = new(),
                ["https://dev.azure.com/later/"] = new() { Way = (TfvcSignInWay)99 },
                ["https://dev.azure.com/nameless/"] = new() { Way = TfvcSignInWay.Account },
                ["file:///shop"] = server,
                ["shop"] = server,
            },
        }.Clamped();

        Assert.Equal(["http://tfs.example.invalid:8080/tfs/Shop/", "https://dev.azure.com/shop/"], read.Servers.Keys);
        TfvcKnownServer hosted = read.Of(new Uri("https://dev.azure.com/SHOP"))!.Value.Server;
        Assert.Equal((string.Empty, false, 0), (hosted.Account, hosted.OverHttp, hosted.Workspaces.Count));
        KnownWorkspace workspace = Assert.Single(read.Workspaces());
        Assert.Equal(("WORK", User, null), (workspace.Name.Name, workspace.OwnerShown, workspace.Id));
        Assert.Equal([folder], workspace.Folders);
        Assert.True(read.AgreedOverHttp(new Uri("http://tfs.example.invalid:8080/tfs/Another/")), "Http agreed to for a server is asked again for another collection of it");
        Assert.False(read.AgreedOverHttp(new Uri("http://tfs.example.invalid:8081/tfs/Shop/")), "Http agreed to for a server counts for another");

        // One account is one for all of a server's collections, so a refusal by one is known of the others.
        DateTimeOffset chosen = new(2026, 5, 4, 3, 2, 1, TimeSpan.Zero);
        Assert.All(read.With(new Uri("http://tfs.example.invalid:8080/tfs/Another/"), server with { Chosen = chosen }).Servers.Values.Where(known => known.Way is TfvcSignInWay.Own),
            known => Assert.Equal(chosen, known.Chosen));
        Assert.Empty(read.Without(new Uri("http://tfs.example.invalid:8080/tfs/shop")).Workspaces());
        Assert.Empty(new TfvcServersState { Servers = null! }.Clamped().Servers);
    }

    private static TfvcSignInDialog Opened(MainWindow window)
    {
        Ui.PumpUntil(() => window.TfvcSignIn is { IsVisible: true }, "the sign-in to a TFVC server");
        return DialogButtonsTests.Check(DialogButtonsTests.Keyed(window.TfvcSignIn!));
    }

    private static void Taken(MainWindow window, TfvcSignInDialog dialog)
    {
        Ui.PumpUntil(() => window.TfvcSignIn is null || Problem(dialog) is { Length: > 0 }, "the server's answer to the sign-in");
        Assert.True(dialog.SignedIn is not null, $"The server did not take the sign-in: {Problem(dialog)}");
        Ui.Settle();
    }

    /// <summary>A way chosen in the drop-down, its fields shown.</summary>
    private static void Chosen(TfvcSignInDialog dialog, TfvcSignInWay way)
    {
        Field<ComboBox>(dialog, "TfvcSignInWay").SelectedIndex = Array.IndexOf([TfvcSignInWay.Token, TfvcSignInWay.Account, TfvcSignInWay.Own], way);
        Ui.Settle();
        Assert.Equal(way, dialog.Way);
        Assert.Equal((way == TfvcSignInWay.Account, way != TfvcSignInWay.Own), (Field<TextBox>(dialog, "TfvcUser").IsEffectivelyVisible, Field<TextBox>(dialog, "TfvcSecret").IsEffectivelyVisible));
    }

    private static void Typed(TfvcSignInDialog dialog, string name, string text)
    {
        TextBox field = Field<TextBox>(dialog, name);
        field.Focus();
        field.SelectAll();
        dialog.KeyTextInput(text);
        Ui.Settle();
        Assert.Equal(text, field.Text);
    }

    private static T Field<T>(TfvcSignInDialog dialog, string name) where T : Control => dialog.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static string? Problem(TfvcSignInDialog dialog) => Field<TextBlock>(dialog, "TfvcSignInError") is { IsVisible: true } said ? Ui.WordsOf(said) : null;

    private static TfvcServersState Servers(MainWindow window) => Ui.Await(window.TfvcAccounts.ServersAsync(), "the servers signed in to");

    private static TfvcKnownServer Known(MainWindow window, StandInTfvc tfvc) => Servers(window).Of(tfvc.Collection)!.Value.Server;

    /// <summary>The name a collection's token is kept by.</summary>
    private static string Named(StandInTfvc tfvc) => TfvcServersState.Address(tfvc.Collection).AbsoluteUri;

    private static string? Kept(string account) => SystemCredentials.Read(TfvcAccounts.CredentialService, account.ToUpperInvariant());

    private async Task ConnectsAsync(MainWindow window, StandInTfvc tfvc)
    {
        using TfvcConnection connection = (await window.TfvcAccounts.ConnectionAsync(folder, tfvc.Collection))!;
        Assert.Equal(tfvc.InstanceId, (await TfvcServer.ConnectAsync(connection, Cancel)).InstanceId);
    }

    private async Task<TfvcFailureKind> RefusedAsync(MainWindow window, StandInTfvc tfvc)
    {
        using TfvcConnection connection = (await window.TfvcAccounts.ConnectionAsync(folder, tfvc.Collection))!;
        return (await Assert.ThrowsAsync<TfvcFailure>(() => TfvcServer.ConnectAsync(connection, Cancel))).Kind;
    }
}
