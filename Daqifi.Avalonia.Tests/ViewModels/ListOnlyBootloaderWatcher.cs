using System.Collections.ObjectModel;
using Daqifi.Desktop.Device.Firmware;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Just the list half of <see cref="IBootloaderWatcher"/>: bootloaders arrive and leave, and nothing
/// is ever flashed.
/// </summary>
internal sealed class ListOnlyBootloaderWatcher : IBootloaderWatcher
{
    private readonly ObservableCollection<HeldBootloader> _held = [];

    public ListOnlyBootloaderWatcher() => Bootloaders = new ReadOnlyObservableCollection<HeldBootloader>(_held);

    public ReadOnlyObservableCollection<HeldBootloader> Bootloaders { get; }

    public void Hold(string path) => _held.Add(new HeldBootloader(path, "Bootloader " + path));

    public void Drop(string path) => _held.Remove(_held.Single(b => b.DevicePath == path));

#pragma warning disable CS0067 // Part of the interface; nothing here flashes or drops a hold.
    public event EventHandler<BootloaderHoldDroppedEventArgs>? HoldDropped;
    public event EventHandler? FlashInProgressChanged;
#pragma warning restore CS0067

    public bool IsFlashInProgress => false;

    public void Start() { }

    public Task<IAsyncDisposable> PrepareFlashAsync(string devicePath) => throw new NotSupportedException();

    public Task<IAsyncDisposable> SuspendDiscoveryAsync() => throw new NotSupportedException();
}
