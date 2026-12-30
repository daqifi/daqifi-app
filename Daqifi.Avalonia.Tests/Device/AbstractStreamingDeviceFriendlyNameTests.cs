using Daqifi.Core.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The commands that a new device name puts on the wire, and the names that are refused before anything
/// is sent. An invalid name is refused the same way whether or not a device listens.
/// </summary>
public sealed class AbstractStreamingDeviceFriendlyNameTests : IDisposable
{
    /// <summary>Longest name firmware's 32-byte NUL-terminated NVM buffer accepts.</summary>
    private const int MaxNameLength = 31;

    private readonly CoreBackedBenchDevice _device = new(analogInputs: 1, answersErrorQueue: true);

    public void Dispose() => _device.Dispose();

    /// <summary>What was sent for a name. Core can ask for the errors of the board around these.</summary>
    private IEnumerable<string> NameCommands => _device.Sent
        .Select(command => command.Trim())
        .Where(command => command.StartsWith("SYSTem:DEVice:NAME", StringComparison.Ordinal));

    [Fact]
    public async Task Setting_a_name_sends_it_saves_it_and_shows_it()
    {
        await _device.SetFriendlyNameAsync("Bench Nq1");

        Assert.Equal(["SYSTem:DEVice:NAME \"Bench Nq1\"", "SYSTem:DEVice:NAME:SAVE"], NameCommands);
        Assert.Equal("Bench Nq1", _device.FriendlyName);
    }

    [Fact]
    public async Task A_name_of_the_maximum_length_is_accepted()
    {
        var name = new string('a', MaxNameLength);

        await _device.SetFriendlyNameAsync(name);

        Assert.Equal($"SYSTem:DEVice:NAME \"{name}\"", NameCommands.First());
    }

    [Theory]
    [InlineData("")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // one character past the firmware buffer
    [InlineData("say \"hi\"")]   // would close the SCPI string literal early
    [InlineData("back\\slash")]  // would escape inside it
    [InlineData("tab\there")]    // below 0x20
    [InlineData("café")]    // above 0x7E
    public async Task A_name_firmware_would_reject_is_refused_before_it_reaches_the_wire(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _device.SetFriendlyNameAsync(name));
        Assert.Empty(NameCommands);

        // Also when no device listens.
        _device.Core.Disconnect();
        await Assert.ThrowsAsync<ArgumentException>(() => _device.SetFriendlyNameAsync(name));
    }

    [Fact]
    public async Task A_null_name_is_an_argument_null_exception()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _device.SetFriendlyNameAsync(null!));
        Assert.Empty(NameCommands);
    }

    /// <summary>The app showed a name that the device had refused, until the next connect.</summary>
    [Fact]
    public async Task A_name_that_the_device_refuses_is_not_saved_and_not_shown()
    {
        _device.RefusesNames = true;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => _device.SetFriendlyNameAsync("Bench Nq1"));

        Assert.Equal(["SYSTem:DEVice:NAME \"Bench Nq1\""], NameCommands);
        Assert.Equal(string.Empty, _device.FriendlyName);
    }

    /// <summary>The name was lost without a word, and the drawer said that it was saved.</summary>
    [Fact]
    public async Task A_disconnected_device_keeps_its_name_and_says_so()
    {
        _device.Core.Disconnect();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => _device.SetFriendlyNameAsync("Bench Nq1"));

        Assert.Empty(NameCommands);
        Assert.Equal(string.Empty, _device.FriendlyName);
    }
}
