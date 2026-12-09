using System.Reflection;
using Daqifi.Avalonia.Tests.ViewModels;
using DesktopApp = Daqifi.Desktop.App;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #886: one read of <see cref="LoggingManager.Instance"/> before the app host existed made
/// every later read throw, for the rest of the process.
///
/// <para>
/// <c>Instance</c> was a <c>Lazy&lt;T&gt;</c> in its default mode, which caches an exception from
/// the factory. The factory resolves its dependency off <c>App.ServiceProvider</c>, which is null
/// until <c>App.InitializeMobile()</c> runs. In the unit suite, a WiFi heartbeat test (since removed) streamed
/// frames through the base <c>DispatchDeviceMessage</c>, which reads <c>Instance</c>, and the
/// stream code caught and reported the failure. When that ran before the first app-host test,
/// about 400 later tests failed with <c>ArgumentNullException (Parameter 'provider')</c>.
/// </para>
///
/// <para>
/// This test makes the "no host yet" state again by reflection: it clears
/// <c>App.ServiceProvider</c> and the cached instance, reads <c>Instance</c> (which must throw),
/// puts the provider back, and reads again (which must now work). It is on the app-host
/// collection, which runs with no other collection in parallel, so no other test sees the
/// short window with no provider. The <c>finally</c> puts both statics back.
/// </para>
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class LoggingManagerInstanceRetryTests
{
    [Fact]
    public void A_read_before_the_host_exists_does_not_break_the_reads_after_it()
    {
        DesktopApp.InitializeMobile();
        var providerProperty = typeof(DesktopApp).GetProperty(nameof(DesktopApp.ServiceProvider))!;
        var instanceField = typeof(LoggingManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        var provider = DesktopApp.ServiceProvider;
        Assert.NotNull(provider);
        var original = instanceField.GetValue(null);

        try
        {
            providerProperty.SetValue(null, null);
            instanceField.SetValue(null, null);

            Assert.Throws<ArgumentNullException>(() => LoggingManager.Instance);

            providerProperty.SetValue(null, provider);
            var instance = LoggingManager.Instance;

            Assert.NotNull(instance);
            Assert.Same(instance, LoggingManager.Instance);
        }
        finally
        {
            providerProperty.SetValue(null, provider);
            // Keep the instance the rest of the run already holds, if there was one.
            if (original is not null)
            {
                instanceField.SetValue(null, original);
            }
        }
    }
}
