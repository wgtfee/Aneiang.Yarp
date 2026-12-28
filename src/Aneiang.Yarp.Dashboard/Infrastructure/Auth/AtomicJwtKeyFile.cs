using System.Runtime.InteropServices;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Auth;

/// <summary>
/// Publishes one fully written same-directory file without replacing a
/// destination or falling back to a non-atomic copy.
/// </summary>
internal static partial class AtomicJwtKeyFile
{
    internal static bool TryPublish(string temporaryPath, string finalPath, out bool temporaryRemoved)
    {
        temporaryRemoved = false;
        if (OperatingSystem.IsWindows())
        {
            // No MOVEFILE_REPLACE_EXISTING, no MOVEFILE_COPY_ALLOWED.
            var moved = MoveFileEx(WindowsExtendedPath(temporaryPath), WindowsExtendedPath(finalPath), 0);
            temporaryRemoved = moved;
            return moved;
        }

        // POSIX link creates the final filename referencing the completed inode,
        // or fails (including EEXIST). Never copy or overwrite on failure. The
        // caller still owns and removes the temporary filename after a link.
        var fullTemp = Path.GetFullPath(temporaryPath);
        var fullFinal = Path.GetFullPath(finalPath);
        return (OperatingSystem.IsMacOS() ? LinkMac(fullTemp, fullFinal) : LinkUnix(fullTemp, fullFinal)) == 0;
    }

    private static string WindowsExtendedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + fullPath[2..];
        return @"\\?\" + fullPath;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingName, string newName, uint flags);

    [LibraryImport("libc", EntryPoint = "link",
        StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinkUnix(string existingName, string newName);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "link",
        StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinkMac(string existingName, string newName);
}