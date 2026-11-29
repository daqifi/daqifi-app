using System.Runtime.InteropServices;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// <c>link(2)</c> on macOS and Linux, which .NET does not expose: a second name for an existing
/// file, made in one step, that fails if the name is taken. See
/// <see cref="OptimizedLoggingSessionExporter.PublishWithoutReplacing"/>.
/// </summary>
internal static partial class HardLink
{
    /// <summary>"File exists": the same value on macOS and Linux.</summary>
    internal const int EEXIST = 17;

    /// <summary>
    /// Makes <paramref name="newPath"/> a hard link to <paramref name="existingPath"/>. Returns false,
    /// with the OS error number in <paramref name="errno"/>, if it could not. Not for Windows.
    /// </summary>
    internal static bool Create(string existingPath, string newPath, out int errno)
    {
        if (Link(existingPath, newPath) == 0)
        {
            errno = 0;
            return true;
        }

        errno = Marshal.GetLastPInvokeError();
        return false;
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existingPath, string newPath);
}
