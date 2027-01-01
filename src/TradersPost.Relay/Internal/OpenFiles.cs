using System.Runtime.InteropServices;

namespace TradersPost.Relay.Internal;

internal static class OpenFiles
{
    /// <summary>How many files and connections the system lets this process have, or null when it sets no limit, as on Windows. .NET asks for as many as it can get.</summary>
    public static long? Most()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return GetLimit(OperatingSystem.IsLinux() ? 7 : 8, out var limit) == 0 && limit.Now < int.MaxValue ? (long)limit.Now : null;
        }
        catch (Exception missing) when (missing is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("libc", EntryPoint = "getrlimit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int GetLimit(int resource, out Limit limit);

    [StructLayout(LayoutKind.Sequential)]
    private struct Limit
    {
        public nuint Now;
        public nuint Largest;
    }
}
