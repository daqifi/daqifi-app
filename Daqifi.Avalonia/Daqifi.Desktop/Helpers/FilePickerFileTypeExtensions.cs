using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Platform.Storage;

namespace Daqifi.Desktop.Helpers;

/// <summary>Makes a file window show the files of a type also when the extension is in upper case (#1312).</summary>
internal static class FilePickerFileTypeExtensions
{
    /// <summary>
    /// On Linux, <paramref name="type"/> with patterns that ignore case: the file windows there
    /// compare them letter by letter, so <c>*.csv</c> hides <c>DATA.CSV</c>. On the other systems,
    /// <paramref name="type"/> itself.
    /// </summary>
    internal static FilePickerFileType IgnoringCase(this FilePickerFileType type) =>
        !OperatingSystem.IsLinux() || type.Patterns is null
            ? type
            : new FilePickerFileType(type.Name)
            {
                Patterns = IgnoringCase(type.Patterns),
                MimeTypes = type.MimeTypes,
                AppleUniformTypeIdentifiers = type.AppleUniformTypeIdentifiers,
            };

    /// <summary>
    /// The patterns, then the same ones for any case: <c>*.csv</c>, <c>*.[cC][sS][vV]</c>. The plain
    /// pattern must stay the first one: on a save, Avalonia takes the extension for a name that has
    /// none from the first pattern, and the file would get the name <c>run1.[cC][sS][vV]</c>.
    /// </summary>
    internal static IReadOnlyList<string> IgnoringCase(IReadOnlyList<string> patterns) =>
    [
        .. patterns,
        .. patterns.Select(pattern => string.Concat(pattern.Select(c =>
            char.IsAsciiLetter(c) ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : c.ToString()))),
    ];
}
