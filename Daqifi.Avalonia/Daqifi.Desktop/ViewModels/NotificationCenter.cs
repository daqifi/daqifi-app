using System.Collections.ObjectModel;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The notices behind the bell of the desktop app. The badge shows the count of
/// <see cref="Notices"/>, so whoever changes the list does not have to report it.
/// </summary>
/// <remarks>Use it on the UI thread: the list is bound, and Avalonia does not marshal its changes.</remarks>
internal sealed class NotificationCenter
{
    public ObservableCollection<Notifications> Notices { get; } = [];

    public void Add(Notifications notice) => Notices.Add(notice);

    /// <summary>Adds the notice, unless the same sentence for the same device is already there.</summary>
    public void AddOnce(Notifications notice)
    {
        if (!Notices.Any(n => n.Message == notice.Message && n.DeviceSerialNo == notice.DeviceSerialNo))
        {
            Notices.Add(notice);
        }
    }

    /// <summary>
    /// Removes the notices whose device is not connected. A notice with a null serial has no device
    /// (an app update, a refused command) and stays. Exactly null: an empty serial is a device's.
    /// </summary>
    public void RemoveForMissingDevices(Func<string, bool> isConnected)
    {
        foreach (var notice in Notices.ToList())
        {
            if (notice.DeviceSerialNo is { } serial && !isConnected(serial))
            {
                Notices.Remove(notice);
            }
        }
    }

    /// <summary>A place for one notice that changes, such as the progress of an import.</summary>
    public Slot NewSlot() => new(Notices);

    /// <summary>Holds at most one notice. The text of a notice cannot change, so a new one replaces it.</summary>
    /// <param name="isNewestFirst">A new notice goes to the start of the list, as on the phone.</param>
    internal sealed class Slot(ObservableCollection<Notifications> notices, bool isNewestFirst = false)
    {
        private Notifications? _shown;

        /// <summary>
        /// Shows <paramref name="notice"/> in the place of the notice before it, or at the end when
        /// that one is gone. Null removes it.
        /// </summary>
        public void Show(Notifications? notice)
        {
            var index = _shown is null ? -1 : notices.IndexOf(_shown);
            if (notice is null)
            {
                if (index >= 0) { notices.RemoveAt(index); }
            }
            else if (index >= 0)
            {
                notices[index] = notice;
            }
            else
            {
                notices.Insert(isNewestFirst ? 0 : notices.Count, notice);
            }

            _shown = notice;
        }
    }
}
