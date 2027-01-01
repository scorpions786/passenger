using System.Text.Json;
using Avalonia.Headless.XUnit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Passenger.App;
using Passenger.App.Mcp;
using Passenger.App.Vcs;
using Passenger.Core;

namespace Passenger.Tests.Tfvc;

/// <summary>An agent attached to a window on a folder of a TFVC workspace: what it reads over the wire of vcs_status and
/// vcs_log, how it is told that the server can't be asked, and that what only Git does is refused it.</summary>
public sealed class McpTfvcTests : McpRig
{
    [AvaloniaFact]
    public void An_attached_agent_reads_what_is_pending_and_a_files_changesets_and_is_refused_what_only_Git_does()
    {
        using TfvcRig rig = new(StandInChange.Put("$/Shop/src/Shop.cs", "class Shop;\n"), StandInChange.Put("$/Shop/src/Was.cs", "class Was;\n"), StandInChange.Put("$/Shop/old/Old.cs", "class Old;\n"));
        rig.Server.Commit("Sells twice", StandInChange.Put("$/Shop/src/Shop.cs", "class Shop; // twice\n"));
        rig.Change(workspace => workspace.Get());
        rig.Pend(StandInChange.Put("$/Shop/src/Shop.cs", "class Shop; // thrice\n"), StandInChange.Rename("$/Shop/src/Was.cs", "$/Shop/src/Is.cs"));
        MainWindow window = AgentsWindow(rig.Folder, languageServer: false);
        window.ApplySettings(window.Settings with { Tfvc = true });
        TfvcWindowTests.SignIn(window, rig);
        Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Current, "the workspace read");
        McpClient client = Await(Waiting.Apart(() => Start(["--mcp-attach", ProcessId])), "the agent attaching");
        try
        {
            Flow.Step("vcs_status lists what is pending, by the workspace, asking the server nothing it answered a moment ago", () =>
            {
                int before = rig.Server.Asked.Count;
                JsonElement status = Await(Waiting.Apart(() => Call(client, McpTools.VcsStatus)), "the agent's vcs_status");
                Assert.Equal(("TFVC", "WORK", "current"), (status.GetProperty("versionControl").GetString(), status.GetProperty("workspace").GetString(), status.GetProperty("state").GetString()));
                Assert.Equal(["Modified", "Renamed"], status.GetProperty("pending").EnumerateArray().Select(change => change.GetProperty("kind").GetString()).Order());
                Assert.Empty(rig.Server.AskedSince(before));
            });

            Flow.Step("its diff and log of a file are of the workspace's version and the server's changesets", () =>
            {
                string path = Path.Combine("src", "Shop.cs");
                string diff = Text(Await(Waiting.Apart(() => Call(client, McpTools.VcsStatus, new() { ["path"] = path })), "the agent's diff of a file"));
                Assert.Contains("+class Shop; // thrice", diff, StringComparison.Ordinal);
                Assert.Contains("-class Shop; // twice", diff, StringComparison.Ordinal);
                JsonElement log = Await(Waiting.Apart(() => Call(client, McpTools.VcsLog, new() { ["path"] = path })), "the agent's vcs_log of a file");
                Assert.Equal(2, log.GetArrayLength());
                Assert.Contains("Sells twice", log[0].GetRawText(), StringComparison.Ordinal);
            });

            Flow.Step("a folder deleted and a file by the name it had are what the changes say they were", () =>
            {
                rig.Pend(StandInChange.Delete("$/Shop/old"));
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.Settle();
                JsonElement gone = Await(Waiting.Apart(() => Call(client, McpTools.VcsStatus, new() { ["path"] = "old" })), "the agent's vcs_status of a folder gone");
                Assert.Equal(("old", "Deleted"), (gone.GetProperty("pending")[0].GetProperty("path").GetString(), gone.GetProperty("pending")[0].GetProperty("kind").GetString()));
                string moved = Text(Await(Waiting.Apart(() => Call(client, McpTools.VcsStatus, new() { ["path"] = Path.Combine("src", "Was.cs") })), "the agent's diff of a file by its old name"));
                Assert.Contains("Renamed", moved, StringComparison.Ordinal);
            });

            Flow.Step("a commit, a stash, a checkout and a resolve are refused, naming the workspace", () =>
            {
                Assert.All((string[])[McpTools.VcsCommit, McpTools.VcsStash, McpTools.VcsCheckout, McpTools.VcsResolve], tool =>
                {
                    Task<CallToolResult> calling = Waiting.Apart(() => Result(client, tool, tool switch
                    {
                        McpTools.VcsCommit => new() { ["message"] = "Commits" },
                        McpTools.VcsCheckout => new() { ["branch"] = "main" },
                        McpTools.VcsResolve => new() { ["path"] = Path.Combine("src", "Shop.cs") },
                        _ => [],
                    }));
                    Press(Question(window, $"the question for the agent's {tool}"), McpWords.AllowUntilClose.English);
                    CallToolResult refused = Await(calling, $"the agent's {tool}");
                    Assert.True(refused.IsError is true && Text(refused).Contains("WORK", StringComparison.Ordinal), $"{tool} answered: {Text(refused)}");
                });
            });

            Flow.Step("with the server stopped it is given the last list, told as that", () =>
            {
                rig.Server.Away = true;
                Assert.True(window.Perform(AppActions.CommitRefresh), Ui.Said(window));
                Ui.Landed(() => TfvcWindowTests.Workspace(window).Standing is TfvcStanding.Offline, "the server found stopped");
                JsonElement status = Await(Waiting.Apart(() => Call(client, McpTools.VcsStatus)), "the agent's vcs_status");
                Assert.Equal(("offline", 3), (status.GetProperty("state").GetString(), status.GetProperty("pending").GetArrayLength()));
                Assert.StartsWith(Moments.Said(TfvcWindowTests.Workspace(window).ReadAt!.Value), status.GetProperty("asOf").GetString(), StringComparison.Ordinal);
                Assert.NotEmpty(status.GetProperty("why").GetString()!);
            });
        }
        finally
        {
            rig.Server.Away = false;
            Gone(client);
            window.Close();
        }
    }
}
