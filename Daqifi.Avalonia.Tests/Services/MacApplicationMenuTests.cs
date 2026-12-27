using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The macOS menu bar of the main window (#804): File, Edit, Window and Help after the
/// application menu, with the standard Command-key shortcuts. Whether macOS draws it, and whether
/// a press reaches the focused text box, is checked by hand on a Mac. These rows pin what the
/// menu contains and which view-model commands it calls.
/// </summary>
/// <remarks>
/// <para>
/// The rows read <see cref="MacApplicationMenu.MenuBarLayout"/>, not the <c>NativeMenu</c> objects.
/// Making an Avalonia object here would create the first Avalonia dispatcher on a test thread, and
/// that dispatcher becomes the UI thread for the whole run: a later view-model test that posts to
/// the UI thread then waits forever (measured: the full suite hung).
/// </para>
/// <para>
/// In <see cref="ConnectionManagerSingletonCollection"/> because one row builds a
/// <see cref="DaqifiViewModel"/>, as <c>MainWindowKeyBindingTests</c> does.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MacApplicationMenuTests : IDisposable
{
    private const KeyModifiers Cmd = KeyModifiers.Meta;

    // Before anything can touch LoggingManager.Instance (Dispose does).
    public MacApplicationMenuTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
    }

    private static MacApplicationMenu.MenuEntry?[] Menu(DaqifiViewModel? viewModel, string header) =>
        MacApplicationMenu.MenuBarLayout("DAQiFi", window: null, viewModel).Single(m => m.Header == header).Entries;

    /// <summary>Each entry of a menu as its header and gesture, with "-" for a separator.</summary>
    private static List<(string Header, KeyGesture? Gesture)> Rows(string header) =>
        Menu(null, header).Select(e => e is null ? ("-", (KeyGesture?)null) : (e.Header, e.Gesture)).ToList();

    private static (string, KeyGesture?) Row(string header, Key? key = null, KeyModifiers modifiers = Cmd) =>
        (header, key is { } k ? new KeyGesture(k, modifiers) : null);

    [Fact]
    public void MenuBar_HasFileEditWindowAndHelp_InTheMacOrder()
    {
        var layout = MacApplicationMenu.MenuBarLayout("DAQiFi", window: null, viewModel: null);

        Assert.Equal(new[] { "File", "Edit", "Window", "Help" }, layout.Select(m => m.Header));
    }

    [Fact]
    public void EditMenu_HasTheStandardItems_OnTheMacTextBoxShortcuts()
    {
        // Cmd is Meta. These are the gestures Avalonia's macOS text box matches, so the press
        // that each item raises is one that the text box handles.
        Assert.Equal(new[]
        {
            Row("Undo", Key.Z),
            Row("Redo", Key.Z, Cmd | KeyModifiers.Shift),
            Row("-"),
            Row("Cut", Key.X),
            Row("Copy", Key.C),
            Row("Paste", Key.V),
            Row("Select All", Key.A),
        }, Rows("Edit"));
    }

    [Fact]
    public void WindowMenu_HasMinimizeOnCmdM_ZoomAndBringAllToFront()
    {
        Assert.Equal(new[] { Row("Minimize", Key.M), Row("Zoom"), Row("-"), Row("Bring All to Front") },
            Rows("Window"));
    }

    [Fact]
    public void EditAndWindowItems_AllHaveAnAction()
    {
        var items = Menu(null, "Edit").Concat(Menu(null, "Window")).OfType<MacApplicationMenu.MenuEntry>();

        Assert.All(items, item => Assert.NotNull(item.Click));
    }

    [Fact]
    public void FileAndHelpItems_CallTheSameCommandsAsTheirButtons()
    {
        var viewModel = new DaqifiViewModel(new NullDialogService());

        var file = Menu(viewModel, "File");
        Assert.Equal(new[] { "Import File…", "Export All Sessions…" }, file.Select(i => i!.Header));
        Assert.Same(viewModel.LoggedData.ImportSdCardLogFileCommand, file[0]!.Command);
        Assert.Same(viewModel.LoggedData.ExportAllLoggingSessionCommand, file[1]!.Command);

        var help = Assert.Single(Menu(viewModel, "Help"));
        Assert.Equal("DAQiFi Help", help!.Header);
        Assert.Same(viewModel.OpenHelpCommand, help.Command);
    }
}
