using System.Text.RegularExpressions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// Issue #1439: message boxes showed the text of an exception of Core or .NET, which is written for a
/// developer. This finds a new place.
/// </summary>
public sealed class ExceptionTextTests
{
    /// <summary>
    /// Each line of the app that reads the text of an exception and is not a log line, a new exception
    /// or the "Details:" part of <c>FailureText.WithDetails</c>. A new line fails here. Give the user
    /// the text of <c>FailureText</c>, or add the line when the app writes the text for a person.
    /// </summary>
    [Fact]
    public void No_new_place_shows_the_text_of_an_exception_to_the_user()
    {
        var root = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia");
        var reads = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
            .SelectMany(file => File.ReadLines(file).Select(line => $"{Path.GetFileName(file)}: {line.Trim()}"))
            .Where(line => Regex.IsMatch(line, @"\b(ex|exception|error|failure|fault|inner|blocked|mismatch)(\.InnerException|\.GetBaseException\(\))?[?!]?\.(Message|ToString\(\))"))
            .Where(line => !Regex.IsMatch(line, @"^\S+ //|\.(Information|Warning|Error|WriteLine|LeaveBreadcrumb)\(|LeaveBreadcrumb\(|throw new |WithDetails\("))
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            Expected.Order(StringComparer.Ordinal),
            reads);
    }

    private static readonly string[] Expected =
    [
        """DestinationFailureClassifier.cs: $"Could not write {name}. Choose a different location and try again.", ex.Message),""",
        """ExportDialogViewModel.cs: failure.Message ?? (DestinationFailureClassifier.IsBlocked(failure.Error) || DestinationFailureClassifier.IsDiskFull(failure.Error)""",
        """FailureText.cs: return ex.Message;""",
        """FirewallManager.cs: ex.Message),""",
        """MobileShellViewModel.cs: Status = $"{mismatch.Message} Scan again and select your device.";""",
        """PendingUpdateMarker.cs: return (null, $"The note {file} could not be read ({ex.Message}).");""",
        """PendingUpdateMarker.cs: return new PendingUpdate(null, $"The folder {_folder} could not be read ({ex.Message}).");""",
        """ScaleExpressionReader.cs: catch (NCalcEvaluationException ex) when (ex.Message.Contains("() takes", StringComparison.Ordinal))""",
        """ScaleExpressionReader.cs: error = ex.Message.ToUpperInvariant();""",
        """ScaleExpressionReader.cs: reason = $"the scale expression failed: {ex.Message}";""",
        """SdCardFailureClassifier.cs: StatusMessage: blocked.Message,""",
        """SdCardFailureClassifier.cs: StatusMessage: ex.Message,""",
        """SdCardLogParseFailure.cs: Details: ex.Message),""",
    ];
}
