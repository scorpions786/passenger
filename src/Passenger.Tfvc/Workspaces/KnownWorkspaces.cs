using System.Xml;
using System.Xml.Linq;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A workspace of this computer as Visual Studio or Microsoft's client wrote it down: where its server is, whose it
/// is and which folders it has here, which finds the server to ask without one being asked.</summary>
/// <param name="Id">The collection's own id, one whatever address it is reached at; null where none is written.</param>
/// <param name="Local">Whether this machine keeps what it has, in tables Visual Studio writes too.</param>
/// <param name="Folders">The folders mapped here, as this machine names them.</param>
public sealed record KnownWorkspace(Uri Collection, Guid? Id, WorkspaceName Name, string OwnerShown, string Computer, bool Local, IReadOnlyList<string> Folders);

/// <summary>The workspaces other programs wrote down on this computer, in the <c>VersionControl.config</c> each version of
/// Visual Studio and Microsoft's client keeps (its form from their WorkspaceInfo.java and InternalCacheLoader.java, named in
/// the notices). Only ever read: the file is theirs.</summary>
public static class KnownWorkspaces
{
    /// <summary>The variable naming the folder the lists are read under in place of the person's, as a test run does.</summary>
    [IdentifierHome]
    public const string Variable = "PASSENGER_TFVC_HOME";

    private const string FileName = "VersionControl.config";

    /// <summary>More than any person's list: a file past it is none.</summary>
    private const long Most = 16 * 1024 * 1024;

    /// <summary>Every workspace written down, from the file written last on: one that several name is as that one has it.
    /// Reads the disk, so never on the window's thread. A file that is missing or can't be read names none.</summary>
    public static IReadOnlyList<KnownWorkspace> Read() => Read(Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } named ? named : Home);

    /// <inheritdoc cref="Read()"/>
    internal static IReadOnlyList<KnownWorkspace> Read(string home)
    {
        List<KnownWorkspace> found = [];
        HashSet<(string, string, string)> had = [];
        foreach (FileInfo file in Files(home).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            foreach (KnownWorkspace workspace in In(file))
            {
                if (had.Add((workspace.Id?.ToString() ?? workspace.Collection.AbsoluteUri, workspace.Name.Name.ToUpperInvariant(), workspace.Name.Owner.ToUpperInvariant())))
                {
                    found.Add(workspace);
                }
            }
        }
        return found;
    }

    /// <summary>Of <paramref name="known"/>, the workspace a file or folder lies in: that of the deepest folder mapped over
    /// it. Asks the disk where each folder really is, so never on the window's thread.</summary>
    public static KnownWorkspace? Holding(IReadOnlyList<KnownWorkspace> known, string path)
    {
        KnownWorkspace? nearest = null;
        int deepest = 0;
        foreach (KnownWorkspace workspace in known)
        {
            foreach (string folder in workspace.Folders)
            {
                string real = LocalPaths.Real(folder);
                if (real.Length > deepest && PathNames.Within(path, real))
                {
                    (nearest, deepest) = (workspace, real.Length);
                }
            }
        }
        return nearest;
    }

    /// <summary>Where the programs keep a folder for each of their versions, a list in each one's <c>Cache</c>.</summary>
    private static string Home => Path.Combine(
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft")
        : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Microsoft")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".microsoft"), "Team Foundation");

    private static List<FileInfo> Files(string home)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(home).Select(version => new FileInfo(Path.Combine(version, "Cache", FileName))).Where(file => file.Exists)];
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<KnownWorkspace> In(FileInfo file)
    {
        try
        {
            // Shared whole, so the program whose file it is writes it as if nobody read it.
            using FileStream stream = new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (Streams.Bounded(stream, Most) is not { } bytes)
            {
                return [];
            }
            using XmlReader reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return [.. XDocument.Load(reader).Elements("VersionControlServer").Elements("Servers").Elements("ServerInfo").SelectMany(Of)];
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException or XmlException)
        {
            return [];
        }
    }

    private static IEnumerable<KnownWorkspace> Of(XElement server)
    {
        if (!Uri.TryCreate(Said(server, "uri"), UriKind.Absolute, out Uri? collection) || collection.Scheme is not ("https" or "http") || collection.UserInfo.Length > 0)
        {
            yield break;
        }
        Guid? id = Guid.TryParse(Said(server, "repositoryGuid"), out Guid read) && read != Guid.Empty ? read : null;
        foreach (XElement workspace in server.Elements("WorkspaceInfo"))
        {
            // One that says something else of where its state is kept is passed over, never taken for a server's.
            bool local = false;
            if (Said(workspace, "name") is { Length: > 0 } name && Said(workspace, "ownerName") is { Length: > 0 } owner
                && (Said(workspace, "isLocalWorkspace") is not { Length: > 0 } said || bool.TryParse(said, out local)))
            {
                yield return new KnownWorkspace(collection, id, new WorkspaceName(name, owner),
                    Said(workspace, "ownerDisplayName") is { Length: > 0 } shown ? shown : owner, Said(workspace, "computer") ?? string.Empty, local, [.. Mapped(workspace)]);
            }
        }
    }

    /// <summary>A workspace's folders here; those of a program too old to name them so are under WorkingFolders.</summary>
    private static IEnumerable<string> Mapped(XElement workspace) =>
        workspace.Elements("MappedPaths").Elements("MappedPath").Select(folder => Said(folder, "path"))
            .Concat(workspace.Elements("WorkingFolders").Elements("Map").Select(folder => Said(folder, "local")))
            .OfType<string>().Where(Path.IsPathFullyQualified);

    private static string? Said(XElement element, string name) => element.Attribute(name)?.Value;
}
