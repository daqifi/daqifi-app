using System.Text.RegularExpressions;
using System.Xml.Linq;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #672: a failed flash from the bootloader dialog showed one fixed sentence, "Sorry, something
/// went wrong uploading the firmware. :(", for every failure, and logged every failure at Error (a
/// Sentry event). The device drawer's update follows two rules, and the dialog now follows both
/// through the same mapping (<see cref="FirmwareFailureClassifier.Report"/>):
/// <list type="number">
/// <item>A genuine failure shows a summary and Core's recovery guidance, which since Core 1.10.0 says
/// what the failed flash left on the board: not changed, a clean bootloader that is safe to re-flash,
/// or possibly half-flashed.</item>
/// <item>A flash that is programmed and verified, but whose device did not come back, is a success
/// with a power-cycle hint, logged at Warning (no Sentry event).</item>
/// </list>
/// The flash is a fake that throws the exception Core throws for each condition
/// (<see cref="CoreFlashFailures"/>). No test reaches a device.
/// <para>
/// The text is read from the VIEW (<see cref="ShownErrorText"/>, <see cref="ShownCompletionTexts"/>):
/// the markup says which member each line shows, and that member is then read from the view model.
/// Compiled bindings prove that a bound member exists, never that it is the member with the message.
/// Reading through the markup also lets these tests run against the dialog before the fix, where the
/// error line was a literal: there they fail on the text, not on a missing member.
/// </para>
/// </summary>
public sealed class FirmwareDialogFailureGuidanceTests : IDisposable
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/FirmwareDialog.axaml";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeFirmwareUpdateService _updates = new() { RefuseWifiFlash = true };
    private readonly RecordingAppLogger _logger = new();
    private readonly string _hexFile = Path.Combine(Path.GetTempPath(), $"daqifi-672-{Guid.NewGuid():N}.hex");

    public FirmwareDialogFailureGuidanceTests()
    {
        File.WriteAllText(_hexFile, ":00000001FF\n");
    }

    public void Dispose()
    {
        File.Delete(_hexFile);
    }

    private FirmwareDialogViewModel CreateViewModel() =>
        new(hidDeviceName: "DAQiFi Bootloader",
            firmwareDownloadService: new FakeFirmwareDownloadService { RefuseDownloads = true },
            firmwareUpdateService: _updates,
            appLogger: _logger)
        {
            FirmwareFilePath = _hexFile,
        };

    private static async Task UploadAsync(FirmwareDialogViewModel viewModel) =>
        await viewModel.UploadFirmwareCommand.ExecuteAsync(null).WaitAsync(Timeout);

    /// <summary>#1652: with a newer prerelease on GitHub, the list asks for the final release only, and UPLOAD writes it.</summary>
    [Fact]
    public async Task A_newer_prerelease_is_not_in_the_list_and_is_not_written()
    {
        var downloads = new FakeFirmwareDownloadService
        {
            LatestRelease = FakeFirmwareDownloadService.Release("3.10.0"),
            LatestFirmwarePath = _hexFile,
            NewerPreRelease = FakeFirmwareDownloadService.Release("3.11.0"),
            NewerPreReleasePath = _hexFile + ".prerelease",
        };
        // The list fills on the UI thread, which this test host does not run. So the choice is set here.
        var viewModel = new FirmwareDialogViewModel(
            hidDeviceName: "DAQiFi Bootloader",
            firmwareDownloadService: downloads,
            firmwareUpdateService: _updates,
            appLogger: _logger)
        {
            SelectedFirmware = new FirmwareOption { DeviceModel = "DAQiFi", Version = "3.10.0" },
        };

        Assert.Equal(1, downloads.LookupCount);
        Assert.False(downloads.AskedForPreReleases);

        await UploadAsync(viewModel);

        Assert.Equal(_hexFile, Assert.Single(_updates.FlashedPaths));
    }

    #region Rule 1: a genuine failure shows Core's recovery guidance
    /// <summary>
    /// The issue's main result: the user must see what the failed flash left on the board. The text
    /// is the device drawer's text for the same exception, word for word.
    /// </summary>
    [Theory]
    [MemberData(nameof(CoreFlashFailures.NotInstalled), MemberType = typeof(CoreFlashFailures))]
    public async Task A_failed_flash_shows_Core_s_recovery_guidance(Pic32FlashCondition condition)
    {
        var failure = CoreFlashFailures.For(condition);
        _updates.Pic32Failure = failure.Exception;
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        Assert.Equal(failure.ExpectedText, ShownErrorText(viewModel));
        Assert.False(viewModel.IsUploadComplete);
    }

    /// <summary>A failure that Core did not describe has no guidance to show, so the fixed sentence stays.</summary>
    [Fact]
    public async Task A_failure_Core_did_not_describe_shows_the_fixed_sentence()
    {
        _updates.Pic32Failure = new InvalidOperationException("The HID device was removed.");
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        Assert.Equal("Sorry, something went wrong uploading the firmware.  :(", ShownErrorText(viewModel));
        Assert.False(viewModel.IsUploadComplete);
    }

    /// <summary>
    /// Core refuses a damaged or cut-short .hex file before it sends anything to the device
    /// (daqifi-core#1254). The dialog says so, and no Sentry event is sent.
    /// </summary>
    [Fact]
    public async Task A_refused_firmware_file_tells_the_user_to_get_the_file_again()
    {
        _updates.Pic32Failure = new InvalidDataException("Firmware HEX file is incomplete.");
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        Assert.Equal(FirmwareFailureClassifier.FileRefusedMessage, ShownErrorText(viewModel));
        Assert.False(viewModel.IsUploadComplete);
        Assert.Empty(_logger.Errors);
    }

    /// <summary>
    /// Review of PR #1482: the next try after a refused automatic download gets a new copy. A file
    /// the user chose stays the choice.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_after_a_refused_file_downloads_again_unless_the_user_chose_the_file(bool chosen)
    {
        var newCopy = _hexFile + ".new.hex";
        File.WriteAllText(newCopy, ":00000001FF\n");
        try
        {
            var downloads = new FakeFirmwareDownloadService { LatestFirmwarePath = _hexFile, RefuseDownloads = chosen };
            var viewModel = new FirmwareDialogViewModel(
                hidDeviceName: "DAQiFi Bootloader",
                firmwareDownloadService: downloads,
                firmwareUpdateService: _updates,
                appLogger: _logger)
            {
                SelectedFirmware = new FirmwareOption { DeviceModel = "DAQiFi", Version = "3.9.1" },
                FirmwareFilePath = chosen ? _hexFile : string.Empty,
            };
            _updates.Pic32Failure = new InvalidDataException("Firmware HEX file is incomplete.");
            await UploadAsync(viewModel);

            downloads.LatestFirmwarePath = newCopy;
            _updates.Pic32Failure = null;
            await UploadAsync(viewModel);

            Assert.Equal(chosen ? [_hexFile, _hexFile] : [_hexFile, newCopy], _updates.FlashedPaths);
            Assert.Equal(chosen ? 0 : 2, downloads.LatestFirmwareDownloadCount);
            Assert.True(viewModel.IsUploadComplete);
        }
        finally
        {
            File.Delete(newCopy);
        }
    }

    /// <summary>
    /// The guidance belongs to the upload that failed. A retry starts with no error line, so the user
    /// never reads the earlier board state as the state of the run in progress.
    /// </summary>
    [Fact]
    public async Task A_new_upload_starts_without_the_previous_guidance()
    {
        _updates.Pic32Failure = CoreFlashFailures.For(Pic32FlashCondition.PossiblyHalfFlashed).Exception;
        var viewModel = CreateViewModel();
        await UploadAsync(viewModel);
        Assert.NotNull(ShownErrorText(viewModel));

        _updates.Pic32Failure = null;
        _updates.ParkUntilCancelled = true;
        var retry = viewModel.UploadFirmwareCommand.ExecuteAsync(null);
        await _updates.Started.Task.WaitAsync(Timeout);

        Assert.Null(ShownErrorText(viewModel));

        viewModel.CancelUploadFirmwareCommand.Execute(null);
        await retry.WaitAsync(Timeout);
        Assert.Null(ShownErrorText(viewModel));
    }
    #endregion

    #region Rule 2: installed but did not come back is a success with a power-cycle hint
    /// <summary>
    /// The image is programmed and CRC-verified, and only the jump back to the application failed.
    /// The firmware is on the board: the dialog says so, and asks for a power-cycle. It does not tell
    /// the user to re-flash firmware that is already installed.
    /// </summary>
    [Fact]
    public async Task Installed_but_not_back_is_a_success_with_a_power_cycle_hint()
    {
        var failure = CoreFlashFailures.For(Pic32FlashCondition.ProgrammedNotConfirmed);
        _updates.Pic32Failure = failure.Exception;
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        Assert.True(viewModel.IsUploadComplete);
        Assert.Null(ShownErrorText(viewModel));
        Assert.Equal(["Upload Complete", failure.ExpectedText], ShownCompletionTexts(viewModel));
    }

    /// <summary>
    /// The control for the hint: an ordinary success shows "Upload Complete" alone. Without it, a hint
    /// line that is always visible would pass the test above.
    /// </summary>
    [Fact]
    public async Task A_clean_success_shows_no_power_cycle_hint()
    {
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        Assert.True(viewModel.IsUploadComplete);
        Assert.Null(ShownErrorText(viewModel));
        Assert.Equal(["Upload Complete"], ShownCompletionTexts(viewModel));
    }
    #endregion

    #region A canceled upload
    /// <summary>
    /// A cancel after the CRC check comes too late: the firmware is installed. The dialog went back to
    /// its start page with no word about it, as if nothing had been written.
    /// </summary>
    [Fact]
    public async Task A_cancel_after_the_firmware_is_installed_says_that_it_is_installed()
    {
        var viewModel = CreateViewModel();
        _updates.CancelPic32FlashWith(Pic32FlashCondition.ProgrammedNotConfirmed, () => viewModel.CancelUploadFirmwareCommand.Execute(null));

        await UploadAsync(viewModel);

        Assert.True(viewModel.IsUploadComplete);
        Assert.Null(ShownErrorText(viewModel));
        Assert.Contains("The new firmware was already installed", ShownCompletionTexts(viewModel).Last(), StringComparison.Ordinal);
    }

    /// <summary>A cancel after the erase leaves the board with no firmware, which the user must know.</summary>
    [Theory]
    [InlineData(Pic32FlashCondition.CleanBootloader, "has no firmware")]
    [InlineData(Pic32FlashCondition.PossiblyHalfFlashed, "incomplete")]
    public async Task A_cancel_after_the_erase_says_what_is_on_the_device(Pic32FlashCondition condition, string expected)
    {
        var viewModel = CreateViewModel();
        _updates.CancelPic32FlashWith(condition, () => viewModel.CancelUploadFirmwareCommand.Execute(null));

        await UploadAsync(viewModel);

        Assert.False(viewModel.IsUploadComplete);
        Assert.Contains(expected, ShownErrorText(viewModel) ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(_logger.Errors);
    }

    /// <summary>
    /// A cancel before the erase leaves the board as the dialog found it, in firmware mode and still in
    /// the list, so there is nothing to tell.
    /// </summary>
    [Fact]
    public async Task A_cancel_before_the_erase_shows_nothing()
    {
        var viewModel = CreateViewModel();
        _updates.CancelPic32FlashWith(Pic32FlashCondition.NotChanged, () => viewModel.CancelUploadFirmwareCommand.Execute(null));

        await UploadAsync(viewModel);

        Assert.False(viewModel.IsUploadComplete);
        Assert.Null(ShownErrorText(viewModel));
    }

    /// <summary>A timeout of the download is an OperationCanceledException too, but no user canceled.</summary>
    [Fact]
    public async Task A_download_that_times_out_is_a_failure_and_not_a_cancel()
    {
        var downloads = new FakeFirmwareDownloadService
        {
            OnFirmwareDownload = () => throw new TaskCanceledException("The request timed out.", new TimeoutException()),
        };
        var viewModel = new FirmwareDialogViewModel(
            hidDeviceName: "DAQiFi Bootloader", firmwareDownloadService: downloads, firmwareUpdateService: _updates, appLogger: _logger)
        {
            SelectedFirmware = new FirmwareOption { DeviceModel = "DAQiFi", Version = "3.9.1" },
        };

        await UploadAsync(viewModel);

        Assert.Equal(1, downloads.LatestFirmwareDownloadCount);
        Assert.Equal("Sorry, something went wrong uploading the firmware.  :(", ShownErrorText(viewModel));
        Assert.Equal(0, _updates.Pic32FlashCount);
    }
    #endregion

    #region Both rules: the log level
    /// <summary>
    /// A genuine failure is an Error (a Sentry event) with Core's guidance beside it. An installed
    /// flash whose device did not come back is a Warning, which sends no Sentry event: the device
    /// drawer's update deliberately files none for a device that only needs a power-cycle, and the
    /// dialog filed one.
    /// </summary>
    [Theory]
    [MemberData(nameof(CoreFlashFailures.All), MemberType = typeof(CoreFlashFailures))]
    public async Task The_failure_is_logged_at_the_level_the_device_drawer_uses(Pic32FlashCondition condition)
    {
        var failure = CoreFlashFailures.For(condition);
        _updates.Pic32Failure = failure.Exception;
        var viewModel = CreateViewModel();

        await UploadAsync(viewModel);

        if (failure.ExpectedErrorLog is null)
        {
            Assert.Empty(_logger.Errors);
            Assert.Contains(
                _logger.Warnings,
                warning => warning.StartsWith("Firmware was installed and verified", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal([failure.ExpectedErrorLog], _logger.Errors);
            Assert.Same(failure.Exception, Assert.Single(_logger.ErrorExceptions));
            Assert.Contains($"Firmware recovery guidance: {failure.Exception.RecoveryGuidance}", _logger.Warnings);
        }
    }
    #endregion

    #region Reading the view
    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    /// <summary>
    /// The text of the error line while it is visible, or null while it is hidden. The line is the
    /// TextBlock whose <c>IsVisible</c> follows <c>HasErrorOccured</c>.
    /// </summary>
    private static string? ShownErrorText(FirmwareDialogViewModel viewModel)
    {
        var line = Root().Descendants().Single(element =>
            element.Name.LocalName == "TextBlock"
            && element.Attribute("IsVisible")?.Value == "{Binding HasErrorOccured}");

        return Evaluate(line.Attribute("IsVisible")!.Value, viewModel) is true
            ? (string?)Evaluate(line.Attribute("Text")?.Value, viewModel)
            : null;
    }

    /// <summary>
    /// The lines the completed panel shows: each TextBlock in the panel gated by
    /// <c>IsUploadComplete</c> whose own <c>IsVisible</c>, if it has one, is true.
    /// </summary>
    private static IReadOnlyList<string?> ShownCompletionTexts(FirmwareDialogViewModel viewModel)
    {
        var panel = Root().Elements().Single(element => element.Name.LocalName == "Grid")
            .Elements().Single(element => element.Attribute("IsVisible")?.Value == "{Binding IsUploadComplete}");

        return panel.Descendants()
            .Where(element => element.Name.LocalName == "TextBlock")
            .Where(element => element.Attribute("IsVisible") is not { } gate || Evaluate(gate.Value, viewModel) is true)
            .Select(element => (string?)Evaluate(element.Attribute("Text")?.Value, viewModel))
            .ToList();
    }

    private static readonly Regex SimpleBinding = new(@"^\{Binding (!?)(\w+)\}$");

    /// <summary>
    /// A literal attribute value as written, or the value of a <c>{Binding Member}</c> or
    /// <c>{Binding !Member}</c> on the view model. Any other markup extension throws: these tests
    /// must not guess what a converter or a longer path would show.
    /// </summary>
    private static object? Evaluate(string? attribute, FirmwareDialogViewModel viewModel)
    {
        if (attribute is null || !attribute.StartsWith('{'))
        {
            return attribute;
        }

        var match = SimpleBinding.Match(attribute);
        if (!match.Success)
        {
            throw new InvalidOperationException(
                $"{View}: '{attribute}' is not a binding these tests can read. Extend Evaluate for it.");
        }

        var property = typeof(FirmwareDialogViewModel).GetProperty(match.Groups[2].Value)
            ?? throw new InvalidOperationException(
                $"{View}: '{attribute}' names no public member of {nameof(FirmwareDialogViewModel)}.");
        var value = property.GetValue(viewModel);
        return match.Groups[1].Value == "!" ? !(bool)value! : value;
    }
    #endregion
}
