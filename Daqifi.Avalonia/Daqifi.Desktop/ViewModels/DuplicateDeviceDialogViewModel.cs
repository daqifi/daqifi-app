using Daqifi.Desktop.Device;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Daqifi.Desktop.ViewModels;

public partial class DuplicateDeviceDialogViewModel : ObservableObject
{
    #region Private Variables
    [ObservableProperty]
    private string _deviceSerialNumber;
    
    [ObservableProperty]
    private string _existingInterface;
    
    [ObservableProperty]
    private string _newInterface;
    
    [ObservableProperty]
    private string _message;
    
    [ObservableProperty]
    private string _keepExistingText;
    
    [ObservableProperty]
    private string _switchToNewText;
    #endregion

    /// <summary>False while the board streams or records: a switch would end that.</summary>
    public bool CanSwitch { get; }

    #region Constructor
    public DuplicateDeviceDialogViewModel(IStreamingDevice existingDevice, string existingInterface, string newInterface)
    {
        DeviceSerialNumber = existingDevice.DeviceSerialNo;
        ExistingInterface = existingInterface;
        NewInterface = newInterface;
        
        CanSwitch = !ConnectionManager.IsInUse(existingDevice);

        Message = $"{DeviceLabels.For(existingDevice)} is already connected via {ExistingInterface}.\n\n" +
                 (CanSwitch
                     ? "Would you like to:"
                     : "It is streaming or recording now. To switch, press STOP first, and then connect again.");
        KeepExistingText = $"Keep {ExistingInterface} connection (recommended)";
        SwitchToNewText = $"Switch to {NewInterface} connection";
    }
    #endregion
}