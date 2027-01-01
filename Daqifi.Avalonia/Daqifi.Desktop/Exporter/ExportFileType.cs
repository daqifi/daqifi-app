using System.IO;
using Avalonia.Platform.Storage;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Exporter;

/// <summary>A type of file that a recording can be exported as.</summary>
public sealed class ExportFileType
{
    public static ExportFileType Workbook { get; } = new("Excel workbook", "xlsx");

    public static ExportFileType Csv { get; } = new("CSV file", ExportFileNamer.CsvExtension, "txt", "tsv");

    public static ExportFileType Hdf5 { get; } = new("HDF5 file", "h5", "hdf5")
    {
        UsedIn = "for Python and other analysis programs",
        Contents = "Each channel under its own name, and the seconds since the start under “time”. With two or more devices, each device is a group.",
        Create = static (output, recording) => new Hdf5RecordingFile(output, recording),
    };

    public static ExportFileType Matlab { get; } = new("MATLAB file", "mat")
    {
        UsedIn = "for MATLAB and GNU Octave",
        Contents = "Each channel as a variable with its name, and the seconds since the start in “time”. With two or more devices, the device is in front of each name.",
        Create = static (output, recording) => new MatRecordingFile(output, recording),
    };

    public static ExportFileType Parquet { get; } = new("Parquet file", "parquet")
    {
        UsedIn = "for pandas, R, DuckDB and Spark",
        Contents = "One table with a row for each sample time: the date and time in UTC, the seconds since the start, and a column for each channel.",
        Create = static (output, recording) => new ParquetRecordingFile(output, recording),
    };

    public static ExportFileType Tdms { get; } = new("TDMS file", "tdms")
    {
        UsedIn = "for LabVIEW and DIAdem",
        Contents = "Each device as a group with its channels, and the seconds since the start in the channel “time”.",
        Create = static (output, recording) => new TdmsRecordingFile(output, recording),
    };

    public static ExportFileType Page { get; } = new("Web page", "html", "htm") { UsedIn = "to send to somebody" };

    /// <summary>All of them, in the order in which the user sees them.</summary>
    public static IReadOnlyList<ExportFileType> All { get; } = [Workbook, Csv, Hdf5, Matlab, Parquet, Tdms, Page];

    private ExportFileType(string name, string extension, params string[] otherExtensions)
    {
        Name = name;
        Extension = extension;
        Extensions = [extension, .. otherExtensions];
    }

    public string Name { get; }

    /// <summary>The extension that a file gets, without the dot.</summary>
    public string Extension { get; }

    /// <summary>What to use the file for, in the list. Null when the name says it.</summary>
    public string? UsedIn { get; private init; }

    /// <summary>Where a program finds what in a data file. Null for the other types.</summary>
    public string? Contents { get; private init; }

    /// <summary>Starts a data file for analysis programs (<see cref="ResearchExporter"/>). Null for the other types.</summary>
    internal Func<Stream, ResearchRecording, IResearchFile>? Create { get; private init; }

    /// <summary>The extensions that a typed name keeps, <see cref="Extension"/> first.</summary>
    internal IReadOnlyList<string> Extensions { get; }

    /// <summary>The line of the list, which a screen reader reads too.</summary>
    public override string ToString() => $"{Name} (.{Extension})" + (UsedIn is null ? "" : $", {UsedIn}");

    internal FilePickerFileType PickerType() => new FilePickerFileType(Name) { Patterns = ["*." + Extension] }.IgnoringCase();
}
