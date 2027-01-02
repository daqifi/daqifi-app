using System.IO;
using System.Net;
using System.Net.Http;

namespace Daqifi.Desktop.Common.Loggers;

/// <summary>
/// The user's choice whether the app sends error reports, and the start and the stop of what sends them.
/// </summary>
/// <remarks>
/// <para>
/// "Off" is a file of its own in the data folder, and no file is "on". The choice must be known before the first
/// report, which can be a crash of the start, and <c>DaqifiSettings</c> needs the logger when its own file is damaged.
/// </para>
/// <para>
/// Off means that nothing goes out: the sender does not start, a request that it still makes stays here, and the
/// reports that wait for the network are deleted. The log on the computer goes on. The file counts at once for every
/// running copy of the app, so each report looks at it.
/// </para>
/// </remarks>
/// <param name="choiceFile">The file that stands for "off".</param>
/// <param name="waitingReports">The folders where reports wait. They hold nothing else.</param>
/// <param name="start">Starts the sender. Null when this build has none.</param>
internal sealed class ErrorReports(string choiceFile, IReadOnlyList<string> waitingReports, Func<IDisposable?> start)
{
    private readonly Lock _lock = new();
    private IDisposable? _running;
    private bool _isStarted;

    /// <summary>The click of this copy of the app, until the file says it, or for good when it can't be saved.</summary>
    private static volatile bool _offHere;
    private static volatile string? _sharedChoice;

    /// <summary>Read by the hooks and the HTTP handler of the sender, which outlive the click for a moment.</summary>
    internal static bool AreOff => _offHere || (_sharedChoice is { } file && IsChosenOff(file));

    public bool IsOn => !_offHere && !IsChosenOff(choiceFile);

    /// <summary>At the start of the app: starts the sender, or deletes what an earlier run could not delete.</summary>
    public void Start()
    {
        lock (_lock)
        {
            _offHere = false;
            _sharedChoice = choiceFile;
            if (IsOn) { StartSender(); }
            else { TryDeleteWaiting(); }
        }
    }

    /// <summary>Changes the choice now and for the next start.</summary>
    /// <returns>What to tell the user if the choice could not be kept, or null.</returns>
    public string? Change(bool on)
    {
        lock (_lock)
        {
            if (on != IsOn) { return on ? TurnOn() : TurnOff(); }
            Follow();
            return null;
        }
    }

    /// <summary>
    /// Starts the sender when another copy of the app turned reports on and this one started while they were off.
    /// The other way round there is nothing to do: the door is shut.
    /// </summary>
    public void Follow()
    {
        lock (_lock)
        {
            if (IsOn && !_isStarted) { StartSender(); }
        }
    }

    /// <summary>At the end of the app.</summary>
    public void Dispose()
    {
        lock (_lock) { _running?.Dispose(); }
    }

    private string? TurnOn()
    {
        // Another copy of the app can have said "off" while the sender of this one runs.
        StopSender();
        try
        {
            // First, or a report of the time before would go out now.
            DeleteWaiting();
            File.Delete(choiceFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Error reports stay off, because the app could not save your choice. Check that the disk is not full, then try again.";
        }

        _offHere = false;
        StartSender();
        return null;
    }

    /// <summary>Shuts the door and saves the choice first: the sender can take seconds to stop, and the app can close.</summary>
    private string? TurnOff()
    {
        _offHere = true;
        string? problem = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(choiceFile)!);
            File.WriteAllText(choiceFile, "The user turned error reports off in the settings of DAQiFi. Without this file they are on.");
            _offHere = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = "Error reports are off only until you close the app, because it could not save your choice. Check that the disk is not full, then turn them on and off again.";
        }

        try { PlatformReports.Stop?.Invoke(); }
        catch (Exception) { /* The hooks still refuse its reports. */ }
        StopSender();
        TryDeleteWaiting();
        return problem;
    }

    private void StartSender()
    {
        _isStarted = true;
        _running = start();
    }

    private void StopSender()
    {
        _running?.Dispose();
        _running = null;
        _isStarted = false;
    }

    /// <summary>A folder that can hold the choice but can't be read counts as "off": the user may have said so.</summary>
    internal static bool IsChosenOff(string choiceFile)
    {
        try
        {
            File.GetAttributes(choiceFile);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception) { return true; }
    }

    private void TryDeleteWaiting()
    {
        try { DeleteWaiting(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Again at the next start. */ }
    }

    /// <summary>
    /// The files alone: another running copy of the app uses the same folders and would lose its next reports.
    /// Nothing behind a link, which can lead to files of the user.
    /// </summary>
    private void DeleteWaiting()
    {
        foreach (var file in waitingReports.Where(folder => Directory.Exists(folder) && !IsLink(folder))
            .SelectMany(folder => Directory.GetFiles(folder, "*", OwnFiles)))
        {
            try { File.Delete(file); }
            catch (DirectoryNotFoundException) { /* Gone with its folder. */ }
        }
    }

    private static readonly EnumerationOptions OwnFiles = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    /// <summary>A folder that is a link to another one. No report may wait there, because the app deletes nothing in it.</summary>
    internal static bool IsLink(string folder) =>
        Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);

    /// <summary>
    /// The way of every report to the network. When the user turned reports off, it takes the report and sends nothing.
    /// It answers "sent", because the sender keeps a refused report and would send it after the next "on".
    /// </summary>
    internal sealed class Gate(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            AreOff ? Task.FromResult(Taken(request)) : base.SendAsync(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            AreOff ? Taken(request) : base.Send(request, cancellationToken);

        private static HttpResponseMessage Taken(HttpRequestMessage request) =>
            new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{}") };
    }
}

/// <summary>
/// The part of the error reports that only the app of one platform can reach. Not in <see cref="AppLogger"/>, where
/// a first use starts the logger.
/// </summary>
public static class PlatformReports
{
    /// <summary>Ends the reports of the platform's own part when the user turns reports off. Set by the Android app.</summary>
    public static Action? Stop { get; set; }
}
