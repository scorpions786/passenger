using System.Runtime.InteropServices;
string[] names = ["caf\u00e9", "cafe\u0301"];
foreach (bool move in (bool[])[true, false])
{
    string root = Directory.CreateTempSubdirectory().FullName;
    string one = Path.Combine(root, names[0]), two = Path.Combine(root, names[1]);
    Directory.CreateDirectory(one);
    File.WriteAllText(Path.Combine(one, "in"), "1");
    string said;
    try
    {
        if (move) { Directory.Move(one, two); said = "moved"; }
        else { said = "rename " + Native.rename(one, two) + " " + Marshal.GetLastPInvokeError(); }
    }
    catch (Exception failed) { said = failed.GetType().Name + " " + failed.Message; }
    Console.WriteLine($"PROBE move={move}: {said}; listed {string.Join(",", Directory.GetFileSystemEntries(root).Select(one => Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(one)))))}");
}
static partial class Native
{
    [DllImport("libc", SetLastError = true)] public static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
}
