using Daqifi.Desktop.Models;

namespace Daqifi.Avalonia.Tests;

/// <summary>Settings for a test that must not share <c>DaqifiSettings.Instance</c> (issue #900).</summary>
internal static class TestSettings
{
    /// <summary>
    /// A <see cref="DaqifiSettings"/> on a new file of its own, in this test process's directory.
    /// Give one to a shell's <c>StreamingFrequencyMemory</c> before the test sets a rate or adopts
    /// a device. Without it the shell uses <c>DaqifiSettings.Instance</c>, one object for the whole
    /// run, so a rate one test sets is the rate a later connect in another test starts at.
    /// </summary>
    internal static DaqifiSettings Private() =>
        new(Path.Combine(TestDataDirectory.ProcessDirectory, "settings", $"DAQifiConfiguration-{Guid.NewGuid():N}.xml"));
}
