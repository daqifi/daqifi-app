namespace Daqifi.Desktop.Models;

/// <summary>
/// The settings that the user gives one input of one device, as <see cref="DaqifiSettings"/>
/// remembers them (issue #999). The app gives them back when the same device connects again, also
/// after a restart.
/// </summary>
/// <param name="Name">The channel name.</param>
/// <param name="ScaleExpression">The scaling expression, or <c>null</c> when the user typed none.</param>
/// <param name="IsScalingActive">Whether scaling is on.</param>
/// <param name="Color">
/// The colour the user picked, as <c>DataSample.FormatColor</c> writes it (<c>#aarrggbb</c>), or
/// <c>null</c> for the default colour of the input. A <c>null</c> follows the default palette when
/// it changes; a colour the user picked does not.
/// </param>
/// <remarks>Downstream-only: no upstream counterpart.</remarks>
public sealed record ChannelUserSettings(
    string Name,
    string? ScaleExpression,
    bool IsScalingActive,
    string? Color);
