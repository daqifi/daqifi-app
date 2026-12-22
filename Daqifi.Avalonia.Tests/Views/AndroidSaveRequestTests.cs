using Daqifi.Avalonia.Android.Save;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The types in the request for the Android save page (#1341). A second CSV of the same name was
/// "Run.csv (1)", and the page showed each CSV file grey.
/// </summary>
public class AndroidSaveRequestTests
{
    private const string Create = "android.intent.action.CREATE_DOCUMENT";
    private const string PhoneCsv = "text/comma-separated-values";

    // As Android 10 to 16: both types give the extension csv, and the extension gives only this one.
    private static string? TypeOf(string extension) => extension switch { "csv" => PhoneCsv, "png" => "image/png", _ => null };

    private static string? ExtensionOf(string type) => type switch { "text/csv" or PhoneCsv => "csv", "image/png" => "png", _ => null };

    private static AndroidSaveRequestSpec? For(string? fileName, params string[] mimeTypes) =>
        AndroidSaveRequestSpec.For(Create, "*/*", fileName, mimeTypes, TypeOf, ExtensionOf);

    [Theory]
    [InlineData("Session 1.csv")]
    [InlineData("Run 1.5.CSV")]
    public void A_csv_is_made_as_csv_and_can_replace_the_csv_files_of_the_phone(string fileName)
    {
        var spec = For(fileName, "text/csv")!;

        Assert.Equal("text/csv", spec.Type);
        Assert.Equal(["text/csv", PhoneCsv], spec.AcceptedTypes);
    }

    [Fact]
    public void A_type_is_accepted_once()
    {
        var spec = For("Live graph.png", "image/png")!;

        Assert.Equal("image/png", spec.Type);
        Assert.Equal(["image/png"], spec.AcceptedTypes);
    }

    /// <summary>With more than one type in the options, the extension of the file selects one.</summary>
    [Fact]
    public void The_new_file_has_the_type_of_its_extension() =>
        Assert.Equal("text/csv", For("Run.csv", "image/png", "text/csv")!.Type);

    /// <summary>A phone that has no extension for text/csv puts "(1)" at the end for that type too.</summary>
    [Fact]
    public void The_type_of_the_phone_is_used_when_the_type_of_the_options_does_not_give_the_extension()
    {
        var spec = AndroidSaveRequestSpec.For(Create, "*/*", "Run.csv", ["text/csv"], TypeOf, _ => null)!;

        Assert.Equal(PhoneCsv, spec.Type);
        Assert.Equal(["text/csv", PhoneCsv], spec.AcceptedTypes);
    }

    [Theory]
    [InlineData("android.intent.action.OPEN_DOCUMENT", "*/*", "Run.csv", "text/csv")] // Import
    [InlineData("android.intent.action.OPEN_DOCUMENT_TREE", null, null, null)]        // Export All
    [InlineData("android.intent.action.SEND", "text/csv", null, null)]                // Share
    [InlineData(Create, "text/csv", "Run.csv", "text/csv")]                           // Correct already
    [InlineData(Create, "*/*", "Run.csv", null)]
    [InlineData(Create, "*/*", "Run", "text/csv")]
    [InlineData(Create, "*/*", null, "text/csv")]
    [InlineData(Create, "*/*", "Run.unknown", "text/csv")]
    public void Any_other_request_stays_as_it_is(string action, string? type, string? fileName, string? mimeType) =>
        Assert.Null(AndroidSaveRequestSpec.For(action, type, fileName, mimeType is null ? null : [mimeType], TypeOf, ExtensionOf));

    /// <summary>The spec is only a pin if the activity puts it into Avalonia's request.</summary>
    [Fact]
    public void The_activity_corrects_the_request_before_it_starts_the_page()
    {
        var activity = Code("MainActivity.cs");
        var correct = activity.IndexOf("AndroidSaveRequest.CorrectTypes(intent);", StringComparison.Ordinal);
        Assert.True(correct >= 0 && correct < activity.IndexOf("base.StartActivityForResult(intent, requestCode)", StringComparison.Ordinal));

        var request = Code("Save", "AndroidSaveRequest.cs");
        Assert.Contains("request.SetType(spec.Type)", request);
        Assert.Contains("request.PutExtra(Intent.ExtraMimeTypes, spec.AcceptedTypes.ToArray())", request);
        Assert.Contains("intent.PutExtra(Intent.ExtraIntent, request)", request);
    }

    private static string Code(params string[] file) => string.Join('\n',
        File.ReadAllLines(Path.Combine([BindingFacts.RepoRoot(), "Daqifi.Avalonia.Android", .. file]))
            .Where(line => !line.TrimStart().StartsWith("//")));
}
