using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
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
/// In <see cref="ConnectionManagerSingletonCollection"/> because one row builds a
/// <see cref="DaqifiViewModel"/>, as <c>MainWindowKeyBindingTests</c> does.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MacApplicationMenuTests : IDisposable
{
    // Before anything can touch LoggingManager.Instance (Dispose does).
    public MacApplicationMenuTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
    }

    private static NativeMenuItem TopMenu(NativeMenu bar, string header) =>
        bar.Items.OfType<NativeMenuItem>().Single(i => i.Header == header);

    private const KeyModifiers Cmd = KeyModifiers.Meta;

    /// <summary>Each item of a menu as its header and gesture, with "-" for a separator.</summary>
    private static List<(string Header, KeyGesture? Gesture)> Rows(NativeMenuItem menu) =>
        menu.Menu!.Items.Select(i => i is NativeMenuItem item ? (item.Header!, item.Gesture) : ("-", null)).ToList();

    private static (string, KeyGesture?) Row(string header, Key? key = null, KeyModifiers modifiers = Cmd) =>
        (header, key is { } k ? new KeyGesture(k, modifiers) : null);

    [Fact]
    public void MenuBar_HasFileEditWindowAndHelp_InTheMacOrder()
    {
        var bar = MacApplicationMenu.BuildMenuBar("DAQiFi", window: null, viewModel: null);

        Assert.Equal(new[] { "File", "Edit", "Window", "Help" },
            bar.Items.OfType<NativeMenuItem>().Select(i => i.Header));
    }

    [Fact]
    public void EditMenu_HasTheStandardItems_OnTheMacTextBoxShortcuts()
    {
        var bar = MacApplicationMenu.BuildMenuBar("DAQiFi", window: null, viewModel: null);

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
        }, Rows(TopMenu(bar, "Edit")));
    }

    [Fact]
    public void WindowMenu_HasMinimizeOnCmdM_ZoomAndBringAllToFront()
    {
        var bar = MacApplicationMenu.BuildMenuBar("DAQiFi", window: null, viewModel: null);

        Assert.Equal(new[] { Row("Minimize", Key.M), Row("Zoom"), Row("-"), Row("Bring All to Front") },
            Rows(TopMenu(bar, "Window")));
    }

    [Fact]
    public void FileAndHelpItems_CallTheSameCommandsAsTheirButtons()
    {
        var viewModel = new DaqifiViewModel(new NullDialogService());

        var bar = MacApplicationMenu.BuildMenuBar("DAQiFi", window: null, viewModel);

        var file = TopMenu(bar, "File").Menu!.Items.Cast<NativeMenuItem>().ToList();
        Assert.Equal(new[] { "Import SD Log…", "Export All Sessions…" }, file.Select(i => i.Header));
        Assert.Same(viewModel.ImportSdCardLogFileCommand, file[0].Command);
        Assert.Same(viewModel.ExportAllLoggingSessionCommand, file[1].Command);

        var help = Assert.Single(TopMenu(bar, "Help").Menu!.Items.Cast<NativeMenuItem>());
        Assert.Equal("DAQiFi Help", help.Header);
        Assert.Same(viewModel.OpenHelpCommand, help.Command);
    }
}
