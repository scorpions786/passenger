using System.Globalization;
using System.Security.Cryptography;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Files' bytes that no server has, kept beside a workspace's journal before the only file that holds them goes:
/// each once, by its SHA-256, with where it lay and when. Nothing here is ever taken away but by the person.</summary>
internal sealed class KeptFiles(string folder)
{
    private const int Chunk = 81920;

    public DiskFlushes Flushes { get; init; } = DiskFlushes.Real;

    /// <summary>Copies a file there, on the disk once this answers, and tells what was copied by its hash. Throws where
    /// the file can't be read or the copy not written.</summary>
    public Md5 Keep(string file, string from)
    {
        Directory.CreateDirectory(folder);
        string made = Path.Join(folder, Guid.NewGuid().ToString("N") + AtomicFile.Temporary);
        try
        {
            (string name, Md5 hash) = Copied(file, made);
            string kept = Path.Join(folder, name);
            if (!AtomicFile.MoveNew(made, kept) && Named(kept) != name)
            {
                // One a crash or a failing disk left otherwise than its name says.
                (name, hash) = Copied(file, made);
                AtomicFile.Move(made, kept = Path.Join(folder, name));
            }
            File.AppendAllText(kept + ".from", string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:O} {from}\n"));
            Flushes.Folder(folder);
            return hash;
        }
        catch
        {
            File.Delete(made);
            throw;
        }
    }

    private (string Name, Md5 Hash) Copied(string file, string made)
    {
        using FileStream read = TfvcContents.Reading(file);
        FileStreamOptions alone = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, BufferSize = 0 };
        if (!OperatingSystem.IsWindows())
        {
            alone.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using FileStream written = new(made, alone);
        using IncrementalHash name = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] chunk = new byte[Chunk];
        while (read.Read(chunk) is > 0 and int got)
        {
            written.Write(chunk, 0, got);
            name.AppendData(chunk, 0, got);
            hash.AppendData(chunk, 0, got);
        }
        Flushes.File(written);
        return (Convert.ToHexStringLower(name.GetHashAndReset()), Md5.Of(hash.GetHashAndReset()));
    }

    private static string Named(string kept)
    {
        using FileStream read = TfvcContents.Reading(kept);
        return Convert.ToHexStringLower(SHA256.HashData(read));
    }
}
