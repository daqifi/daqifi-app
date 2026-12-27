using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Creates Avalonia's UI dispatcher before the first test runs. Avalonia 12.2.1 makes a new
/// dispatcher visible to other threads before it is complete. Tests run in parallel, so without this
/// the first <c>Dispatcher.UIThread.Post</c> of one test can use the dispatcher that another test
/// is still creating, and fail with a <see cref="NullReferenceException"/>. The app is not affected:
/// it creates the dispatcher on its main thread at the start.
/// </summary>
internal static class TestDispatcher
{
    [ModuleInitializer]
    internal static void CreateBeforeTheTests() => _ = Dispatcher.UIThread;
}
