using System.Reflection;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Microsoft.Extensions.Logging;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A Core streaming device that a test can build without a transport and whose metadata a test can
/// set.
/// </summary>
/// <remarks>
/// <para>
/// Core 2.0 made the transport-less <c>DaqifiStreamingDevice(string)</c> constructor protected and
/// <see cref="DaqifiDevice.Metadata"/> an immutable snapshot that only the device replaces. Its
/// migration guide says a test derives and calls <c>UpdateMetadata</c>; this is that one-line
/// subclass, shared so each suite does not write its own.
/// </para>
/// <para>
/// <see cref="Metadata"/> hides the base property only to add a setter, which goes through
/// <c>UpdateMetadata</c>. Code that reads the device through its Core type sees the same snapshot.
/// </para>
/// </remarks>
internal class TestCoreDevice : DaqifiStreamingDevice, IAdcCalibrationBackup
{
    public TestCoreDevice(string name)
        : base(name)
    {
    }

    public TestCoreDevice(string name, IStreamTransport transport, ILogger? logger = null)
        : base(name, transport, logger)
    {
    }

    /// <summary>The device's metadata, settable for a test; see the class remarks.</summary>
    public new DeviceMetadata Metadata
    {
        get => base.Metadata;
        set => UpdateMetadata(_ => value);
    }

    /// <summary>
    /// A board that was never calibrated, with no question to the link: the links of the tests do not
    /// answer the many questions of the real read.
    /// </summary>
    Task<AdcCalibrationBackup> IAdcCalibrationBackup.ReadAdcCalibrationAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AdcCalibrationBackup { SerialNumber = Metadata.SerialNumber });

    Task<AdcCalibrationRestoreResult> IAdcCalibrationBackup.RestoreAdcCalibrationAsync(
        AdcCalibrationBackup backup, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This board has no calibration, so there is nothing to restore.");
}

/// <summary>
/// What Core does to a device's metadata when the device sends a status message or a capability
/// document, for tests that stand in for the device.
/// </summary>
/// <remarks>
/// Core 2.0 removed <c>DeviceMetadata.UpdateFromProtobuf</c> and <c>ApplyCapabilityDocument</c>;
/// the same work is in its internal <c>WithStatus</c> and <c>WithCapabilityDocument</c>. These call
/// them by reflection so a test applies exactly Core's rule rather than a copy of it. A lookup that
/// finds nothing throws, so a Core release that renames them fails these tests at once instead of
/// letting them pass on metadata Core never produced.
/// </remarks>
internal static class CoreMetadataTestExtensions
{
    private static readonly MethodInfo WithStatusMethod = Find("WithStatus", typeof(DaqifiOutMessage));

    private static readonly MethodInfo WithCapabilityDocumentMethod =
        Find("WithCapabilityDocument", typeof(CapabilityDocument));

    private static readonly MethodInfo UpdateMetadataMethod =
        typeof(DaqifiDevice).GetMethod(
            "UpdateMetadata",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            [typeof(Func<DeviceMetadata, DeviceMetadata>)])
        ?? throw new MissingMethodException(
            $"Daqifi.Core no longer has DaqifiDevice.UpdateMetadata; update {nameof(CoreMetadataTestExtensions)}.");

    /// <summary>
    /// Replaces <paramref name="device"/>'s metadata through Core's own <c>UpdateMetadata</c>, for a
    /// Core device the test did not build and so cannot subclass (one a wrapper creates itself).
    /// </summary>
    public static void UpdateMetadataForTest(this DaqifiDevice device, Func<DeviceMetadata, DeviceMetadata> change) =>
        UpdateMetadataMethod.Invoke(device, [change]);

    /// <summary>
    /// Records <paramref name="channel"/> as enabled or not, for a Core channel no device owns,
    /// which no Core command can reach. A test of a channel that a device enabled uses
    /// <see cref="CoreBackedBenchDevice"/> instead.
    /// </summary>
    public static void SetEnabledForTest(this Daqifi.Core.Channel.IChannel channel, bool enabled)
    {
        var setter = channel.GetType().GetProperty(nameof(Daqifi.Core.Channel.IChannel.IsEnabled))?.GetSetMethod(nonPublic: true)
            ?? throw new MissingMethodException(
                $"Daqifi.Core's {channel.GetType().Name}.IsEnabled has no setter; update {nameof(CoreMetadataTestExtensions)}.");
        setter.Invoke(channel, [enabled]);
    }

    /// <summary>This metadata after Core applies <paramref name="message"/> as a status message.</summary>
    public static DeviceMetadata WithStatusForTest(this DeviceMetadata metadata, DaqifiOutMessage message) =>
        (DeviceMetadata)WithStatusMethod.Invoke(metadata, [message])!;

    /// <summary>This metadata after Core applies <paramref name="document"/> as the device's capability document.</summary>
    public static DeviceMetadata WithCapabilityDocumentForTest(this DeviceMetadata metadata, CapabilityDocument document) =>
        (DeviceMetadata)WithCapabilityDocumentMethod.Invoke(metadata, [document])!;

    private static MethodInfo Find(string name, Type parameterType) =>
        typeof(DeviceMetadata).GetMethod(
            name, BindingFlags.Instance | BindingFlags.NonPublic, [parameterType])
        ?? throw new MissingMethodException(
            $"Daqifi.Core no longer has DeviceMetadata.{name}({parameterType.Name}); update {nameof(CoreMetadataTestExtensions)}.");
}
