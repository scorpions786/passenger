using Passenger.Core;
using Xunit;

namespace Passenger.Tests;

/// <summary>The disk images tests mount as volumes of their own, on macOS.</summary>
internal static class TestVolumes
{
    /// <summary>The waits before each try again to let a test's image go: half a minute in all, scaled.</summary>
    private static readonly double[] Pauses = [0.5, 1, 1, 2, 2, 4, 8, 12];

    /// <summary>An image of a file system by its name to hdiutil ("HFS+"), made and mounted at a test's empty folder until it
    /// is disposed of. Skips where none can be.</summary>
    public static async Task<IAsyncDisposable> MountAsync(string system, string folder, string image)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "A test's volume is a disk image hdiutil makes, on macOS alone");
        foreach (string[] arguments in (string[][])[["create", "-size", "64m", "-fs", system, "-volname", "PASSENGER", "-ov", image, "-quiet"],
            ["attach", image, "-nobrowse", "-noautoopen", "-mountpoint", folder, "-quiet"]])
        {
            ChildResult ran = await ChildProcesses.RunAsync(ChildProcesses.Command("/usr/bin/hdiutil", arguments), limit: TimeSpan.FromMinutes(1).Scaled());
            Assert.SkipUnless(ran.Succeeded, $"hdiutil could not {arguments[0]} a disk image of {system} (exit code {ran.ExitCode}): {ran.Error}{ran.Output}");
        }
        // Spotlight indexes a volume wherever it is mounted, unless it holds this marker.
        await File.WriteAllTextAsync(Path.Combine(folder, ".metadata_never_index"), string.Empty);
        return new Mounted(folder, image);
    }

    private sealed class Mounted(string folder, string image) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (OperatingSystem.IsMacOS())
            {
                string canonical = PathNames.Canonical(image);
                Check(await LettingGoAsync(attachment => PathNames.Same(PathNames.Canonical(attachment.Image), canonical)), $"The test's volume {folder}");
            }
        }
    }

    /// <summary>Takes a test's volume off, its image let go of by its disks as an update lets go of its own
    /// (<see cref="AttachedImages.DetachAsync"/>): the system's own readers of new files (Spotlight, the code-signing checks)
    /// can hold a disk just written open for a moment, which even a forced detach refuses, and an unmounted volume whose
    /// disk is held stays attached, its image locked. Tried again, forced from the fourth try, until hdiutil lists the
    /// image no more; then failed naming what held its disk.</summary>
    public static void Detach(string volume, string image)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("A test's volume is a disk image, on macOS alone");
        }
        string canonical = PathNames.Canonical(image);
        LetGo(attachment => PathNames.Same(PathNames.Canonical(attachment.Image), canonical), $"The test's volume {volume}");
    }

    /// <summary>Every image under a test's folder let go of as <see cref="Detach"/> lets one go: what a test that failed
    /// partway left attached.</summary>
    public static void DetachUnder(string folder)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("A test's disk image is macOS's");
        }
        string under = PathNames.Canonical(folder);
        LetGo(attachment => PathNames.IsUnder(PathNames.Canonical(attachment.Image), under), $"The images under {folder}");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void LetGo(Func<AttachedImages.Attachment, bool> ofImage, string what) => Check(Ui.AwaitPumped(Waiting.Apart(() => LettingGoAsync(ofImage)),
        $"{what} to be detached", TimeSpan.FromSeconds(Pauses.Sum()).Scaled() + TimeSpan.FromMinutes(2).Scaled()), what);

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static Task<AttachedImages.LetGo> LettingGoAsync(Func<AttachedImages.Attachment, bool> ofImage) => AttachedImages.DetachAsync(ofImage,
        (disk, attempt) => ChildProcesses.Command("/usr/bin/hdiutil", attempt >= 4 ? ["detach", disk, "-force"] : ["detach", disk]), [.. Pauses.Select(seconds => TimeSpan.FromSeconds(seconds).Scaled())]);

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void Check(AttachedImages.LetGo letGo, string what) => Assert.True(letGo.Detached,
        $"{what} could not be detached: hdiutil still lists them after {letGo.Tries} tries, which said: {string.Join(" ", letGo.Said.Select(words => $"[{words}]"))}");
}
