using System.Runtime.InteropServices;

namespace DiskView.Core.Storage;

public static partial class PlatformPaths
{
    public const string HostRoot = "/run/host/root";

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeRealPath(string path, nint resolvedPath);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void NativeFree(nint ptr);

    public static bool IsSandboxed() => File.Exists("/.flatpak-info");

    // Flatpak's host-root permission provides the host's mount namespace here.
    // Keep displayed paths unchanged and translate only paths used for I/O.
    // Mount points from mountinfo are kernel-resolved paths; do not call realpath
    // on arbitrary host paths (absolute symlinks would escape into the sandbox).
    public static string HostPath(string path, bool? sandboxed = null)
    {
        if (!path.StartsWith('/') || path.Split('/').Contains("..", StringComparer.Ordinal))
        {
            throw new ArgumentException("Expected an absolute host path", nameof(path));
        }

        var isSandboxed = sandboxed ?? IsSandboxed();
        return isSandboxed ? HostRoot + path : path;
    }

    public static string MountInfo(bool? sandboxed = null)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        return isSandboxed ? HostRoot + "/proc/1/mountinfo" : "/proc/self/mountinfo";
    }

    public static string? ResolveRealPath(string path)
    {
        var ptr = NativeRealPath(path, 0);
        if (ptr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            NativeFree(ptr);
        }
    }
}
