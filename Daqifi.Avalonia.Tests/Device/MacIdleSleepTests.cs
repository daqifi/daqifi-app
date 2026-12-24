using System.Diagnostics;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A stream keeps a Mac awake, as it does a Windows computer. macOS itself is asked: <c>pmset</c>
/// lists each request of each process. The device and its Core device are real
/// (<see cref="CoreDecodingHarness"/>).
/// </summary>
public sealed class MacIdleSleepTests : IDisposable
{
    private const string MacOnly = "The request goes to macOS, and pmset lists it.";

    private readonly CoreDecodingHarness _harness = CoreDecodingHarness.Create(analogPorts: 1);

    public MacIdleSleepTests() => _harness.EnableAnalog(0);

    public void Dispose() => _harness.Dispose();

    /// <summary>
    /// The device as the app makes it. Other tests of this process can stream at the same time, so
    /// this one does not look at the end of the request.
    /// </summary>
    [MacOnlyFact(MacOnly)]
    public async Task A_stream_asks_macOS_not_to_go_to_sleep_by_itself()
    {
        _harness.Device.InitializeStreaming();

        Assert.True(await IsListedAsync(KeepAwakeOwner.MacReason, expected: true), "pmset lists no request of the app.");
    }

    [MacOnlyFact(MacOnly)]
    public async Task A_lost_connection_ends_the_request()
    {
        // A name of its own, because pmset lists the requests of all tests.
        var name = "DAQiFi test " + Guid.NewGuid().ToString("N");
        using var owner = new KeepAwakeOwner(new MacIdleSleep(name).Set);
        _harness.Device.KeepAwake = owner;

        _harness.Device.InitializeStreaming();
        Assert.True(await IsListedAsync(name, expected: true), "pmset does not list the request.");

        _harness.Transport.Disconnect();
        Assert.False(await IsListedAsync(name, expected: false), "The request outlived the stream.");
    }

    /// <summary>
    /// Whether this process has a request with <paramref name="name"/>. The owner works on its own
    /// thread, so this waits up to 10 s for <paramref name="expected"/>.
    /// </summary>
    private static async Task<bool> IsListedAsync(string name, bool expected)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var listed = (await AssertionsAsync()).Split('\n').Any(line =>
                line.Contains($"pid {Environment.ProcessId}(", StringComparison.Ordinal)
                && line.Contains("PreventUserIdleSystemSleep", StringComparison.Ordinal)
                && line.Contains($"\"{name}\"", StringComparison.Ordinal));
            if (listed == expected || clock.Elapsed > TimeSpan.FromSeconds(10)) { return listed; }

            await Task.Delay(100);
        }
    }

    private static async Task<string> AssertionsAsync()
    {
        using var pmset = Process.Start(
            new ProcessStartInfo("/usr/bin/pmset", ["-g", "assertions"]) { RedirectStandardOutput = true })!;
        var text = await pmset.StandardOutput.ReadToEndAsync();
        await pmset.WaitForExitAsync();
        return text;
    }
}
