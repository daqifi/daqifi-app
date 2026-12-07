using System.Reflection;
using Daqifi.Avalonia.Tests;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Models;
using Xunit.Sdk;

[assembly: SharedSettingsStayAsFound]

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// A <see cref="DaqifiSettings"/> on a file of its own, for a test that sets a streaming rate
/// (issue #900).
/// </summary>
/// <remarks>
/// Both shells remember the rate the user picks in <c>StreamingFrequencyMemory</c>, which is
/// <see cref="DaqifiSettings.Instance"/> when a test does not set one. That object lives for the
/// whole test run, and a connect (<c>ConnectionManager.Instance</c>, or a phone shell that lists a
/// device) applies the rate it remembers. So a test that picks a rate on the shared object moves
/// the rate of a device in a later test. Give the shell one of these instead.
/// </remarks>
internal static class PrivateSettings
{
    /// <summary>
    /// New settings on a new file in this run's data directory. The test run deletes that
    /// directory at the start of a later run, so a test does not have to.
    /// </summary>
    internal static DaqifiSettings New() =>
        new(Path.Combine(AppDataPaths.DataDirectory, $"DAQifiConfiguration-{Guid.NewGuid():N}.xml"));
}

/// <summary>
/// Fails a test that changes what <see cref="DaqifiSettings.Instance"/> remembers: a streaming rate
/// or a recent WiFi device (issue #900). A test that sets a rate must give its shell
/// <see cref="PrivateSettings.New"/>.
/// </summary>
/// <remarks>
/// <para>
/// Applied to the whole assembly, so a new test that forgets is found at once, not when it makes a
/// different test fail some day. The guard compares with the state at the start of the run, not
/// with "empty", because a run that is given its own <c>DAQIFI_DATA_DIR</c> can start with a
/// settings file.
/// </para>
/// <para>
/// Tests run in parallel, so the change can come from a test that runs at the same time as the
/// one that fails. The message tells which value changed, which is enough to find the writer.
/// Only the first test to see the change fails: the shared object stays changed, and a failure in
/// every later test would hide the one that matters.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class SharedSettingsStayAsFoundAttribute : BeforeAfterTestAttribute
{
    private static readonly string AtStart = Describe(DaqifiSettings.Instance);
    private static int _reported;

    public override void Before(MethodInfo methodUnderTest) => _ = AtStart;

    public override void After(MethodInfo methodUnderTest)
    {
        var now = Describe(DaqifiSettings.Instance);
        if (now == AtStart || Interlocked.Exchange(ref _reported, 1) == 1) { return; }

        throw new XunitException(
            "DaqifiSettings.Instance remembers something that a test set during this run (issue #900). " +
            $"At the start: {AtStart}. Now: {now}. A test that sets SampleRate or SelectedStreamingFrequency, " +
            "or connects a WiFi device, must set StreamingFrequencyMemory = PrivateSettings.New() on its shell.");
    }

    private static string Describe(DaqifiSettings settings) =>
        $"rate {settings.RememberedStreamingFrequency(null)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, " +
        $"recent WiFi devices [{string.Join(", ", settings.RecentWifiDevices.Select(d => d.SerialNumber))}]";
}
