using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// What to do with a workbook that is ready: open it in an app, save it or share it.
/// </summary>
/// <remarks>
/// The phone does not only open the file. A Galaxy A16 comes with one app that takes workbooks, and that app shows
/// its Google Play page and no workbook. So the choice stays after Open, and the user comes back to Save and Share.
/// </remarks>
public sealed partial class SpreadsheetChoiceViewModel : ObservableObject
{
    internal const string ReadyText = "Open it in a spreadsheet app, save it on this phone, or share it.";
    internal const string OpenedText = "If the spreadsheet did not open, save it or share it.";
    internal const string NoAppText = "No app on this phone opened the spreadsheet. Save it or share it.";

    private Func<bool> _open = static () => false;
    private Func<Task> _save = static () => Task.CompletedTask;
    private Func<Task> _share = static () => Task.CompletedTask;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _fileName = string.Empty;

    /// <summary>What the user must know about the content, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    private string _note = string.Empty;

    public bool HasNote => Note.Length > 0;

    [ObservableProperty]
    private string _message = ReadyText;

    /// <summary>Shows the choice. <paramref name="open"/> says whether an app took the file.</summary>
    public void Show(string fileName, string note, Func<bool> open, Func<Task> save, Func<Task> share)
    {
        (FileName, Note, Message) = (fileName, note, ReadyText);
        (_open, _save, _share) = (open, save, share);
        IsOpen = true;
    }

    /// <summary>Shows the choice again, after a save that the user cancelled.</summary>
    internal void ShowAgain() => IsOpen = true;

    [RelayCommand]
    private void Open() => Message = _open() ? OpenedText : NoAppText;

    [RelayCommand]
    private Task Save()
    {
        IsOpen = false;
        return _save();
    }

    [RelayCommand]
    private Task Share()
    {
        IsOpen = false;
        return _share();
    }

    [RelayCommand]
    public void Close() => IsOpen = false;
}
