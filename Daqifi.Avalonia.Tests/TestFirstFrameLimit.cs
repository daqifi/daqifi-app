using System.Runtime.CompilerServices;
using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Most simulated boards of the tests send no frame after a start, so each start would wait for one and then ask.
/// The tests of that wait switch it on.
/// </summary>
internal static class TestFirstFrameLimit
{
    [ModuleInitializer]
    internal static void NoWaitInTheTests() => AbstractStreamingDevice.FirstFrameLimit = null;
}
