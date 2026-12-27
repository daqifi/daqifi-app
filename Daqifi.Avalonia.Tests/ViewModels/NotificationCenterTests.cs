using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>The rules of the list behind the bell: once, per device, and one place per slot.</summary>
public sealed class NotificationCenterTests
{
    private readonly NotificationCenter _center = new();

    private static Notifications Notice(string message, string? serial = null)
        => new() { Message = message, DeviceSerialNo = serial };

    private IEnumerable<string> Messages => _center.Notices.Select(notice => notice.Message);

    [Fact]
    public void AddOnce_skips_the_same_sentence_for_the_same_device_only()
    {
        _center.AddOnce(Notice("Samples are missing.", "A"));
        _center.AddOnce(Notice("Samples are missing.", "A"));
        _center.AddOnce(Notice("Samples are missing.", "B"));
        _center.AddOnce(Notice("Samples are missing."));

        Assert.Equal(["A", "B", null], _center.Notices.Select(notice => notice.DeviceSerialNo));
    }

    [Fact]
    public void A_device_that_left_takes_its_notices_and_the_others_stay()
    {
        _center.Add(Notice("gone 1", "A"));
        _center.Add(Notice("app"));
        _center.Add(Notice("gone 2", "A"));
        _center.Add(Notice("connected", "B"));
        _center.Add(Notice("empty serial", ""));

        _center.RemoveForMissingDevices(serial => serial == "B");

        Assert.Equal(["app", "connected"], Messages);
    }

    [Fact]
    public void A_slot_replaces_its_notice_in_place()
    {
        var slot = _center.NewSlot();
        slot.Show(Notice("10%"));
        _center.Add(Notice("later"));

        slot.Show(Notice("20%"));

        Assert.Equal(["20%", "later"], Messages);
    }

    [Fact]
    public void Null_empties_the_slot_and_the_next_notice_goes_to_the_end()
    {
        var slot = _center.NewSlot();
        slot.Show(null);
        slot.Show(Notice("first"));
        _center.Add(Notice("later"));

        slot.Show(null);
        Assert.Equal(["later"], Messages);

        slot.Show(Notice("second"));
        Assert.Equal(["later", "second"], Messages);
    }

    [Fact]
    public void A_slot_whose_notice_was_pruned_adds_a_new_one_and_touches_no_other_slot()
    {
        var first = _center.NewSlot();
        var second = _center.NewSlot();
        first.Show(Notice("first", "A"));
        second.Show(Notice("second"));
        _center.RemoveForMissingDevices(_ => false);

        first.Show(Notice("first again", "A"));

        Assert.Equal(["second", "first again"], Messages);
    }
}
