using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Sentry;
using Xunit;
using DesktopApp = Daqifi.Desktop.App;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The switch "Send error reports". The sender is the real one with the shipped options; a web server on this computer
/// stands in for the service and counts what arrives.
/// </summary>
[Collection(SentryHubCollection.Name)]
public sealed class ErrorReportsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("daqifi-error-reports-").FullName;
    private readonly HttpListener _service = new();
    private readonly string _dsn;
    private readonly ConcurrentQueue<string> _bodies = new();
    private int _arrived;

    public ErrorReportsTests()
    {
        var port = FreePort();
        _dsn = $"http://0123456789abcdef0123456789abcdef@127.0.0.1:{port}/1";
        _service.Prefixes.Add($"http://127.0.0.1:{port}/");
        Listen();
    }

    private void Listen()
    {
        _service.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext call;
                try { call = await _service.GetContextAsync(); }
                catch (Exception) { return; }
                using (var body = new StreamReader(
                    call.Request.Headers["Content-Encoding"] == "gzip"
                        ? new GZipStream(call.Request.InputStream, CompressionMode.Decompress)
                        : call.Request.InputStream))
                {
                    _bodies.Enqueue(await body.ReadToEndAsync());
                }
                Interlocked.Increment(ref _arrived);
                call.Response.Close();
            }
        });
    }

    public void Dispose()
    {
        // The flag is of the whole process, and the next test class expects reports.
        var on = new ErrorReports(Path.Combine(_folder, "none"), [], () => null);
        on.Start();
        _service.Close();
        Directory.Delete(_folder, recursive: true);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private string Choice => Path.Combine(_folder, "data", "ErrorReportsOff.txt");
    private string Waiting => Path.Combine(_folder, "waiting");

    /// <summary>As at one start of the app.</summary>
    private ErrorReports AppStart()
    {
        var reports = new ErrorReports(Choice, [Waiting], () => AppLogger.InitializeSentry(options =>
        {
            AppLogger.ConfigureSentryOptions(options, _dsn, "9.9.9-test");
            options.CacheDirectoryPath = Waiting;
            options.DisableAppDomainUnhandledExceptionCapture();
            options.DisableUnobservedTaskExceptionCapture();
            options.DisableAppDomainProcessExitFlush();
        }, _ => { }));
        reports.Start();
        return reports;
    }

    private IEnumerable<string> WaitingReports()
    {
        foreach (var file in Directory.GetFiles(Waiting, "*.envelope", SearchOption.AllDirectories))
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; } // sent or moved just now
            yield return text;
        }
    }

    private static void Crash() =>
        DesktopApp.OnUnhandledException(null!, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), isTerminating: true));

    private static async Task ReportAnErrorAsync()
    {
        SentrySdk.CaptureException(new InvalidOperationException("boom"));
        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Reports_are_on_until_the_user_turns_them_off()
    {
        var reports = AppStart();

        Assert.True(reports.IsOn);
        await ReportAnErrorAsync();
        await Eventually.True(() => _bodies.Any(body => body.Contains("boom")), "The report did not arrive.");
        reports.Dispose();
    }

    [Fact]
    public async Task Off_sends_nothing_more_in_this_run_and_in_the_next_one()
    {
        var reports = AppStart();
        await ReportAnErrorAsync();
        await Eventually.True(() => _bodies.Any(body => body.Contains("boom")), "The report did not arrive.");

        Assert.Null(reports.Change(on: false));
        var before = Volatile.Read(ref _arrived);
        await ReportAnErrorAsync();
        Crash();

        var next = AppStart();
        Crash(); // at the start
        await ReportAnErrorAsync();

        Assert.False(next.IsOn);
        Assert.False(SentrySdk.IsEnabled);
        Assert.Equal(before, Volatile.Read(ref _arrived));
        Assert.Empty(WaitingReports());
    }

    [Fact]
    public async Task Off_deletes_the_report_of_a_crash_that_waits_for_the_network()
    {
        _service.Stop(); // no network
        var reports = AppStart();
        await ReportAnErrorAsync();
        await Eventually.True(() => WaitingReports().Any(text => text.Contains("boom")), "No report waits.",
            () => string.Join("\n", Directory.GetFiles(Waiting, "*", SearchOption.AllDirectories)));

        Assert.Null(reports.Change(on: false));
        Assert.Empty(WaitingReports());

        Listen();
        Assert.Null(reports.Change(on: true)); // and the old one does not go out now
        Assert.True(SentrySdk.IsEnabled);
        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
        Assert.DoesNotContain(_bodies, body => body.Contains("boom"));
        Assert.DoesNotContain(WaitingReports(), text => text.Contains("boom"));
        Assert.False(File.Exists(Choice));
        reports.Dispose();
    }

    /// <summary>What the sender still does after the click, whatever it is, stops at the last door.</summary>
    [Fact]
    public async Task A_request_after_the_click_does_not_go_out()
    {
        var reports = AppStart();
        using var client = new HttpClient(new ErrorReports.Gate(new HttpClientHandler()));
        var address = new Uri(_service.Prefixes.Single());
        using (await client.GetAsync(address)) { }

        reports.Change(on: false);
        var before = Volatile.Read(ref _arrived);

        using var answer = await client.GetAsync(address);
        Assert.True(answer.IsSuccessStatusCode); // or the sender would keep the report for later
        Assert.Equal(before, Volatile.Read(ref _arrived));
    }

    /// <summary>A second copy of the app keeps running while the user turns reports off in the first one.</summary>
    [Fact]
    public async Task Off_in_another_copy_of_the_app_counts_here_at_once()
    {
        _service.Stop(); // no network
        var reports = AppStart();
        await ReportAnErrorAsync();
        await Eventually.True(() => WaitingReports().Any(text => text.Contains("boom")), "No report waits.");

        Directory.CreateDirectory(Path.GetDirectoryName(Choice)!);
        File.WriteAllText(Choice, "off"); // by the other copy
        Listen();

        Assert.False(reports.IsOn);
        SentrySdk.CaptureException(new InvalidOperationException("while it is off"));
        // The sender now takes the waiting report, and the door keeps it.
        await Eventually.True(() => !WaitingReports().Any(), "A report still waits.", () => string.Join("\n", WaitingReports()));
        Assert.Empty(_bodies);

        File.Delete(Choice); // on again, by the other copy
        Assert.True(reports.IsOn);
        SentrySdk.CaptureException(new InvalidOperationException("a new one"));
        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
        await Eventually.True(() => _bodies.Any(body => body.Contains("\"value\":\"a new one\"")), "The new report did not arrive.");
        Assert.DoesNotContain(_bodies, body => body.Contains("while it is off"));
        // The trail of a new report can name an error from before, so this looks for the report itself.
        Assert.DoesNotContain(_bodies, body => body.Contains("\"value\":\"boom\""));
        reports.Dispose();
    }

    /// <summary>The sender can take seconds to stop. The app can close in that time, or start a second time.</summary>
    [Fact]
    public async Task Off_is_saved_before_the_sender_stops()
    {
        using var sender = new SlowSender();
        var reports = new ErrorReports(Choice, [], () => sender);
        reports.Start();

        var change = Task.Run(() => reports.Change(on: false));
        Assert.True(sender.Stopping.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(ErrorReports.AreOff);
        var started = false;
        var next = new ErrorReports(Choice, [], () => { started = true; return null; });
        next.Start();
        Assert.False(next.IsOn);
        Assert.False(started);

        sender.MayStop.Set();
        Assert.Null(await change);
    }

    private sealed class SlowSender : IDisposable
    {
        public ManualResetEventSlim Stopping { get; } = new();
        public ManualResetEventSlim MayStop { get; } = new();

        public void Dispose()
        {
            Stopping.Set();
            MayStop.Wait(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_choice_that_cannot_be_saved_counts_until_the_app_closes_and_says_so()
    {
        File.WriteAllText(Path.Combine(_folder, "data"), "a file where the folder must be");
        var reports = new ErrorReports(Choice, [], () => null);
        reports.Start();
        Assert.True(reports.IsOn); // no choice can be in there

        Assert.Contains("only until you close the app", reports.Change(on: false));
        Assert.False(reports.IsOn);
        Assert.True(ErrorReports.AreOff);
    }

    /// <summary>The switch follows what really happens: a folder in the place of the file can't be deleted as a file.</summary>
    [Fact]
    public async Task The_switch_in_the_settings_goes_back_when_reports_stay_off()
    {
        Directory.CreateDirectory(Choice);
        var started = false;
        var reports = new ErrorReports(Choice, [], () => { started = true; return null; });
        reports.Start();
        var settings = new SettingsViewModel(new DaqifiSettings(Path.Combine(_folder, "settings.xml")), reports);
        Assert.False(settings.SendsErrorReports);

        settings.SendsErrorReports = true;
        await settings.ErrorReportsChange;
        await settings.ErrorReportsChange;

        Assert.False(settings.SendsErrorReports);
        Assert.False(started);
        Assert.Contains("stay off", settings.ErrorReportsProblem);
    }

    /// <summary>Two running copies: the switch in this one says what its sender does, after each change in the other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_switch_follows_the_choice_in_another_copy_of_the_app(bool onAtFirst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Choice)!);
        if (!onAtFirst) { File.WriteAllText(Choice, "off"); }
        var reports = AppStart();
        var settings = new SettingsViewModel(new DaqifiSettings(Path.Combine(_folder, "settings.xml")), reports);
        Assert.Equal(onAtFirst, settings.SendsErrorReports);
        var other = new ErrorReports(Choice, [Waiting], () => null);

        foreach (var on in new[] { !onAtFirst, onAtFirst })
        {
            Assert.Null(other.Change(on));
            var written = File.Exists(Choice) ? File.GetLastWriteTimeUtc(Choice) : default;
            settings.FollowErrorReports(); // the settings open, or the window gets the focus
            await settings.ErrorReportsChange;

            Assert.Equal(on, settings.SendsErrorReports);
            Assert.Equal(on, reports.IsOn);
            Assert.Equal(written, File.Exists(Choice) ? File.GetLastWriteTimeUtc(Choice) : default);

            var name = $"while it is {(on ? "on" : "off")}";
            SentrySdk.CaptureException(new InvalidOperationException(name));
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));
            if (on) { await Eventually.True(() => _bodies.Any(body => body.Contains(name)), "The report did not arrive."); }
            else { Assert.DoesNotContain(_bodies, body => body.Contains(name)); }
        }
        reports.Dispose();
    }

    /// <summary>A link in the folder of the waiting reports, or in its place, can lead to the user's recordings.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nothing_behind_a_link_is_deleted(bool theFolderItselfIsALink)
    {
        var recordings = Directory.CreateDirectory(Path.Combine(_folder, "recordings")).FullName;
        var recording = Path.Combine(recordings, "recording.bin");
        File.WriteAllText(recording, "samples");
        var report = Path.Combine(Waiting, "inner", "report.envelope");
        if (theFolderItselfIsALink) { Directory.CreateSymbolicLink(Waiting, recordings); }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, "a report");
            Directory.CreateSymbolicLink(Path.Combine(Waiting, "link"), recordings);
        }
        Assert.Equal(theFolderItselfIsALink, ErrorReports.IsLink(Waiting));
        var reports = new ErrorReports(Choice, [Waiting], () => null);
        reports.Start();

        Assert.Null(reports.Change(on: false));
        reports.Start(); // the next start, still off
        Assert.Null(reports.Change(on: true));

        Assert.True(File.Exists(recording));
        Assert.False(File.Exists(report));
    }

    [Fact]
    public async Task The_last_click_counts()
    {
        var reports = new ErrorReports(Choice, [Waiting], () => null);
        reports.Start();
        var settings = new SettingsViewModel(new DaqifiSettings(Path.Combine(_folder, "settings.xml")), reports);
        Assert.True(settings.SendsErrorReports);

        settings.SendsErrorReports = false;
        settings.SendsErrorReports = true;
        settings.SendsErrorReports = false;
        await settings.ErrorReportsChange;

        Assert.False(reports.IsOn);
        Assert.True(File.Exists(Choice));
        Assert.Empty(settings.ErrorReportsProblem);
    }
}
