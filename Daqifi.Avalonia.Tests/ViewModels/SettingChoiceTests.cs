using Avalonia.Media;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// A screen reader gets the choice of a list from <c>ToString()</c>, so it said "WpaPskPhrase" and
/// "Daqifi.SignalLab.LabSignal".
/// </summary>
public class SettingChoiceTests
{
    [Fact]
    public void Each_choice_of_a_setting_says_the_text_that_the_list_shows()
    {
        Assert.Equal(["Existing Network", "Self Hosted"], SettingChoice.WifiModes.Select(c => c.ToString()));
        Assert.Equal(["None (Open Network)", "WPA Pass Phrase"], SettingChoice.WifiSecurityTypes.Select(c => c.ToString()));
        Assert.Equal(["Binary (smallest files)", "JSON", "CSV"], SettingChoice.SdCardFormats.Select(c => c.ToString()));
    }

    /// <summary>A setting without a choice would leave the list empty for a device that has it.</summary>
    [Fact]
    public void Each_setting_of_core_has_a_choice()
    {
        Assert.Equal(Enum.GetValues<WifiMode>().Cast<Enum>().Order(), SettingChoice.WifiModes.Select(c => c.Value).Order());
        Assert.Equal(Enum.GetValues<WifiSecurityType>().Cast<Enum>().Order(), SettingChoice.WifiSecurityTypes.Select(c => c.Value).Order());
        Assert.Equal(Enum.GetValues<SdCardLogFormat>().Cast<Enum>().Order(), SettingChoice.SdCardFormats.Select(c => c.Value).Order());
    }

    [Fact]
    public void A_signal_says_its_name() =>
        Assert.Equal(new LabSignal(new SignalKey("SN1", "AI0"), Brushes.Red, "V").Name,
            new LabSignal(new SignalKey("SN1", "AI0"), Brushes.Red, "V").ToString());
}
