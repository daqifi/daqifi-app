using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Daqifi.Core.Device;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>What the app knows about the calibration of a board when the write starts.</summary>
internal enum CalibrationBeforeUpdate
{
    /// <summary>It could not be read, and the user chose to update anyway.</summary>
    Unknown,

    /// <summary>The board has none.</summary>
    None,

    /// <summary>It is on the board and in the file.</summary>
    Saved,

    /// <summary>It is in the file. A part of it is not on the board since an earlier update.</summary>
    SavedEarlier
}

/// <summary>What a restore found on the board.</summary>
internal enum CalibrationRestore
{
    /// <summary>The board had lost its calibration, or a part of it, and has it again.</summary>
    Restored,

    /// <summary>The board still had its calibration.</summary>
    StillThere,

    /// <summary>The board has another calibration than the saved one, and keeps it.</summary>
    KeptOther
}

/// <summary>
/// Keeps the calibration of a board through a firmware update: some boards lose it, the calibration of
/// the factory too, and cannot be calibrated again without instruments.
/// </summary>
/// <remarks>
/// The calibration is in a file from before the update until it is on the board again. So it survives an
/// update that fails or a crash of the app, and the app can offer it at the next connect. Core reads and
/// writes the values, and never writes over a calibration that the board has.
/// </remarks>
internal sealed class CalibrationKeeper(string dataDirectory, IAppLogger logger)
{
    private readonly string _directory = Path.Combine(dataDirectory, "CalibrationBackups");

    /// <summary>Whether a calibration of this board waits to be restored.</summary>
    public bool HasSaved(string? serialNumber) =>
        !string.IsNullOrWhiteSpace(serialNumber) && File.Exists(PathOf(serialNumber));

    /// <summary>
    /// Reads the calibration of the board and puts it in the file. Throws when that does not work: the
    /// caller must then not say that the board has none.
    /// </summary>
    public async Task<CalibrationBeforeUpdate> SaveAsync(IAdcCalibrationBackup board, CancellationToken cancellationToken)
    {
        var backup = await board.ReadAdcCalibrationAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(backup.SerialNumber))
        {
            return backup.HasCalibration
                ? throw new InvalidOperationException("The device has no serial number, so its calibration cannot be told from that of another.")
                : CalibrationBeforeUpdate.None;
        }

        var result = backup.HasCalibration ? CalibrationBeforeUpdate.Saved : CalibrationBeforeUpdate.None;
        if (Load(backup.SerialNumber) is { } earlier
            && ((backup.Factory == null && earlier.Factory != null) || (backup.User == null && earlier.User != null)))
        {
            result = CalibrationBeforeUpdate.SavedEarlier;

            // An earlier update took a calibration that is not on the board yet. What the board has now is newer.
            backup = backup with
            {
                Factory = backup.Factory ?? earlier.Factory,
                User = backup.User ?? earlier.User,
                SelectedBank = backup.User == null && earlier.User != null ? earlier.SelectedBank : backup.SelectedBank
            };
        }

        if (result == CalibrationBeforeUpdate.None)
        {
            return result;
        }

        Directory.CreateDirectory(_directory);
        AppDataFile.WriteAtomically(
            PathOf(backup.SerialNumber),
            temporary => File.WriteAllText(temporary, JsonSerializer.Serialize(backup, CalibrationJson.Default.AdcCalibrationBackup)));
        return result;
    }

    /// <summary>
    /// Writes what the board has lost, from the file, and then removes the file. After a failure the file is
    /// still there, and this can be called again.
    /// </summary>
    public async Task<CalibrationRestore> RestoreAsync(
        IAdcCalibrationBackup board, string serialNumber, CancellationToken cancellationToken)
    {
        var backup = Load(serialNumber)
            ?? throw new FileNotFoundException("There is no saved calibration of this device.", PathOf(serialNumber));
        var result = await board.RestoreAdcCalibrationAsync(backup, cancellationToken);
        AdcCalibrationRestoreOutcome[] outcomes = [result.Factory, result.User];
        if (outcomes.Contains(AdcCalibrationRestoreOutcome.KeptOther))
        {
            // The file has values that are nowhere else now.
            AppDataFile.MoveAside(PathOf(serialNumber), $"{PathOf(serialNumber)}.not-used-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            return CalibrationRestore.KeptOther;
        }

        Discard(serialNumber);
        return outcomes.Contains(AdcCalibrationRestoreOutcome.Restored) ? CalibrationRestore.Restored : CalibrationRestore.StillThere;
    }

    /// <summary>Removes the file: the calibration is on the board.</summary>
    public void Discard(string serialNumber)
    {
        try
        {
            File.Delete(PathOf(serialNumber));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The app offers the restore again, and that finds the calibration on the board.
            logger.Warning(ex, "The file with the saved calibration could not be removed.");
        }
    }

    private AdcCalibrationBackup? Load(string serialNumber)
    {
        var path = PathOf(serialNumber);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var backup = JsonSerializer.Deserialize(File.ReadAllText(path), CalibrationJson.Default.AdcCalibrationBackup);
            if (string.Equals(backup?.SerialNumber, serialNumber, StringComparison.Ordinal))
            {
                return backup;
            }

            // Renamed or copied. Its values must not get the serial number of this board.
            logger.Warning("The file with the saved calibration is from another device.");
            AppDataFile.MoveAside(path, $"{path}.other-device-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            return null;
        }
        catch (JsonException ex)
        {
            logger.Warning(ex, "The file with the saved calibration is damaged.");
            AppDataFile.MoveAside(path, $"{path}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            return null;
        }
    }

    private string PathOf(string serialNumber) =>
        Path.Combine(_directory, $"{string.Concat(serialNumber.Where(char.IsAsciiLetterOrDigit))}.json");
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AdcCalibrationBackup))]
internal sealed partial class CalibrationJson : JsonSerializerContext;
