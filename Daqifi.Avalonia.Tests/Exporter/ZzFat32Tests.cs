using Daqifi.Avalonia.Tests.Exporter.Research;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Xunit;
using Xunit.Abstractions;

namespace Daqifi.Avalonia.Tests.Exporter;

public sealed class ZzFat32Tests(ITestOutputHelper log) : IDisposable
{
    private readonly ResearchRecordings _recordings = new();
    private readonly string _stick = Environment.GetEnvironmentVariable("FAT_DIR") ?? throw new InvalidOperationException("FAT_DIR");
    public void Dispose() => _recordings.Dispose();

    [Fact]
    public async Task On_a_real_FAT32_drive()
    {
        var drive = new DriveInfo(_stick);
        log.WriteLine($"format '{drive.DriveFormat}', free {drive.AvailableFreeSpace >> 20} MB");
        var target = Path.Combine(_stick, "Big.mat");
        File.WriteAllText(target, "older");

        var tooLong = await Failure(target, 5000);
        Assert.IsType<FileTooLongForDriveException>(tooLong);
        OnlyTheOlderFile(target);

        // Fill the drive but for 200 MB, then a smaller export.
        for (var i = 0; drive.AvailableFreeSpace > 200L << 20; i++)
        {
            await using var filler = File.Create(Path.Combine(_stick, $"filler{i}"));
            Fill(filler, Math.Min(4000, (drive.AvailableFreeSpace >> 20) - 199));
        }
        log.WriteLine($"free {drive.AvailableFreeSpace >> 20} MB");
        var full = await Failure(target, 1000);
        Assert.True(DestinationFailureClassifier.IsDiskFull(full));
        foreach (var filler in Directory.GetFiles(_stick, "filler*")) { File.Delete(filler); }
        OnlyTheOlderFile(target);
    }

    private void OnlyTheOlderFile(string target)
    {
        Assert.Equal("older", File.ReadAllText(target));
        Assert.Equal(["Big.mat"], Directory.GetFiles(_stick).Select(Path.GetFileName).Where(n => !n!.StartsWith('.')));
    }

    private async Task<Exception> Failure(string target, long megabytes)
    {
        long length = 0;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new ResearchExporter(_recordings.Contexts).ExportAsync(
            (output, recording) =>
            {
                try { Fill(output, megabytes); }
                finally { length = output.Length; }
                return new MatRecordingFile(output, recording);
            }, _recordings.Seed(100), target, null, true));
        for (var e = ex; e != null; e = e.InnerException) { log.WriteLine($"{e.GetType().Name} 0x{e.HResult:X8} {e.Message}"); }
        log.WriteLine($"length seen {length}");
        return ex;
    }

    private static void Fill(Stream output, long megabytes)
    {
        var block = new byte[1 << 20];
        for (var i = 0L; i < megabytes; i++) { output.Write(block); }
    }
}
