using System.Diagnostics;
using System.Text;
using Passenger.Core;

namespace Passenger.Tests.Tfvc;

/// <summary>The stand-in server held to Microsoft's own client, Team Explorer Everywhere (TEE): what it sends is answered,
/// and its answers are what TEE reads as the server has it. The run needs TEE's source compiled, so it is by hand
/// (tools/tfvc-exchanges.py); what it kept is replayed in every run of the tests.</summary>
[Collection(Beside.Name)]
public sealed class MicrosoftClientTests
{
    /// <summary>The folder tools/tfvc-exchanges.py compiled TEE into, with the arguments that start it.</summary>
    [IdentifierHome]
    public const string ClientVariable = "PASSENGER_TEE";

    /// <summary>Set, the run's exchanges are kept in place of those that were.</summary>
    [IdentifierHome]
    public const string KeepVariable = "PASSENGER_TEE_KEEP";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Microsofts_client_reads_the_stand_ins_answers_and_sends_what_is_kept()
    {
        string client = Environment.GetEnvironmentVariable(ClientVariable) ?? string.Empty;
        Assert.SkipWhen(client.Length == 0, $"It needs Microsoft's client compiled from its source: tools/tfvc-exchanges.py does that, then runs this with {ClientVariable}");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Microsoft's client sends other requests from Windows than those kept, which are Linux's");
        string folder = TestFolders.Create("microsoft-client");
        string work = Path.Combine(folder, "work");
        string written = Path.Combine(folder, "written");
        foreach ((string file, byte[] bytes) in MicrosoftExchanges.Written)
        {
            string path = Path.Combine(written, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.Write(path, bytes);
        }
        Directory.CreateDirectory(Path.Combine(folder, "temporary"));
        await using StandInTfvc company = MicrosoftExchanges.CompanyServer(work);
        await using StandInTfvc hosted = MicrosoftExchanges.HostedServer();
        List<(int Company, int Hosted, string By, string Call)> calls = [];
        await using StandInHttp told = new(async exchange =>
        {
            string[] said = Encoding.UTF8.GetString(exchange.Body).Split('\n');
            calls.Add((company.Asked.Count, hosted.Asked.Count, said[0], said[1]));
            await exchange.ReplyAsync(200, null, string.Empty);
        });

        // The person, the computer and the language are in the requests, and what it keeps is under a home of its own.
        ProcessStartInfo start = ChildProcesses.Command("java", [$"@{Path.Combine(client, "java.args")}", $"-Duser.home={folder}", $"-Djava.io.tmpdir={Path.Combine(folder, "temporary")}",
            "-Duser.name=anna", "-DcomputerName=ANNAS-PC", "-Duser.language=en", "-Duser.country=US", "-Duser.timezone=UTC", "-Dfile.encoding=UTF-8",
            "MicrosoftClient", company.Collection.AbsoluteUri, hosted.Collection.AbsoluteUri, told.Root + "/", work, written], folder);
        // Java adds a machine's own arguments from these, and names files by the locale's encoding.
        foreach (string variable in new[] { "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS" })
        {
            start.Environment.Remove(variable);
        }
        start.Environment["LC_ALL"] = "C.UTF-8";
        ChildResult ran = await ChildProcesses.RunAsync(start, limit: TimeSpan.FromMinutes(3).Scaled(), cancel: Cancel);
        TestContext.Current.TestOutputHelper?.WriteLine(ran.Output + ran.Error);
        Assert.True(ran.ExitCode == 0, "Microsoft's client failed against the stand-in, or read something else than it has, so an answer is wrong: the test's output says which");

        MicrosoftExchange[] made = [.. Made(company, call => call.Company), .. Made(hosted, call => call.Hosted)];
        if (Environment.GetEnvironmentVariable(KeepVariable) is { Length: > 0 })
        {
            MicrosoftExchanges.Write(made);
            return;
        }
        Same(made, "Microsoft's client sends something else than is kept, or the stand-in answers it otherwise");

        IEnumerable<MicrosoftExchange> Made(StandInTfvc server, Func<(int Company, int Hosted, string By, string Call), int> before) => server.Asked.Select((asked, index) =>
        {
            (int _, int _, string by, string call) = calls.Last(call => before(call) <= index);
            return MicrosoftExchanges.Of(server, asked, work, call, by);
        });
    }

    [Fact]
    public async Task What_microsofts_client_sent_is_answered_as_it_was()
    {
        await using StandInTfvc company = MicrosoftExchanges.CompanyServer(MicrosoftExchanges.Work);
        await using StandInTfvc hosted = MicrosoftExchanges.HostedServer();
        using HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        List<MicrosoftExchange> made = [];
        foreach (MicrosoftExchange kept in MicrosoftExchanges.Kept)
        {
            StandInTfvc server = kept.IsHosted ? hosted : company;
            using HttpRequestMessage request = MicrosoftExchanges.Request(kept, server);
            using HttpResponseMessage answer = await client.SendAsync(request, Cancel);
            made.Add(MicrosoftExchanges.Of(server, server.Asked[^1], MicrosoftExchanges.Work, kept.Call, kept.By));
        }
        Same(made, "The stand-in answers Microsoft's client otherwise than it did when the client was last run against it");
    }

    private static void Same(IReadOnlyList<MicrosoftExchange> made, string consequence)
    {
        IReadOnlyList<MicrosoftExchange> kept = MicrosoftExchanges.Kept;
        Assert.True(kept.Count > 0, "No exchange is kept, so nothing is held to one");
        for (int at = 0; at < Math.Min(kept.Count, made.Count); at++)
        {
            string was = kept[at].ToString();
            string now = made[at].ToString();
            Assert.True(was == now, $"{consequence} (tools/tfvc-exchanges.py --keep keeps it anew where that is meant), first in exchange {at + 1}, {made[at].Operation}, as it {made[at].Call}:\n{Difference(was, now)}");
        }
        Assert.True(kept.Count == made.Count, $"{consequence}: {made.Count} exchanges, where {kept.Count} are kept");
    }

    /// <summary>The first line in which two texts differ, as each has it.</summary>
    internal static string Difference(string was, string now)
    {
        string[] before = was.Split('\n');
        string[] after = now.Split('\n');
        int at = before.Zip(after).TakeWhile(pair => pair.First == pair.Second).Count();
        return $"  kept: {before.ElementAtOrDefault(at)}\n  now:  {after.ElementAtOrDefault(at)}";
    }
}
