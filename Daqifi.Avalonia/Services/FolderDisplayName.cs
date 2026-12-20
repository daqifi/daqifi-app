using System;
using System.Threading.Tasks;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// The name a message shows for a picked folder (#1234).
/// </summary>
/// <remarks>
/// On Android, Avalonia 12.2.1's <c>IStorageItem.Name</c> asks the documents provider for the
/// display name of the TREE URI that the folder picker returns. A provider does not answer for a
/// tree URI, so Avalonia falls back to the last segment of the URI: the tree's document ID, such as
/// <c>primary:Exports</c>. That ID is not a name to show. The Android head registers
/// <see cref="Resolver"/>, which asks the provider for the name of the tree's root document.
/// </remarks>
public static class FolderDisplayName
{
    /// <summary>The longest time the name lookup can hold the export's busy state.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Platform hook for a <c>content://</c> folder: returns the folder's display name, or null when
    /// the provider gives none. It is a blocking provider query, so it runs on a worker thread. Null
    /// where no platform registers it.
    /// </summary>
    public static Func<Uri, string?>? Resolver { get; set; }

    /// <summary>
    /// The name to show for the folder at <paramref name="path"/>, or null when there is no name to
    /// show. A folder with a file path (desktop, iOS) gets <paramref name="name"/>. A
    /// <c>content://</c> folder gets only the name that <see cref="Resolver"/> reads, on a worker
    /// thread, and <paramref name="name"/> is not read, because Avalonia reads it from the provider on
    /// the calling thread and it can be a document ID. Never throws: the name is only for a message,
    /// and an export that has finished must not fail because of it (review of PR #1243).
    /// </summary>
    public static async Task<string?> OfAsync(Uri path, Func<string> name, TimeSpan? timeout = null)
    {
        try
        {
            if (!path.IsAbsoluteUri || !string.Equals(path.Scheme, "content", StringComparison.OrdinalIgnoreCase))
            {
                return Shown(name());
            }

            if (Resolver is not { } resolver) { return null; }

            return Shown(await Task.Run(() => resolver(path)).WaitAsync(timeout ?? DefaultTimeout).ConfigureAwait(false));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Shown(string? name) => string.IsNullOrWhiteSpace(name) ? null : name;
}
