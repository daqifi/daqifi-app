using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Models;
using Daqifi.SignalLab;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Gives each alarm of the signal lab one place in the notifications, so the bell shows it on every tab
/// and an alarm that goes on and off does not fill the list. To close it here closes it on the graph too.
/// </summary>
internal static class AlarmsInBell
{
    /// <param name="newSlot">Makes a place in the list of notices.</param>
    /// <param name="log">Writes a line to the log of the app.</param>
    /// <returns>Takes the alarms out of the bell, for a phone that gets another view model.</returns>
    public static Action Show(AlarmsViewModel alarms, Func<NotificationCenter.Slot> newSlot, Action<string> log)
    {
        var shown = new Dictionary<AlarmViewModel, (NotificationCenter.Slot Slot, string Message)>();
        alarms.Raised += OnRaised;
        alarms.Closed += OnClosed;
        alarms.Outputs.LeftOn += OnLeftOn;
        return () =>
        {
            alarms.Raised -= OnRaised;
            alarms.Closed -= OnClosed;
            alarms.Outputs.LeftOn -= OnLeftOn;
            foreach (var alarm in shown.Keys.ToList()) { OnClosed(alarm); }
        };

        void OnRaised(AlarmViewModel alarm)
        {
            var message = $"Alarm at {alarm.State.RaisedAt:T}: {alarm.Name} went {alarm.LimitInText}.";
            var isOpen = shown.TryGetValue(alarm, out var last);
            // A signal with noise can go past its limit many times in a second, and for hours. The bell then
            // changes once in a second, and the log gets one line until the user closes the notice.
            if (isOpen && last.Message == message) { return; }
            var slot = isOpen ? last.Slot : newSlot();
            shown[alarm] = (slot, message);
            // No device: the user must see it also after the device is gone.
            slot.Show(new Notifications { Message = message, Dismiss = new RelayCommand(() => alarms.DismissCommand.Execute(alarm)) });
            if (!isOpen) { log($"Alarm: {alarm.Limit}."); }
        }

        // Each one has its own place, and it stays: something can be on that nobody looks after.
        void OnLeftOn(string message)
        {
            var slot = newSlot();
            slot.Show(new Notifications { Message = message, Dismiss = new RelayCommand(() => slot.Show(null)) });
            log("The level of an output is not known: its device did not take the last one.");
        }

        void OnClosed(AlarmViewModel alarm)
        {
            if (shown.Remove(alarm, out var last)) { last.Slot.Show(null); }
        }
    }
}
