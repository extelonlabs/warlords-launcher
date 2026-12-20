using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Warlords.Launcher;

internal static class WineSteam
{
    private static readonly string[] SteamLocations =
        [@".local\share\Steam", @".var\app\com.valvesoftware.Steam\.local\share\Steam"];
    public static readonly bool Active = GetProcAddress(GetModuleHandle("ntdll.dll"), "wine_get_version") != IntPtr.Zero;

    // Wine maps the Unix filesystem through Z:. Only the drive itself is a
    // mapping boundary. Every component below it still goes through NoLinks.
    public static bool IsDriveRoot(string path) => Active && path.Length == 3
        && path[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z'
        && path[1] == ':' && path[2] == '\\';

    public static string ToDosPath(string path) =>
        Active && path.StartsWith("/", StringComparison.Ordinal) ? @"Z:" + path.Replace('/', '\\') : path;

    public static IEnumerable<string> SteamRoots()
    {
        if (!Active) yield break;
        // New Wine versions prefix Unix environment variables with WINE_HOST_.
        string? home = Environment.GetEnvironmentVariable("WINE_HOST_HOME")
            ?? Environment.GetEnvironmentVariable("WINEHOMEDIR") ?? Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) yield break;
        string user = ToDosPath(home!);
        if (!Net48.IsPathFullyQualified(user)) yield break;
        foreach (string location in SteamLocations) yield return Path.Combine(user, location);
        yield return Path.Combine(user, @".steam\steam");
    }

    // Resolve only Steam's known home aliases, never links inside a library.
    // Require both directories to refer to the same object before rewriting.
    public static string Normalize(string path)
    {
        if (!Active) return path;
        path = ToDosPath(path).Replace('/', '\\');
        foreach (string alias in new[] { @"\.steam\steam", @"\.steam\root" })
        {
            int index = path.IndexOf(alias, StringComparison.OrdinalIgnoreCase);
            if (index <= 0) continue;
            int end = index + alias.Length;
            if (end < path.Length && path[end] != '\\') continue;
            if (path.Substring(0, index).IndexOf(@"\steamapps\", StringComparison.OrdinalIgnoreCase) >= 0)
                return path;
            foreach (string location in SteamLocations)
            {
                string direct = Path.Combine(path.Substring(0, index), location);
                if (SameDirectory(path.Substring(0, end), direct))
                    return direct + path.Substring(end);
            }
        }
        return path;
    }

    private static bool SameDirectory(string first, string second)
    {
        using var a = OpenDirectory(first);
        using var b = OpenDirectory(second);
        return !a.IsInvalid && !b.IsInvalid && GetFileInformationByHandle(a, out var x)
            && GetFileInformationByHandle(b, out var y) && x.Volume == y.Volume
            && (x.High != 0 || x.Low != 0) && x.High == y.High && x.Low == y.Low;
    }

    private static SafeFileHandle OpenDirectory(string path) =>
        CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
}
