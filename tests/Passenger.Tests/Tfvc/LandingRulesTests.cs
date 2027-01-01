namespace Passenger.Tests.Tfvc;

/// <summary>A workspace's files are renamed and deleted by one class alone, so that the promise it makes, nothing replaced
/// unseen and nothing gone that nobody else has, is read in one place.</summary>
[Collection(Beside.Name)]
[SameOnEverySystem]
public sealed class LandingRulesTests
{
    [Fact]
    public void Only_the_landings_hands_and_the_kept_files_rename_or_delete()
    {
        List<string> found = SourceFiles.Lines(@"\bFile\.(Move|Delete|Replace|Copy)\b|\bDirectory\.(Move|Delete)\b|\bFileRenames\.(PutNew|SetAside)\b|\bAtomicFile\.(Move|MoveNew|Remove|StageAsync)\b|\.MoveTo\(",
            under: ["src/Passenger.Tfvc/Engines/"], homes: ["src/Passenger.Tfvc/Engines/DiskGround.cs", "src/Passenger.Tfvc/Engines/KeptFiles.cs"]);
        Assert.True(found.Count == 0, "A file of the person's renamed or deleted past the landing's steps is neither claimed nor kept, so what somebody wrote to it "
            + $"meanwhile is lost: have DiskGround do it:\n{string.Join('\n', found)}");
    }
}
