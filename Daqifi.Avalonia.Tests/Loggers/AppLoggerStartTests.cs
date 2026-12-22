using System.Reflection;
using Daqifi.Desktop.Common.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The logger starts at its first use, not before (#844). Without a static constructor the runtime
/// may start it earlier, and precompiled (AOT) code does: on Android that was on the UI thread,
/// before the first frame.
/// </summary>
public class AppLoggerStartTests
{
    [Fact]
    public void The_logger_does_not_start_before_its_first_use() =>
        Assert.False(typeof(AppLogger).Attributes.HasFlag(TypeAttributes.BeforeFieldInit),
            "AppLogger needs its static constructor, so that AOT code does not start NLog and Sentry early.");
}
