using System.Runtime.InteropServices;

namespace RenzoBackend.Utils;

/// <summary>Hard links (Linux, glibc): one file under two names, stored once.</summary>
public static class HardLink
{
    [DllImport("libc.so.6", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    /// <summary>
    /// Makes <paramref name="dest"/> a hard link to <paramref name="src"/>, replacing
    /// whatever is there. False if the link can't be made (different disk, no support).
    /// </summary>
    public static bool Replace(string src, string dest)
    {
        string tmp = dest + ".link-" + Guid.NewGuid().ToString("N");
        try
        {
            if (Link(src, tmp) != 0)
                return false;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;   // no glibc: download as usual
        }
        try
        {
            File.Move(tmp, dest, overwrite: true);
            return true;
        }
        catch
        {
            File.Delete(tmp);
            throw;
        }
    }
}
