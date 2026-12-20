using System;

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
    /// <summary>
    /// Platform hook for a <c>content://</c> folder: returns the folder's display name, or null when
    /// the provider gives none. It must not throw. Null where no platform registers it.
    /// </summary>
    public static Func<Uri, string?>? Resolver { get; set; }

    /// <summary>
    /// The name to show for the folder at <paramref name="path"/>, or null when there is no name to
    /// show. A folder with a file path (desktop, iOS) keeps <paramref name="name"/>. A
    /// <c>content://</c> folder gets only the name that <see cref="Resolver"/> reads, never
    /// <paramref name="name"/>, because that can be a document ID.
    /// </summary>
    public static string? Of(Uri path, string name)
    {
        if (!path.IsAbsoluteUri || !string.Equals(path.Scheme, "content", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        return Resolver?.Invoke(path) is { } shown && !string.IsNullOrWhiteSpace(shown) ? shown : null;
    }
}
