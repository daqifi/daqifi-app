using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins the Export dialog opening ready to export: a destination already in the box, and the
/// timestamp format and averaging of the last export that worked, kept across opens and restarts.
///
/// <para>
/// Before, the path box started empty and could not be typed in, so Export stayed disabled until the
/// user pressed Browse on every open, and the other choices went back to their defaults each time.
/// </para>
///
/// <para>
/// Every store and folder here is under this test's own temp root. The real dialogs read
/// <see cref="ExportChoicesStore.Default"/>, which lives in the data directory the test assembly
/// already points at a throwaway path; these tests never touch even that one.
/// </para>
/// </summary>
public sealed class ExportRememberedChoicesTests : IDisposable
{
    private readonly string _root;
    private readonly string _documents;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public ExportRememberedChoicesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-choices-" + Guid.NewGuid().ToString("N"));
        _documents = Path.Combine(_root, "Documents");
        Directory.CreateDirectory(_documents);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    private string StorePath => Path.Combine(_root, "appdata", "ExportChoices.xml");

    private ExportChoicesStore NewStore() => new(StorePath);

    private ExportDialogViewModel OpenSingle(LoggingSession session, string? fallbackFolder = null)
    {
        var viewModel = new ExportDialogViewModel(_contexts, session.ID, id => id == session.ID ? session.Name : null);
        viewModel.ApplyRememberedChoices(NewStore(), fallbackFolder ?? _documents);
        return viewModel;
    }

    [Theory]
    [InlineData("Scope run 1?.csv")]
    [InlineData("Scope: pass 2.csv")]
    [InlineData("Data|run 3.csv")]
    [InlineData("NUL.csv")]
    public async Task The_path_box_respects_the_current_os_and_keeps_legal_unix_names(string file)
    {
        using var dialog = OpenSingle(SeedSession("Scope"));
        dialog.ExportFilePath = Path.Combine(_documents, file);

        Assert.Equal(OperatingSystem.IsWindows(), dialog.ExportLocationError is not null);
        Assert.Equal(!OperatingSystem.IsWindows(), dialog.ExportLoggingSessionsCommand.CanExecute(null));
        Assert.Equal(OperatingSystem.IsWindows() ? "Scope.csv" : file, dialog.ExportFilePickerOptions(await dialog.DestinationAsync()).SuggestedFileName);
    }

    [Theory]
    [InlineData(@"C:\Lab results\Scope run 1.csv")]
    [InlineData(@"\\server\share\Lab results\Scope run 1.csv")]
    [InlineData(@"\\?\C:\Lab results\Scope run 1.csv")]
    [InlineData("/tmp/Lab results/Scope run 1.csv")]
    public void Drive_and_unc_prefixes_are_not_part_of_the_file_name(string path) =>
        Assert.Null(ExportFileNamer.DestinationNameError(path));

    [Fact]
    public async Task Correcting_the_name_clears_the_error_and_enables_export()
    {
        using var dialog = OpenSingle(SeedSession("Scope"));
        var updates = 0;
        dialog.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(dialog.ExportLocationError)) { updates++; }
        };

        dialog.ExportFilePath = Path.Combine(_documents, "Scope\0.csv");
        Assert.Contains("control characters", dialog.ExportLocationError);
        Assert.False(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.False(dialog.IsExportComplete);
        Assert.False(dialog.IsExporting);

        dialog.ExportFilePath = Path.Combine(_documents, "Scope run 1.csv");
        Assert.Null(dialog.ExportLocationError);
        Assert.True(dialog.ExportLoggingSessionsCommand.CanExecute(null));
        Assert.Equal(2, updates);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(dialog.ExportSucceeded);
        Assert.True(File.Exists(dialog.ExportFilePath));
    }

    [Fact]
    public void With_nothing_remembered_a_single_session_opens_on_its_csv_in_the_fallback_folder()
    {
        var session = SeedSession("Pump test");

        var viewModel = OpenSingle(session);

        Assert.Equal(Path.Combine(_documents, "Pump test.csv"), viewModel.ExportFilePath);
        Assert.True(viewModel.ExportLoggingSessionsCommand.CanExecute(null));
        // The defaults stand when nothing was remembered.
        Assert.True(viewModel.ExportAllSelected);
        Assert.False(viewModel.ExportAverageSelected);
        Assert.False(viewModel.ExportRelativeTime);
        Assert.Equal("2", viewModel.AverageQuantityText);
    }

    [Fact]
    public void An_existing_file_is_never_the_pre_filled_destination()
    {
        var session = SeedSession("Pump test");
        File.WriteAllText(Path.Combine(_documents, "Pump test.csv"), "keep me");
        File.WriteAllText(Path.Combine(_documents, "Pump test (2).csv"), "keep me too");

        var viewModel = OpenSingle(session);

        Assert.Equal(Path.Combine(_documents, "Pump test (3).csv"), viewModel.ExportFilePath);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(_documents, "Pump test.csv")));
    }

    /// <summary>A folder of that name is as taken as a file is.</summary>
    [Fact]
    public void A_folder_with_the_csv_name_also_counts_as_taken()
    {
        var session = SeedSession("Pump test");
        Directory.CreateDirectory(Path.Combine(_documents, "Pump test.csv"));

        var viewModel = OpenSingle(session);

        Assert.Equal(Path.Combine(_documents, "Pump test (2).csv"), viewModel.ExportFilePath);
    }

    [Fact]
    public void Several_sessions_open_on_the_folder_itself()
    {
        var first = SeedSession("One");
        var second = SeedSession("Two");

        var viewModel = new ExportDialogViewModel(_contexts, new[] { first, second });
        viewModel.ApplyRememberedChoices(NewStore(), _documents);

        Assert.Equal(_documents, viewModel.ExportFilePath);
    }

    /// <summary>
    /// The round trip, and across a "restart": the second dialog reads the file through a store
    /// object that never saw the save.
    /// </summary>
    [Fact]
    public async Task A_successful_export_is_remembered_for_the_next_open()
    {
        var session = SeedSession("Pump test", samples: 10);
        var exportFolder = Directory.CreateDirectory(Path.Combine(_root, "exports")).FullName;

        var first = OpenSingle(session);
        first.ExportFilePath = Path.Combine(exportFolder, "run.csv");
        first.ExportRelativeTime = true;
        first.ExportAllSelected = false;
        first.ExportAverageSelected = true;
        first.AverageQuantityText = "5";
        await first.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(first.ExportSucceeded, first.ExportResultMessage);

        var second = OpenSingle(session);

        Assert.Equal(Path.Combine(exportFolder, "Pump test.csv"), second.ExportFilePath);
        Assert.True(second.ExportRelativeTime);
        Assert.True(second.ExportAverageSelected);
        Assert.False(second.ExportAllSelected);
        Assert.Equal("5", second.AverageQuantityText);
    }

    /// <summary>Somebody who works in MATLAB gets a MATLAB file again, under a free name of that type.</summary>
    [Fact]
    public async Task The_type_of_the_file_is_remembered_for_one_and_for_several_sessions()
    {
        var session = SeedSession("Pump test", samples: 10);
        var first = OpenSingle(session);
        File.WriteAllText(Path.Combine(_documents, "Pump test.csv"), "a CSV file does not take the name of a MATLAB file");
        File.WriteAllText(Path.Combine(_documents, "Pump test (2).csv"), "nor the next one");
        first.FileType = ExportFileType.Matlab;
        await first.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(first.ExportSucceeded, first.ExportResultMessage);
        Assert.True(File.Exists(Path.Combine(_documents, "Pump test.mat")));

        var second = OpenSingle(session);
        var several = OpenAll(session, SeedSession("Two"));

        Assert.Same(ExportFileType.Matlab, second.FileType);
        Assert.Equal(Path.Combine(_documents, "Pump test (2).mat"), second.ExportFilePath);
        Assert.Same(ExportFileType.Matlab, several.FileType);
        Assert.Equal(_documents, several.ExportFilePath);
    }

    /// <summary>A web page is only for one session, a newer version can know more types, and an older one saved none.</summary>
    [Theory]
    [InlineData("html")]
    [InlineData("future")]
    [InlineData(null)]
    public void A_type_that_this_export_does_not_offer_opens_as_CSV(string? type)
    {
        NewStore().Save(new ExportChoices(_documents, RelativeTime: true, Average: false, AverageWindow: 2, type));

        var viewModel = OpenAll(SeedSession("One"), SeedSession("Two"));

        Assert.Same(ExportFileType.Csv, viewModel.FileType);
        Assert.True(viewModel.ExportRelativeTime);
    }

    /// <summary>The remembered type does not change what "Open in spreadsheet" makes.</summary>
    [Fact]
    public void Open_in_spreadsheet_makes_a_workbook_whatever_type_is_remembered()
    {
        NewStore().Save(new ExportChoices(_documents, RelativeTime: false, Average: false, AverageWindow: 2, "mat"));

        var viewModel = OpenSingle(SeedSession("Pump test"));
        viewModel.PrepareToOpen();

        Assert.Same(ExportFileType.Workbook, viewModel.FileType);
        Assert.Equal(Path.Combine(_documents, "Pump test.xlsx"), viewModel.ExportFilePath);
        Assert.Equal("mat", NewStore().Load()?.FileType);
    }

    /// <summary>
    /// And the other direction, so restoring cannot be "always relative, always averaged": a
    /// remembered absolute, all-samples export reopens that way over a dialog set the other way.
    /// </summary>
    [Fact]
    public void Remembered_defaults_restore_as_defaults()
    {
        var session = SeedSession("Pump test");
        NewStore().Save(new ExportChoices(_documents, RelativeTime: false, Average: false, AverageWindow: 9));

        var viewModel = new ExportDialogViewModel(_contexts, session.ID, _ => session.Name)
        {
            ExportRelativeTime = true,
            ExportAllSelected = false,
            ExportAverageSelected = true,
        };
        viewModel.ApplyRememberedChoices(NewStore(), _documents);

        Assert.False(viewModel.ExportRelativeTime);
        Assert.True(viewModel.ExportAllSelected);
        Assert.False(viewModel.ExportAverageSelected);
        Assert.Equal("9", viewModel.AverageQuantityText);
    }

    /// <summary>Only an export that worked is remembered: a failed one leaves the file as it was.</summary>
    [Fact]
    public async Task A_failed_export_is_not_remembered()
    {
        var session = SeedSession("Pump test", samples: 0);
        var viewModel = OpenSingle(session);
        viewModel.ExportRelativeTime = true;

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Null(NewStore().Load());
    }

    /// <summary>
    /// A folder deleted since, and a relative one. "." exists wherever the tests run, so only the
    /// full-path check keeps it out: a relative folder means whatever the app's working folder
    /// happens to be.
    /// </summary>
    [Theory]
    [InlineData("gone")]
    [InlineData("relative")]
    public void A_remembered_folder_that_cannot_be_used_falls_back(string kind)
    {
        var session = SeedSession("Pump test");
        var remembered = kind == "gone" ? Path.Combine(_root, "deleted-since") : ".";
        NewStore().Save(new ExportChoices(remembered, RelativeTime: true, Average: false, AverageWindow: 2));

        var viewModel = OpenSingle(session);

        Assert.Equal(Path.Combine(_documents, "Pump test.csv"), viewModel.ExportFilePath);
        // The folder falling back does not throw away the other choices.
        Assert.True(viewModel.ExportRelativeTime);
    }

    [Fact]
    public void With_no_usable_folder_at_all_the_box_stays_empty()
    {
        var session = SeedSession("Pump test");

        var viewModel = OpenSingle(session, fallbackFolder: Path.Combine(_root, "no-documents"));

        Assert.Equal(string.Empty, viewModel.ExportFilePath);
        Assert.False(viewModel.ExportLoggingSessionsCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("<ExportChoices><Folder>")]
    [InlineData("<ExportChoices><AverageWindow>lots</AverageWindow></ExportChoices>")]
    public void A_damaged_file_reads_as_nothing_remembered(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        File.WriteAllText(StorePath, content);
        var session = SeedSession("Pump test");

        var viewModel = OpenSingle(session);

        Assert.Null(NewStore().Load());
        Assert.Equal(Path.Combine(_documents, "Pump test.csv"), viewModel.ExportFilePath);
        Assert.Equal("2", viewModel.AverageQuantityText);
    }

    /// <summary>A remembered N that cannot produce a row is not put back in the box.</summary>
    [Fact]
    public void A_remembered_window_below_one_keeps_the_default()
    {
        var session = SeedSession("Pump test");
        NewStore().Save(new ExportChoices(_documents, RelativeTime: false, Average: true, AverageWindow: 0));

        var viewModel = OpenSingle(session);

        Assert.Equal("2", viewModel.AverageQuantityText);
        Assert.True(viewModel.IsAverageQuantityValid);
    }

    /// <summary>
    /// The UI-test hook exports with the default options whatever is remembered, and remembers
    /// nothing itself.
    /// </summary>
    [Fact]
    public async Task The_test_hook_ignores_and_keeps_out_of_the_remembered_choices()
    {
        var session = SeedSession("Pump test", samples: 10);
        var remembered = new ExportChoices(_documents, RelativeTime: true, Average: true, AverageWindow: 5);
        NewStore().Save(remembered);
        var viewModel = OpenSingle(session);
        Assert.True(viewModel.ExportRelativeTime);

        await viewModel.ExportToDirectoryAsync(Path.Combine(_root, "hook"));

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.False(viewModel.ExportRelativeTime);
        Assert.True(viewModel.ExportAllSelected);
        Assert.False(viewModel.ExportAverageSelected);
        Assert.Equal(remembered, NewStore().Load());
    }

    /// <summary>A relative folder of the UI-test hook is in the working directory of the harness, as
    /// before, and not in the folder that the dialog suggests.</summary>
    [Fact]
    public async Task The_test_hook_reads_a_relative_folder_against_the_working_directory()
    {
        var name = "export-hook-" + Guid.NewGuid().ToString("N");
        var folder = Path.GetFullPath(name);
        try
        {
            await OpenSingle(SeedSession("Pump test", samples: 3)).ExportToDirectoryAsync(name);

            Assert.True(File.Exists(Path.Combine(folder, "Pump test.csv")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// The save picker suggests the name in the box, so the free name the dialog chose is the one
    /// the panel offers, rather than the taken one it would ask to replace.
    /// </summary>
    [Fact]
    public async Task The_save_picker_suggests_the_pre_filled_name()
    {
        var session = SeedSession("Pump test");
        File.WriteAllText(Path.Combine(_documents, "Pump test.csv"), "taken");

        var viewModel = OpenSingle(session);

        Assert.Equal("Pump test (2).csv", viewModel.ExportFilePickerOptions(await viewModel.DestinationAsync()).SuggestedFileName);
    }

    /// <summary>
    /// "Export All" with exactly one logged session. Its Browse is a folder picker, so the box holds
    /// a folder, and the session must land inside it. It used to fail with "Could not export
    /// 'Documents'": the dialog chose file-or-folder by the session count, so with one session it
    /// tried to write the CSV over the folder itself. One click makes this the common path, since
    /// the box now opens on a folder.
    /// </summary>
    [Fact]
    public async Task Export_all_with_one_session_writes_into_the_folder()
    {
        var session = SeedSession("Only", samples: 3);
        var viewModel = new ExportDialogViewModel(_contexts, new[] { session });
        viewModel.ApplyRememberedChoices(NewStore(), _documents);
        Assert.Equal(_documents, viewModel.ExportFilePath);

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.True(File.Exists(Path.Combine(_documents, "Only.csv")));
        Assert.Equal(_documents, NewStore().Load()?.Folder);
    }

    /// <summary>Export All remembers the folder it wrote to, not the one it suggested.</summary>
    [Fact]
    public async Task Export_all_remembers_the_folder_the_user_changed_to()
    {
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var viewModel = new ExportDialogViewModel(_contexts, new[] { SeedSession("Only", samples: 3) });
        viewModel.ApplyRememberedChoices(NewStore(), _documents);

        viewModel.ExportFilePath = other;
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(other, NewStore().Load()?.Folder);
    }

    private ExportDialogViewModel OpenAll(params LoggingSession[] sessions)
    {
        var viewModel = new ExportDialogViewModel(_contexts, sessions);
        viewModel.ApplyRememberedChoices(NewStore(), _documents);
        return viewModel;
    }

    /// <summary>
    /// A folder typed without a full path is in the folder the dialog suggested. The box then holds the
    /// full path, which the result page, OPEN FOLDER and the next open use. It was read against the
    /// working directory of the app.
    /// </summary>
    [Theory]
    [InlineData("sub", "sub")]
    [InlineData(" sub ", "sub")]
    [InlineData("\"sub\"", "sub")]
    [InlineData("sub/deep", "sub/deep")]
    [InlineData("run 1.5", "run 1.5")]
    [InlineData(".", "")]
    public async Task Export_all_puts_a_typed_folder_in_the_suggested_folder(string typed, string expected)
    {
        Directory.CreateDirectory(Path.Combine(_documents, "sub", "deep"));
        Directory.CreateDirectory(Path.Combine(_documents, "run 1.5"));
        var folder = Path.GetFullPath(expected, _documents);
        var viewModel = OpenAll(SeedSession("One", samples: 3), SeedSession("Two", samples: 3));

        viewModel.ExportFilePath = typed;
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(folder, viewModel.ExportFilePath);
        Assert.True(File.Exists(Path.Combine(folder, "One.csv")));
        Assert.True(File.Exists(Path.Combine(folder, "Two.csv")));
        Assert.Equal(folder, NewStore().Load()?.Folder);
    }

    /// <summary>The export makes no folder, as before. The page shows the full path that does not exist.</summary>
    [Fact]
    public async Task Export_all_refuses_a_typed_folder_that_does_not_exist_and_says_where()
    {
        var viewModel = OpenAll(SeedSession("One", samples: 3));

        viewModel.ExportFilePath = "sub";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal(Path.Combine(_documents, "sub"), viewModel.ExportFilePath);
        Assert.False(Path.Exists(viewModel.ExportFilePath));
    }

    /// <summary>The same name typed again after a failure is the same folder, not one inside it.</summary>
    [Fact]
    public async Task Export_all_reads_the_same_typed_folder_the_same_way_after_a_failure()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_documents, "sub")).FullName;
        var deleted = new LoggingSession { ID = 999, Name = "Deleted" };
        var viewModel = OpenAll(SeedSession("One", samples: 3), deleted);
        viewModel.ExportFilePath = "sub";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.False(viewModel.ExportSucceeded);

        viewModel.RetryExportCommand.Execute(null);
        viewModel.ExportFilePath = "sub";

        Assert.Equal(sub, await viewModel.DestinationAsync());
    }

    /// <summary>A folder chosen with Browse is the one that a typed folder is then in.</summary>
    [Fact]
    public async Task Export_all_puts_a_typed_folder_in_the_picked_folder()
    {
        var picked = Path.Combine(_root, "picked");
        var sub = Directory.CreateDirectory(Path.Combine(picked, "sub")).FullName;
        var viewModel = OpenAll(SeedSession("One", samples: 3));

        viewModel.AcceptPickedFolder(picked);
        Assert.Equal(picked, viewModel.ExportFilePath);
        viewModel.ExportFilePath = "sub";

        Assert.Equal(sub, await viewModel.DestinationAsync());
    }

    /// <summary>A full path stays as it is: a folder name on macOS and Linux can end in a space.</summary>
    [Fact]
    public async Task Export_all_keeps_a_full_path_as_it_is()
    {
        var viewModel = OpenAll(SeedSession("One"));

        viewModel.ExportFilePath = _documents + " ";

        Assert.Equal(_documents + " ", await viewModel.DestinationAsync());
    }

    [Fact]
    public async Task Export_all_takes_a_tilde_as_the_home_folder_on_macos_and_linux()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var viewModel = OpenAll(SeedSession("One"));

        viewModel.ExportFilePath = "~/runs";

        Assert.Equal(OperatingSystem.IsWindows() ? Path.GetFullPath("~/runs", _documents) : home + "/runs",
            await viewModel.DestinationAsync());
    }

    /// <summary>
    /// A path typed into the box that names an existing file — an earlier export, say — is not
    /// replaced: nothing asked. The export stops before it writes, says why, and the file is as it
    /// was (review of PR #722).
    /// </summary>
    [Fact]
    public async Task A_typed_path_never_replaces_an_existing_file()
    {
        var session = SeedSession("Pump test", samples: 3);
        var earlier = Path.Combine(_documents, "earlier.csv");
        File.WriteAllText(earlier, "keep me");
        var viewModel = OpenSingle(session);

        viewModel.ExportFilePath = earlier;
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Contains("'earlier.csv' already exists", viewModel.ExportResultMessage, StringComparison.Ordinal);
        Assert.Equal("keep me", File.ReadAllText(earlier));
        Assert.Null(NewStore().Load());
    }

    /// <summary>
    /// Text with no folder goes into the folder the dialog suggested, with <c>.csv</c>, and the box
    /// then holds the full path, which the result page and OPEN FOLDER use. It went to the working
    /// directory of the app, with no extension, and the page did not say where (issue #1280).
    /// </summary>
    [Theory]
    [InlineData("test1", "test1.csv")]
    [InlineData("my test.csv", "my test.csv")]
    [InlineData("2026.12.21", "2026.12.21.csv")]
    [InlineData("sub", "sub.csv")]
    [InlineData("sub/test1", "sub/test1.csv")]
    public async Task A_typed_name_is_exported_to_the_suggested_folder(string typed, string expected)
    {
        Directory.CreateDirectory(Path.Combine(_documents, "sub"));
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.ExportFilePath = typed;
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(Path.GetFullPath(expected, _documents), viewModel.ExportFilePath);
        Assert.Contains("AI0", File.ReadAllText(viewModel.ExportFilePath), StringComparison.Ordinal);
    }

    /// <summary>On Windows a backslash is a separator. On macOS and Linux it is a legal character in a name.</summary>
    [Fact]
    public async Task A_typed_backslash_follows_the_current_os()
    {
        Directory.CreateDirectory(Path.Combine(_documents, "sub"));
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.ExportFilePath = @"sub\test1";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(Path.GetFullPath(@"sub\test1.csv", _documents), viewModel.ExportFilePath);
        Assert.True(File.Exists(viewModel.ExportFilePath));
    }

    /// <summary>The extension is added before the "already exists" check, so a short name replaces nothing.</summary>
    [Fact]
    public async Task A_typed_name_never_replaces_the_csv_of_that_name()
    {
        var earlier = Path.Combine(_documents, "test1.csv");
        File.WriteAllText(earlier, "keep me");
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.ExportFilePath = "test1";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Contains("'test1.csv' already exists", viewModel.ExportResultMessage, StringComparison.Ordinal);
        Assert.Equal("keep me", File.ReadAllText(earlier));
        Assert.False(Path.Exists(Path.Combine(_documents, "test1")));
    }

    /// <summary>
    /// The folder of a typed name is the last one chosen, in the save panel or by an export that
    /// started, as the box showed it. A folder that does not exist does not become it.
    /// </summary>
    [Fact]
    public async Task A_typed_name_goes_to_the_folder_last_chosen()
    {
        var picked = Directory.CreateDirectory(Path.Combine(_root, "picked")).FullName;
        var typed = Directory.CreateDirectory(Path.Combine(_root, "typed")).FullName;
        File.WriteAllText(Path.Combine(typed, "taken.csv"), "keep me");
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.AcceptPickedFile(Path.Combine(picked, "run.csv"));
        viewModel.ExportFilePath = "test1";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.Equal(Path.GetFullPath("test1.csv", picked), viewModel.ExportFilePath);

        // This export is refused, and the box still shows its folder.
        viewModel.ExportFilePath = Path.Combine(typed, "taken");
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.False(viewModel.ExportSucceeded);

        viewModel.ExportFilePath = "missing/test2";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal(Path.GetFullPath("missing/test2.csv", typed), viewModel.ExportFilePath);

        viewModel.ExportFilePath = "test2";
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);
        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal(Path.GetFullPath("test2.csv", typed), viewModel.ExportFilePath);
    }

    /// <summary>A typed path to a folder is refused, as before: it does not give a "Documents.csv" beside it.</summary>
    [Fact]
    public async Task A_typed_folder_is_refused()
    {
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.ExportFilePath = _documents;
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal(_documents, viewModel.ExportFilePath);
        Assert.False(File.Exists(_documents + ".csv"));
        Assert.Empty(Directory.GetFiles(_documents));
    }

    /// <summary>
    /// A file with no <c>.csv</c> that the user agreed to replace is the file that is replaced. The
    /// panel of some Linux desktops gives such a name.
    /// </summary>
    [Fact]
    public async Task A_file_with_no_extension_chosen_in_the_save_panel_is_replaced()
    {
        var earlier = Path.Combine(_documents, "earlier");
        File.WriteAllText(earlier, "old");
        var viewModel = OpenSingle(SeedSession("Pump test", samples: 3));

        viewModel.AcceptPickedFile(earlier);
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Contains("AI0", File.ReadAllText(earlier), StringComparison.Ordinal);
        Assert.False(File.Exists(earlier + ".csv"));
    }

    /// <summary>Browse suggests the name the export would write.</summary>
    [Fact]
    public async Task Browse_after_a_typed_name_suggests_it_with_csv()
    {
        var viewModel = OpenSingle(SeedSession("Pump test"));
        viewModel.ExportFilePath = "test1";

        Assert.Equal("test1.csv", viewModel.ExportFilePickerOptions(await viewModel.DestinationAsync()).SuggestedFileName);
    }

    /// <summary>Windows "Copy as path" adds quotation marks, which are not part of the folder name.</summary>
    [Fact]
    public void Export_all_accepts_a_quoted_folder()
    {
        var viewModel = OpenAll(SeedSession("One"));

        viewModel.ExportFilePath = $"\"{_documents}\"";

        Assert.Null(viewModel.ExportLocationError);
    }

    /// <summary>The name check sees the name that is written, without the quotation marks around it.</summary>
    [Theory]
    [InlineData("\"test1.csv\"", false)]
    [InlineData("NUL", true)]
    [InlineData("run 1?", true)]
    public void The_name_check_sees_the_final_name(string typed, bool refusedOnWindows)
    {
        var viewModel = OpenSingle(SeedSession("Pump test"));
        viewModel.ExportFilePath = typed;

        Assert.Equal(refusedOnWindows && OperatingSystem.IsWindows(), viewModel.ExportLocationError is not null);
    }

    [Theory]
    [InlineData("test1", "test1.csv")]
    [InlineData(" test1 ", "test1.csv")]
    [InlineData("test1.", "test1.csv")]
    [InlineData("run 1.5", "run 1.5.csv")]
    [InlineData("book.xlsx", "book.xlsx.csv")]
    [InlineData("run.csv", "run.csv")]
    [InlineData("run.CSV", "run.CSV")]
    [InlineData("run.txt", "run.txt")]
    [InlineData("run.Tsv", "run.Tsv")]
    [InlineData("\"my test\"", "my test.csv")]
    [InlineData("\"/data/my test.csv\"", "/data/my test.csv")]
    [InlineData("/data/run", "/data/run.csv")]
    [InlineData("sub/", "sub/")]
    [InlineData("sub/..", "sub/..")]
    [InlineData("", "")]
    public void A_typed_path_gets_csv_unless_it_has_a_text_extension(string typed, string expected) =>
        Assert.Equal(expected, ExportFileNamer.CompletePath(typed, ExportFileType.Csv));

    /// <summary>
    /// The path box runs this for each change, on the UI thread, so it must not ask the disk whether
    /// the path is a folder: a network share can take seconds to answer (review of PR #1284). The
    /// result for a folder that exists is thus the same as for any other name.
    /// </summary>
    [Fact]
    public void Completing_a_typed_path_reads_only_the_text() =>
        Assert.Equal(_documents + ".csv", ExportFileNamer.CompletePath(_documents, ExportFileType.Csv));

    [Fact]
    public void A_tilde_is_the_home_folder_on_macos_and_linux()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(OperatingSystem.IsWindows() ? "~/run.csv" : home + "/run.csv", ExportFileNamer.CompletePath("~/run", ExportFileType.Csv));
    }

    /// <summary>The pre-filled name was free when the dialog opened; a file made there since is safe too.</summary>
    [Fact]
    public async Task A_file_that_appears_at_the_pre_filled_path_is_not_replaced()
    {
        var session = SeedSession("Pump test", samples: 3);
        var viewModel = OpenSingle(session);
        File.WriteAllText(viewModel.ExportFilePath, "made after the dialog opened");

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal("made after the dialog opened", File.ReadAllText(Path.Combine(_documents, "Pump test.csv")));
    }

    /// <summary>
    /// The save panel asks "Replace?" itself, so the file it returns may be replaced. Choosing it
    /// there is the way the refusal above tells the user to do it.
    /// </summary>
    [Fact]
    public async Task A_file_chosen_in_the_save_panel_is_replaced()
    {
        var session = SeedSession("Pump test", samples: 3);
        var earlier = Path.Combine(_documents, "earlier.csv");
        File.WriteAllText(earlier, "old");
        var viewModel = OpenSingle(session);

        viewModel.AcceptPickedFile(earlier);
        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Contains("AI0", File.ReadAllText(earlier), StringComparison.Ordinal);
    }

    /// <summary>
    /// The reviewer's case on PR #722: a session called "Calibration", an unrelated
    /// <c>Calibration.csv</c> already in Documents, Export All opened with the pre-filled folder and
    /// the default choices, then Export. The export reported success and replaced the file, because
    /// the folder path took the session's name with no look at the folder. Now the session gets the
    /// next free name, and the file that was there is untouched. Checked with one session and with
    /// two.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Export_all_into_the_pre_filled_folder_never_replaces_a_file(int sessionCount)
    {
        var sessions = new List<LoggingSession> { SeedSession("Calibration", samples: 3) };
        if (sessionCount == 2) { sessions.Add(SeedSession("Other", samples: 3)); }
        var unrelated = Path.Combine(_documents, "Calibration.csv");
        File.WriteAllText(unrelated, "an unrelated measurement");
        var viewModel = new ExportDialogViewModel(_contexts, sessions);
        viewModel.ApplyRememberedChoices(NewStore(), _documents);
        Assert.Equal(_documents, viewModel.ExportFilePath);

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal("an unrelated measurement", File.ReadAllText(unrelated));
        Assert.Contains("AI0", File.ReadAllText(Path.Combine(_documents, "Calibration (2).csv")), StringComparison.Ordinal);
        Assert.Equal(sessionCount + 1, Directory.GetFiles(_documents).Length);
    }

    /// <summary>
    /// A name taken on disk and a name taken within the batch, together: two sessions called "Run"
    /// and a "Run.csv" and "Run (2).csv" already there give "Run (3).csv" and "Run (4).csv".
    /// </summary>
    [Fact]
    public async Task Export_all_skips_names_taken_on_disk_and_in_the_batch()
    {
        var first = SeedSession("Run", samples: 3);
        var second = SeedSession("Run", samples: 3);
        File.WriteAllText(Path.Combine(_documents, "Run.csv"), "old 1");
        File.WriteAllText(Path.Combine(_documents, "Run (2).csv"), "old 2");
        var viewModel = new ExportDialogViewModel(_contexts, new[] { first, second }) { ExportFilePath = _documents };

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(viewModel.ExportSucceeded, viewModel.ExportResultMessage);
        Assert.Equal("old 1", File.ReadAllText(Path.Combine(_documents, "Run.csv")));
        Assert.Equal("old 2", File.ReadAllText(Path.Combine(_documents, "Run (2).csv")));
        Assert.True(File.Exists(Path.Combine(_documents, "Run (3).csv")));
        Assert.True(File.Exists(Path.Combine(_documents, "Run (4).csv")));
    }

    /// <summary>
    /// The reviewer's case on PR #722: Browse to a FREE name, so the save panel asks nothing; then a
    /// file is made at that path before Export. The panel never asked to replace it, so it is kept.
    /// </summary>
    [Fact]
    public async Task A_file_made_after_a_free_name_was_picked_is_not_replaced()
    {
        var session = SeedSession("Pump test", samples: 3);
        var fresh = Path.Combine(_documents, "fresh.csv");
        var viewModel = OpenSingle(session);
        viewModel.AcceptPickedFile(fresh);
        File.WriteAllText(fresh, "a measurement made after Browse");

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.False(viewModel.ExportSucceeded);
        Assert.Contains("'fresh.csv' already exists, and it was not replaced", viewModel.ExportResultMessage, StringComparison.Ordinal);
        Assert.Equal("a measurement made after Browse", File.ReadAllText(fresh));
    }

    /// <summary>
    /// A file made at the destination DURING the export — after every check the dialog makes before
    /// it writes — is kept as well: the final move does not replace a file the user did not confirm.
    /// The file is made from inside the export, on its first database read after the pre-flight.
    /// </summary>
    [Fact]
    public async Task A_file_made_during_the_export_is_not_replaced()
    {
        var session = SeedSession("Pump test", samples: 3);
        var destination = Path.Combine(_documents, "Pump test.csv");
        var contexts = new ActOnContext(_contexts, call: 2, () => File.WriteAllText(destination, "made mid-export"));
        var viewModel = new ExportDialogViewModel(contexts, session.ID, _ => session.Name);
        viewModel.ApplyRememberedChoices(NewStore(), _documents);
        Assert.Equal(destination, viewModel.ExportFilePath);

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(contexts.Acted);
        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal(
            "'Pump test.csv' already exists, and it was not replaced. To replace it, press Browse and choose it there. Or type another name.",
            viewModel.ExportResultMessage);
        Assert.Equal("made mid-export", File.ReadAllText(destination));
        Assert.DoesNotContain(Directory.GetFiles(_documents), f => Path.GetFileName(f).StartsWith("daqifi-exporting-", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same in Export All: a file made at one session's free name mid-export is kept, that
    /// session is named as not exported, and the other session is still written.
    /// </summary>
    [Fact]
    public async Task Export_all_keeps_a_file_made_at_a_session_name_during_the_export()
    {
        var first = SeedSession("One", samples: 3);
        var second = SeedSession("Two", samples: 3);
        var secondFile = Path.Combine(_documents, "Two.csv");
        // Calls 1 and 2 look the two sessions up; call 3 is the first session's export.
        var contexts = new ActOnContext(_contexts, call: 3, () => File.WriteAllText(secondFile, "made mid-export"));
        var viewModel = new ExportDialogViewModel(contexts, new[] { first, second }) { ExportFilePath = _documents };

        await viewModel.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(contexts.Acted);
        Assert.False(viewModel.ExportSucceeded);
        Assert.Equal(
            "Exported 1 of 2 sessions. 'Two.csv' already exists, and it was not replaced. Export again to write the session under a free name.",
            viewModel.ExportResultMessage);
        Assert.Equal("made mid-export", File.ReadAllText(secondFile));
        Assert.Contains("AI0", File.ReadAllText(Path.Combine(_documents, "One.csv")), StringComparison.Ordinal);
    }

    /// <summary>Runs an action on the <c>call</c>-th database context the export asks for.</summary>
    private sealed class ActOnContext(IDbContextFactory<LoggingContext> inner, int call, Action action)
        : IDbContextFactory<LoggingContext>
    {
        private int _calls;

        public bool Acted { get; private set; }

        public LoggingContext CreateDbContext()
        {
            if (Interlocked.Increment(ref _calls) == call)
            {
                action();
                Acted = true;
            }

            return inner.CreateDbContext();
        }
    }

    private LoggingSession SeedSession(string name, int samples = 1)
    {
        var id = ++_nextSessionId;
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = id, Name = name, SessionStart = start };
        context.Sessions.Add(session);
        context.SaveChanges();

        for (var i = 0; i < samples; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSession = session,
                LoggingSessionID = session.ID,
                DeviceName = "Nyquist",
                DeviceSerialNo = "SERIAL-1",
                ChannelName = "AI0",
                Color = "#FFD32F2F",
                Type = ChannelType.Analog,
                TimestampTicks = start.AddMilliseconds(i * 10).Ticks,
                Value = i,
            });
        }

        context.SaveChanges();
        return new LoggingSession { ID = session.ID, Name = name };
    }
}
