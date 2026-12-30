using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Serialises the test classes that write to the <c>ConnectionManager</c> singleton.
///
/// <para>
/// <c>ConnectionManager.Instance</c> is process-wide and <c>DeviceBeingUpdated</c> is a plain mutable
/// field on it, which the connection dialog reads as "a firmware update is running" — the gate that
/// stops its discovery from opening COM ports and broadcasting UDP. xUnit runs distinct test classes
/// in parallel by default, so without a shared collection the two classes that drive that flag
/// interleave inside one process: one clears the flag while the other is relying on it to hold
/// discovery down, and the assertion that no finder was created instead meets a real one.
/// </para>
///
/// <para>
/// That failure is rare, never reproduces on demand, and reaches real hardware on a developer's
/// machine when it does — the worst possible shape for a CI signal, so the fix is to stop the
/// interleaving rather than to retry it. The cost: <c>DisableParallelization</c> runs these classes
/// one at a time, and only after all the classes that run in parallel. So a class that does not need
/// the singleton must not be here.
/// </para>
///
/// <para>
/// Only classes that touch <c>ConnectionManager.Instance</c> belong here. Classes that construct
/// their own <c>ConnectionManager</c> (such as <c>ConnectionManagerTeardownTests</c>) share no state
/// and must stay outside it. The one exception is a class that shares a DIFFERENT process-wide
/// static with a member: <c>MobileShellWiFiDiscoveryTests</c> is here because it and
/// <c>MobileShellDiscoveryAfterConnectTests</c> both replace <c>NetworkDiscoveryScope.Current</c>, and
/// xUnit can serialise two classes only by putting them in one collection.
/// </para>
///
/// <para>
/// The app host starts before the first class. When <c>ConnectionManager.Instance</c> releases a
/// device, it reads <c>LoggingManager.Instance</c>, which needs the host. Without this, a class
/// passed or failed by whether another class had started the host before it.
/// </para>
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConnectionManagerSingletonCollection : ICollectionFixture<ConnectionManagerSingletonCollection.AppHost>
{
    public const string Name = "ConnectionManager singleton";

    /// <summary>Starts the app host, once in a process.</summary>
    internal sealed class AppHost
    {
        public AppHost() => Daqifi.Desktop.App.InitializeMobile();
    }
}
