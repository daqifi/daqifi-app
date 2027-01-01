using System.Xml.Linq;
using Daqifi.Desktop.Models;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Models;

/// <summary>The settings file keeps the inputs that were on for each board, by serial number.</summary>
public sealed class DaqifiSettingsChannelSetTests
{
    private readonly string _file =
        Path.Combine(TestDataDirectory.ProcessDirectory, "settings", $"DAQifiConfiguration-{Guid.NewGuid():N}.xml");

    private DaqifiSettings Restarted() => new(_file);

    [Fact]
    public void Each_board_keeps_its_own_set_after_a_restart()
    {
        var settings = Restarted();
        settings.RememberChannelSet("SN-A", [(ChannelType.Digital, 2), (ChannelType.Analog, 1)]);
        settings.RememberChannelSet("SN-B", [(ChannelType.Analog, 0)]);

        Assert.Equal(new HashSet<(ChannelType, int)> { (ChannelType.Analog, 1), (ChannelType.Digital, 2) }, Restarted().RememberedChannelSet("sn-a")!.ToHashSet());
        Assert.Equal([(ChannelType.Analog, 0)], Restarted().RememberedChannelSet("SN-B")!);
        Assert.Null(Restarted().RememberedChannelSet("SN-C"));
    }

    [Fact]
    public void An_empty_set_removes_the_entry_and_keeps_the_other_settings()
    {
        var settings = Restarted();
        settings.RememberStreamingFrequency("SN-A", 250);
        settings.RememberChannelSet("SN-A", [(ChannelType.Analog, 1)]);
        settings.RememberChannelSet("SN-A", []);

        Assert.Null(Restarted().RememberedChannelSet("SN-A"));
        Assert.Equal(250, Restarted().RememberedStreamingFrequency("SN-A"));
        Assert.Null(XElement.Load(_file).Element("ActiveChannels"));
    }

    /// <summary>Another copy of the app saved a set of another board after this copy read the file.</summary>
    [Fact]
    public void A_save_keeps_the_set_that_another_copy_wrote()
    {
        var copyA = Restarted();
        var copyB = Restarted();
        copyA.RememberChannelSet("SN-A", [(ChannelType.Analog, 1)]);
        copyB.RememberChannelSet("SN-B", [(ChannelType.Analog, 2)]);

        Assert.NotNull(Restarted().RememberedChannelSet("SN-A"));
        Assert.NotNull(Restarted().RememberedChannelSet("SN-B"));
    }

    /// <summary>Two copies of the app used the same board. The set of the last use counts, also when this copy knew it already.</summary>
    [Fact]
    public void The_last_set_of_a_board_wins_over_the_one_of_another_copy()
    {
        var copyA = Restarted();
        var copyB = Restarted();
        copyA.RememberChannelSet("SN-A", [(ChannelType.Analog, 1)]);
        copyB.RememberChannelSet("SN-A", [(ChannelType.Analog, 2)]);
        copyA.RememberChannelSet("SN-A", [(ChannelType.Analog, 1)]);

        Assert.Equal([(ChannelType.Analog, 1)], Restarted().RememberedChannelSet("SN-A")!);
    }

    [Fact]
    public void A_clear_removes_the_set_that_another_copy_wrote()
    {
        var copyA = Restarted();
        Restarted().RememberChannelSet("SN-A", [(ChannelType.Analog, 2)]);

        copyA.RememberChannelSet("SN-A", []);

        Assert.Null(Restarted().RememberedChannelSet("SN-A"));
    }

    [Fact]
    public void A_damaged_entry_is_skipped()
    {
        Restarted().RememberChannelSet("SN-A", [(ChannelType.Analog, 1)]);
        var xml = XElement.Load(_file);
        var board = xml.Element("ActiveChannels")!.Element("Device")!;
        board.Add(new XElement("Channel", new XAttribute("type", "Nonsense"), new XAttribute("index", "1")));
        board.Add(new XElement("Channel", new XAttribute("type", "Analog"), new XAttribute("index", "-1")));
        xml.Element("ActiveChannels")!.Add(new XElement("Device", new XElement("Channel")));
        xml.Save(_file);

        Assert.Equal([(ChannelType.Analog, 1)], Restarted().RememberedChannelSet("SN-A")!);
    }
}
