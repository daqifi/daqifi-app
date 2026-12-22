namespace Daqifi.Avalonia.Android.Save;

// Plain C# with no Android types, so that Daqifi.Avalonia.Tests (net10.0) can compile this file
// by link and pin the request; AndroidSaveRequest puts it into the real Intent.

/// <summary>
/// The types that a request for the Android save page (<c>ACTION_CREATE_DOCUMENT</c>) must have (#1341).
/// </summary>
/// <remarks>
/// Avalonia 12.2.1 always gives the request the type <c>*/*</c>, and puts the types of the
/// <c>FilePickerSaveOptions</c> only in <c>EXTRA_MIME_TYPES</c>. Android then had two faults:
/// <list type="bullet">
/// <item>A second file of the same name was <c>Run.csv (1)</c>. Android keeps the extension at the end
/// only when the type of the request agrees with it (<c>FileUtils.splitFileName</c>).</item>
/// <item>Each CSV file was grey, so the user could not replace one. Android gives a <c>.csv</c> file
/// the type <c>text/comma-separated-values</c>, and the save page enables only the accepted types.</item>
/// </list>
/// </remarks>
/// <param name="Type">The type of the new file, for <c>Intent.setType</c>.</param>
/// <param name="AcceptedTypes">The types of the files that the user can replace, for <c>EXTRA_MIME_TYPES</c>.</param>
internal sealed record AndroidSaveRequestSpec(string Type, IReadOnlyList<string> AcceptedTypes)
{
    /// <summary><c>Intent.ACTION_CREATE_DOCUMENT</c>.</summary>
    internal const string ActionCreateDocument = "android.intent.action.CREATE_DOCUMENT";

    private const string AnyType = "*/*";

    /// <summary>
    /// The types for a request, or null when the request must stay as it is: it is not for the save
    /// page, it has its own type, or the phone does not know a type for the extension.
    /// </summary>
    /// <param name="action">The action of the request.</param>
    /// <param name="type">The type of the request.</param>
    /// <param name="fileName">The suggested file name, with its extension (<c>EXTRA_TITLE</c>).</param>
    /// <param name="mimeTypes">The types of the picker options (<c>EXTRA_MIME_TYPES</c>).</param>
    /// <param name="typeOfExtension">The type that the phone gives to files with an extension.</param>
    /// <param name="extensionOfType">The extension that the phone gives to files of a type.</param>
    internal static AndroidSaveRequestSpec? For(string? action, string? type, string? fileName,
        IReadOnlyList<string>? mimeTypes, Func<string, string?> typeOfExtension, Func<string, string?> extensionOfType)
    {
        if (action != ActionCreateDocument || type != AnyType || mimeTypes is not { Count: > 0 }) { return null; }

        var extension = Path.GetExtension(fileName)?.TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(extension)) { return null; }

        // The type of the options first: text/csv is the usual one, and a cloud folder stores it.
        var phoneType = typeOfExtension(extension);
        var newType = mimeTypes.FirstOrDefault(t => extensionOfType(t) == extension) ?? phoneType;
        if (newType is null) { return null; }

        return new AndroidSaveRequestSpec(newType,
            phoneType is null ? mimeTypes : [.. mimeTypes.Append(phoneType).Distinct()]);
    }
}
