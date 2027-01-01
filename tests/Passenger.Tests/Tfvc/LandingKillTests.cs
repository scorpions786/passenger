using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>Real processes that land files, killed at whatever they are doing: the next one settles what each left, and
/// one that lives goes on beside it. The processes are this test run again.</summary>
[Collection(Beside.Name)]
public sealed class LandingKillTests
{
    /// <summary>Names the server, the journals, the folder and the workspace of a process that lands, in the test that starts it.</summary>
    [IdentifierHome]
    internal const string LanderVariable = "PASSENGER_TEST_TFVC_LANDER";

    private const int Files = 24;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    /// <summary>How far the journal has grown as each of two is killed.</summary>
    [Theory]
    [InlineData(20_000, 20_000)]
    [InlineData(31_000, 64_000)]
    [InlineData(47_000, 50_000)]
    [InlineData(75_000, 120_000)]
    public async Task A_process_killed_as_it_lands_files_leaves_nothing_the_next_does_not_settle(int first, int second)
    {
        if (Environment.GetEnvironmentVariable(LanderVariable) is { Length: > 0 } lander)
        {
            await LandAsync(lander.Split('|'));
            return;
        }
        await using LandingRig rig = new([.. Enumerable.Range(0, Files).Select(file => Put($"d{file % 4}/f{file}", $"{file} 1"))]);
        rig.Server.Commit("Changed", [.. Enumerable.Range(0, Files).Select(file => Put($"d{file % 4}/f{file}", $"{file} 2"))]);
        rig.Server.Commit("Moved", [StandInChange.Rename("$/Shop/d0", "$/Shop/e"), StandInChange.Delete("$/Shop/d1"), Put("d1", "a file now"), Put("d2/f2", "2 3")]);
        using CancellationTokenSource kills = new();
        using CancellationTokenSource killsOther = new();
        Task<ChildResult>[] landers = [Lander(rig, kills.Token), Lander(rig, killsOther.Token)];
        await KillAsync(rig, landers[0], kills, first);
        await KillAsync(rig, landers[1], killsOther, second);

        await (await (await rig.OpenAsync()).BeginAsync(Cancel)).DisposeAsync();
        string[] untold = rig.CheckAfterAnEnd();
        Assert.Empty(Directory.GetFiles(rig.Folder, "*" + AtomicFile.Saving, SearchOption.AllDirectories));
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Equal((null, 0), (report.Ended, report.Left.Count));
        Assert.Subset(new HashSet<string>(untold), new HashSet<string>(rig.CheckAfterAnEnd()));
        Assert.Empty(rig.Kept);
    }

    private static async Task KillAsync(LandingRig rig, Task<ChildResult> lander, CancellationTokenSource kills, int length)
    {
        bool isLong = await Waiting.UntilAsync(() => lander.IsCompleted || (Directory.GetFiles(rig.Journals, "journal", SearchOption.AllDirectories).FirstOrDefault() is { } journal && new FileInfo(journal).Length >= length), TimeSpan.FromMinutes(1), Cancel);
        Assert.True(isLong, $"Nothing landed enough for the journal to grow to {length} bytes");
        if (lander.IsCompleted)
        {
            ChildResult ended = await lander;
            Assert.Fail($"The process ended by itself:\n{ended.Output}{ended.Error}");
        }
        await kills.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lander);
    }

    private static Task<ChildResult> Lander(LandingRig rig, CancellationToken kills)
    {
        System.Diagnostics.ProcessStartInfo start = ChildProcesses.DotnetCommand(["exec", typeof(LandingKillTests).Assembly.Location,
            "-method", $"{typeof(LandingKillTests).FullName}.{nameof(A_process_killed_as_it_lands_files_leaves_nothing_the_next_does_not_settle)}", "-noLogo", "-noColor"], rig.Journals);
        start.Environment[LanderVariable] = string.Join('|', rig.Server.Collection, rig.Journals, rig.Folder, rig.Name.Name, rig.Name.Owner);
        return ChildProcesses.RunAsync(start, limit: TimeSpan.FromMinutes(2).Scaled(), cancel: kills);
    }

    /// <summary>Lands one version after another until the process is killed.</summary>
    private static async Task LandAsync(string[] told)
    {
        using TfvcConnection connection = LandingGet.Connection(new Uri(told[0]));
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        WorkspaceName workspace = new(told[3], told[4]);
        WorkspaceOperations operations = new(told[1], server, workspace, new LandingSeams()) { MostFiles = 7 };
        Random random = new();
        while (true)
        {
            LandingReport report = await new LandingGet(server, workspace, told[2]).GetAsync(operations, random.Next(2, 5));
            Assert.Null(report.Ended);
            Assert.Empty(report.Left);
        }
    }
}
