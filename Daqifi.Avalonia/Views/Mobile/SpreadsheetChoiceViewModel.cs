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
    private Action _discard = static () => { };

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

    /// <summary>Shows the choice. <paramref name="open"/> says whether an app took the file.
    /// <paramref name="discard"/> deletes the file. It runs when the user is done and no other app has the file.</summary>
    public void Show(string fileName, string note, Func<bool> open, Func<Task> save, Func<Task> share, Action discard)
    {
        (FileName, Note, Message) = (fileName, note, ReadyText);
        (_open, _save, _share, _discard) = (open, save, share, discard);
        IsOpen = true;
    }

    /// <summary>Shows the choice again, after a save that the user cancelled.</summary>
    internal void ShowAgain() => IsOpen = true;

    [RelayCommand]
    private void Open()
    {
        var isOpened = _open();
        if (isOpened) { _discard = static () => { }; } // that app can read it for as long as it likes
        Message = isOpened ? OpenedText : NoAppText;
    }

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
    public void Close()
    {
        if (!IsOpen) { return; } // a save or a share has the file
        IsOpen = false;
        Discard();
    }

    /// <summary>The user saved the file elsewhere.</summary>
    internal void Discard()
    {
        _discard();
        _discard = static () => { };
    }
}
