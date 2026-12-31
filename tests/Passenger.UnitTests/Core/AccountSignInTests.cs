using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Passenger.Core;

namespace Passenger.UnitTests.Core;

/// <summary>How an account signs in to a host (<see cref="AccountSignIn"/>), and what hosts made of one is remembered
/// (<see cref="HostSignIns"/>), so a wrong password is never sent twice.</summary>
public class AccountSignInTests
{
    private static readonly Uri Host = new("https://tfs.example.com/tfs/Shop/");

    /// <summary>What a request carried last: nothing, NTLM's first message and its last, and a Kerberos ticket.</summary>
    private static readonly string Asking = Convert.ToBase64String([.. "NTLMSSP\0"u8, 1, 0, 0, 0]);
    private static readonly string Password = Convert.ToBase64String([.. "NTLMSSP\0"u8, 3, 0, 0, 0]);
    private static readonly string Ticket = Convert.ToBase64String(Encoding.ASCII.GetBytes("`ticket"));

    [Fact]
    public Task A_next_way_is_tried_only_where_no_password_went_by_the_one_before() => Cases.EachAsync<(string? First, int Tried, bool Refused)>(
    [
        (null, 2, false),
        (Asking, 2, false),
        (Ticket, 2, true),
        (Password, 1, true),
        ("not base 64", 1, true),
    ], async row =>
    {
        int sent = 0;
        AccountAnswer answer = await SignInAsync(["Negotiate", "NTLM"], () => Refusal(sent++ == 0 ? row.First : null));

        // Windows' own Negotiate goes on to NTLM, so both are one there.
        Assert.Equal((OperatingSystem.IsWindows() ? 1 : row.Tried, row.Refused), (sent, answer.Refused));
        Assert.Null(answer.Client);
    });

    [Fact]
    public async Task The_client_an_account_signed_in_with_is_given_with_the_answer()
    {
        AccountAnswer answer = await SignInAsync(["NTLM"], () => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.Equal(HttpStatusCode.OK, answer.Answer?.StatusCode);
        Assert.False(answer.Refused);
        answer.Client!.Dispose();
    }

    [Fact]
    public void The_ways_taken_are_those_the_host_names_that_an_account_signs_in_by()
    {
        using HttpResponseMessage asked = Refusal(null);
        foreach (string way in (string[])["Bearer realm=\"x\"", "ntlm", "Basic realm=\"x\"", "Negotiate"])
        {
            asked.Headers.WwwAuthenticate.ParseAdd(way);
        }

        Assert.Equal(["Negotiate", "NTLM"], AccountSignIn.Ways(asked));
    }

    [Fact]
    public void What_a_host_refused_is_forgotten_for_that_host_alone()
    {
        HostSignIns held = new();
        Uri other = new("https://tfs.example.com/tfs/Shop2/");
        held.Take(Host, "jane");
        held.Refuse(Host, "jane");
        object taking = held.Take(Host, "sam");
        held.Refuse(other, "jane");

        Assert.True(held.Refused(Host, "jane") && held.Took(Host, "jane") is null, "An account taken before stays taken once the host refuses it");
        held.Forget(Host);

        Assert.False(held.Refused(Host, "jane"));
        Assert.Same(taking, held.Took(Host, "sam"));
        Assert.True(held.Refused(other, "jane"), "Another host's refusal went with this one's");
        held.Forget();
        Assert.False(held.Refused(other, "jane"));
    }

    [Fact]
    public void An_account_refused_and_taken_is_told_by_which_request_went_later()
    {
        HostSignIns held = new();
        HostTaking first = held.Take(Host, "jane");
        Assert.Same(first, held.Take(Host, "jane"));

        held.Refuse(Host, "jane");
        long early = held.Moment();
        HostTaking second = held.Take(Host, "jane", sent: held.Moment());

        Assert.NotSame(first, second);
        Assert.False(held.Refused(Host, "jane"), "An account the host took stays refused");
        Assert.False(held.Refuse(Host, "jane", first, held.Moment()), "A refusal of the time before counts against the account taken since");
        Assert.False(held.Refuse(Host, "jane", second, early), "A refusal of a request that went before the one taken counts");
        Assert.Same(second, held.Took(Host, "jane"));
        long before = held.Moment();
        Assert.True(held.Refuse(Host, "jane", second, held.Moment()));

        held.Take(Host, "jane", sent: before);
        Assert.True(held.Refused(Host, "jane") && held.Took(Host, "jane") is null, "A late word of an account taken before the host refused it undoes the refusal");
        held.Take(Host, "jane");
        Assert.True(held.Refused(Host, "jane"), "A taking of a moment nobody told undoes a refusal");
    }

    [Fact]
    public void Whether_the_account_went_is_read_from_what_a_request_carried_last() => Cases.Each<(string? Sent, bool Went, bool WithPassword)>(
    [
        (null, false, false),
        (Asking, false, false),
        (Ticket, true, false),
        (Password, true, true),
        ("not base 64", true, true),
    ], row =>
    {
        using HttpResponseMessage refusal = Refusal(row.Sent);

        Assert.Equal((row.Went, row.WithPassword), (AccountSignIn.Went(refusal.RequestMessage), AccountSignIn.WentWithPassword(refusal.RequestMessage!)));
    });

    private static Task<AccountAnswer> SignInAsync(string[] ways, Func<HttpResponseMessage> answer) =>
        AccountSignIn.TryAsync(Host, new NetworkCredential("jane", "secret"), ways, _ => new HttpClient(), _ => Task.FromResult(answer()), response => response.StatusCode == HttpStatusCode.Unauthorized);

    private static HttpResponseMessage Refusal(string? token)
    {
        HttpRequestMessage request = new(HttpMethod.Get, Host);
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("NTLM", token);
        return new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
    }
}
