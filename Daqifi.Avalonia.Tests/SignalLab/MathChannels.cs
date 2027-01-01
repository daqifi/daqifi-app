using Daqifi.SignalLab;

namespace Daqifi.Avalonia.Tests.SignalLab;

internal static class MathChannels
{
    /// <summary>Deletes each math channel, as the user does.</summary>
    public static void DeleteAll(this MathChannelsViewModel math)
    {
        while (math.Channels.Count > 0)
        {
            math.BeginEdit(math.Channels[0]);
            math.DeleteCommand.Execute(null);
            math.DeleteCommand.Execute(null);
        }
    }
}
