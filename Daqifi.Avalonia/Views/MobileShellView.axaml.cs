using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Logger;

namespace Daqifi.Avalonia.Views;

public partial class MobileShellView : UserControl
{
    /// <summary>
    /// The render timer's interval, in milliseconds: about 30 polls a second (#1016). The poll runs
    /// the stream watchdog (its 8 s deadline is elapsed time, so the rate does not change it, #601),
    /// and it re-arms the sample subscriptions after a channel re-sync. It no longer adds the plot's
    /// points: each sample goes into its series as it arrives (#799), so the poll rate loses no data.
    /// The visible plot redraws on every poll, about 30 fps, as the desktop graph does (#944). It was every
    /// second poll of 50 ms, 10 fps, from when a redraw cost ~1.7 cores on a phone (#122); the trace
    /// moved in visible steps. The redraw budget below still spaces the redraws on a slow phone.
    /// </summary>
    internal const int RenderTimerIntervalMs = 33;

    /// <summary>
    /// How many times its own cost a redraw waits before the next one: the phone's version of the
    /// desktop graph's redraw budget (#595, factor 3). A redraw that cost the UI thread C ms waits at
    /// least 2C, so the plot takes at most about half of the UI thread, and a redraw that costs up to
    /// about 16 ms is due on every tick. On a Galaxy A16 a redraw of 16 channels at 1 kHz costs 15 to
    /// 18 ms (#1016), so the desktop's factor of 3 held it to every second tick, 15 fps. The live
    /// graph is the only pane on the phone's screen, and touch input still gets the other half.
    /// </summary>
    internal const double RedrawCostFactor = 2;

    /// <summary>
    /// Whether enough time has passed since the last redraw for another one: the desktop's rule
    /// (<see cref="PlotLogger.SpacedIntervalMs"/>) with <see cref="RedrawCostFactor"/>.
    /// </summary>
    internal static bool IsRedrawDue(long nowMs, long lastRedrawMs, double lastRenderMs, bool frozen = false) =>
        nowMs - lastRedrawMs >= Math.Max(
            frozen ? FrozenRedrawIntervalMs : 0, PlotLogger.SpacedIntervalMs(lastRenderMs, RedrawCostFactor));

    /// <summary>
    /// The cost of the plot's last render, for one redraw interval only. A render that the interval has
    /// paid for, or one of an old stream, must not make the next redraw wait again (#1434).
    /// </summary>
    internal sealed class RenderCostOnce
    {
        private int _paidRender;

        /// <summary>The cost, or 0 when no render came after the last <see cref="Forget"/>.</summary>
        internal double Read(int renderCount, double lastRenderMs) => renderCount == _paidRender ? 0 : lastRenderMs;

        internal void Forget(int renderCount) => _paidRender = renderCount;
    }

    /// <summary>
    /// The redraw interval of a frozen plot (#1230): only the sample count changes, and the plot
    /// shapes it anew four times a second. A pan, a pinch or the cursor redraws the plot at once.
    /// </summary>
    internal const long FrozenRedrawIntervalMs = 250;

    /// <summary>The stream button's label where the full one does not fit: "Stop recording" gives "STOP".</summary>
    public static readonly FuncValueConverter<string?, string> FirstWordInCapitals =
        new(text => (text ?? "").Split(' ')[0].ToUpperInvariant());

    private readonly DispatcherTimer _renderTimer;
    private readonly ViewAttachmentLifetime<MobileShellViewModel> _lifetime;
    /// <summary>When the plot last redrew, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    private long _lastRedrawMs;
    private readonly RenderCostOnce _renderCost = new();
    private bool _inBackground;
    /// <summary>The opt-in cadence trace (<c>DAQIFI_RENDER_TRACE=1</c>); null, and free, otherwise.</summary>
    private readonly RenderCadenceTrace? _trace = RenderCadenceTrace.FromEnvironment();

    /// <summary>
    /// The current view model. Not a fixed field: Android can detach this view and attach it to a
    /// new activity, and each attach after a detach gets a new view model (#763).
    /// </summary>
    private MobileShellViewModel ViewModel => _lifetime.Current;

    public MobileShellView()
    {
        InitializeComponent();
        if (OperatingSystem.IsIOS())
        {
            // The decimal pad follows the active keyboard, which can use a comma even
            // when the app language is English. Translate the key before TextBox inserts
            // it so the caret and the bound address both see the period (#1096).
            ManualIpBox.AddHandler(TextInputEvent, OnAddressTextInput, RoutingStrategies.Tunnel);
        }

        // Resolved by AppVersion, which is also what the Sentry release is now built from (#126),
        // so the version a user reads off this screen and the version a crash report is tagged
        // with cannot disagree.
        //
        // InformationalVersion carries "+<full-sha>". Show a clean "vX.Y.Z" to users (matches the
        // desktop "DAQIFI VX.Y.Z" — a git SHA is dev noise, not user-facing content, #13). Debug
        // builds keep the short SHA appended to aid on-device build verification.
        var semver = AppVersion.Semantic ?? "dev";
#if DEBUG
        var sha = AppVersion.ShortBuildMetadata is { } metadata ? $" ({metadata})" : "";
#else
        var sha = "";
#endif
        VersionText.Text = $"v{semver}{sha}";

        Resources[StreamPlotFloorKey] = PlotFloorMax;
        LayoutUpdated += (_, _) => FitStreamPlotFloor();

        // Poll the device about 30 times a second while streaming — decoupled from the sample rate so
        // the UI thread isn't flooded — and redraw the strip-chart on each poll the budget allows.
        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RenderTimerIntervalMs) };
        // NOTE (#113): this timer keeps firing at its full rate while the Android activity is
        // stopped — measured on a Galaxy A16 / Android 16, ticks exactly 1.000 s apart with no gap
        // across a 45 s background window. It is NOT suspended with the activity. The stream
        // watchdog in MobileShellViewModel depends on knowing this.
        _renderTimer.Tick += (_, _) => PollAndRedraw();

        // Back on Android's main screen destroys the activity but not the process, and Avalonia
        // attaches this same view to the next activity (#763). The timer runs only while the view is
        // attached; a detach releases the device, and the next attach binds a new view model.
        _lifetime = new ViewAttachmentLifetime<MobileShellViewModel>(
            create: static () => new MobileShellViewModel(),
            bind: Bind,
            startPolling: _renderTimer.Start,
            stopPolling: _renderTimer.Stop,
            // A recording that the detach stopped says so on the next open (#1015).
            replaced: OnViewModelReplaced);
    }

    private void PollAndRedraw()
    {
        var viewModel = ViewModel;
        if (!viewModel.IsStreaming)
        {
            _renderCost.Forget(Plot.RenderCount);
            if (viewModel.ShowChannelSelectionHint) { viewModel.RefreshChannelSelectionHint(); }
            if (_recPulseStartMs != null) { PulseRecDot(recording: false); }
            return;
        }

        // Poll even on another tab or at Home. First-sample detection, channel re-sync and the
        // silence watchdog must not depend on whether someone is looking at the plot (#1106).
        var waiting = viewModel.IsWaitingForFirstSample;
        viewModel.PollActiveSamples();
        RedrawPlot(force: waiting != viewModel.IsWaitingForFirstSample);
    }

    /// <summary>Catch up immediately on a return to Live Graph, even inside the redraw budget.</summary>
    internal void RedrawPlot(bool force)
    {
        var viewModel = ViewModel;
        if (_inBackground || !IsVisible || !viewModel.IsStreaming) { return; }

        _trace?.Tick(Stopwatch.GetTimestamp(), Plot.RenderCount, Plot.LastRenderMs);
        var now = Environment.TickCount64;
        if (!force && !IsRedrawDue(now, _lastRedrawMs, _renderCost.Read(Plot.RenderCount, Plot.LastRenderMs), Plot.IsFrozen))
        {
            _trace?.Skipped();
            return;
        }
        _lastRedrawMs = now;
        _renderCost.Forget(Plot.RenderCount);
        _trace?.Requested();
        Plot.SampleCount = viewModel.TotalSamples;
        // Every sample is plotted at its device time (#799), so points are one sample apart.
        Plot.PointPeriod = viewModel.PlotPointPeriod;
        // The no-data warning (#1152) in the plot's bottom strip. In landscape the status line is
        // hidden while streaming (reviews of PR #1162). In portrait the status line says it too, in
        // amber (#1183), but it can be below the visible part of the page; the strip is where REC
        // is, so it is on screen while the user watches the plot (review of PR #1191).
        Plot.Notice = viewModel.StallWarning;
        // The whole REC row: REC with its elapsed time, and the recording result beside it while a
        // landscape stream shows one (#1144). Measuring REC alone let the warning run under the result.
        Plot.CaptionEndInset = RecRow.Bounds.Width > 0 ? RecRow.Bounds.Width + RecRow.Margin.Right + 8 : 0;
        // Many digital inputs at large text: the plot is higher then, and the page scrolls (#1313).
        Plot.MinHeight = Plot.LeastHeight;
        if (ShellScroll.Viewport.Height > 0) { Plot.WindowHeight = ShellScroll.Viewport.Height; }
        Plot.InvalidateVisual();
        // The plot's legend and axes are known after a render, which no layout pass follows.
        FitStreamPlotFloor();
        // In the same tick as the plot, so the dot changes only in frames the plot draws anyway.
        PulseRecDot(viewModel.ShowRecordingIndicator);
    }

    /// <summary>
    /// Raised, bubbling, on the next open when closing the app stopped a recording (#1015 review).
    /// The result shows on Live Graph, and the app can reopen on another tab, so
    /// <see cref="MobileMainView"/> handles the event and shows Live Graph.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> RecordingStoppedByCloseEvent =
        RoutedEvent.Register<MobileShellView, RoutedEventArgs>(
            "RecordingStoppedByClose", RoutingStrategies.Bubble);

    /// <summary>
    /// Raised, bubbling, when the user taps a saved recording result (#1194).
    /// <see cref="MobileMainView"/> handles the event and shows Logged Data, IN THIS APP.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> OpenLoggedDataRequestedEvent =
        RoutedEvent.Register<MobileShellView, RoutedEventArgs>(
            "OpenLoggedDataRequested", RoutingStrategies.Bubble);

    /// <summary>
    /// A tap on the recording result: the portrait banner's text, or the landscape pill (#1194).
    /// A saved result opens Logged Data, where the session is, and closes, because the user has
    /// done what it says. Any other result closes, as the banner's X does.
    /// </summary>
    private void OnRecordingOutcomeTapped(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.RecordingOutcomeDetails is { Length: > 0 } details && sender is Control banner)
        {
            // Room for the full text, which the strip of a stream does not have.
            var flyout = new Flyout
            {
                Placement = PlacementMode.Bottom,
                Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 },
            };
            // The pill has no X, so its notice goes away when the user has read it.
            flyout.Closed += (_, _) =>
            {
                if (banner.Classes.Contains("outcomePill") && ViewModel.RecordingOutcomeDetails == details)
                {
                    ViewModel.DismissRecordingOutcomeCommand.Execute(null);
                }
            };
            flyout.ShowAt(banner);
            return;
        }

        var saved = ViewModel.RecordingSaved;
        ViewModel.DismissRecordingOutcomeCommand.Execute(null);
        if (saved) { RaiseEvent(new RoutedEventArgs(OpenLoggedDataRequestedEvent)); }
    }

    /// <summary>The pill of the signal lab: the lab takes the place of the trace, or gives it back.</summary>
    private void OnLabTapped(object? sender, RoutedEventArgs e)
    {
        // A held trace would keep its LIVE pill beside the lab, where it does nothing.
        Plot.ResumeLive();
        (DataContext as MobileShellViewModel)?.SignalLab.ToggleOpenCommand.Execute(null);
    }

    /// <summary>The LIVE pill (#1230): the plot goes back to the moving trace.</summary>
    private void OnResumeLiveTapped(object? sender, RoutedEventArgs e) => Plot.ResumeLive();

    /// <summary>Shows on Live Graph that the end of the process cut a recording (#1181).</summary>
    internal void ShowCutRecording(string notice) => ViewModel.ShowCutRecording(notice);

    private void OnViewModelReplaced(MobileShellViewModel previous, MobileShellViewModel next)
    {
        if (!previous.RecordingStoppedByDispose) { return; }
        _ = next.ShowWhyTheRecordingStoppedAsync(previous);
        RaiseEvent(new RoutedEventArgs(RecordingStoppedByCloseEvent));
    }

    /// <summary>One fade of the REC dot, full to dim or dim to full, in milliseconds.</summary>
    private const long RecPulseFadeMs = 900;

    /// <summary>The REC dot's opacity at the dim end of a fade.</summary>
    private const double RecPulseDimOpacity = 0.2;

    /// <summary>When the REC dot started to pulse, in <see cref="Environment.TickCount64"/> ms; null when no recording runs.</summary>
    private long? _recPulseStartMs;

    /// <summary>
    /// The REC dot's opacity <paramref name="elapsedMs"/> into a recording: a linear fade from 1 to
    /// 0.2 in 0.9 s, and back. This is the look of the infinite animation it replaces (#1017).
    /// </summary>
    internal static double RecPulseOpacity(long elapsedMs)
    {
        var position = (double)(elapsedMs % (2 * RecPulseFadeMs)) / RecPulseFadeMs;
        var fade = position <= 1 ? position : 2 - position;
        return 1 - fade * (1 - RecPulseDimOpacity);
    }

    /// <summary>
    /// Pulses the REC dot while a recording runs. The render timer calls this only when the plot
    /// redraws, so the dot adds no frames of its own (#1017). The animation that did this before
    /// asked for a new frame on every display refresh, so a recording drew the whole screen at
    /// about 75 fps on a 90 Hz phone, against about 10 fps for a stream without a recording.
    /// </summary>
    private void PulseRecDot(bool recording)
    {
        if (!recording)
        {
            _recPulseStartMs = null;
            RecDot.Opacity = 1;
            return;
        }
        var now = Environment.TickCount64;
        _recPulseStartMs ??= now;
        RecDot.Opacity = RecPulseOpacity(now - _recPulseStartMs.Value);
    }

    /// <summary>The resource that the plot's floor in a portrait stream comes from.</summary>
    private const string StreamPlotFloorKey = "StreamPlotFloor";

    /// <summary>The plot's floor in a portrait stream when the screen has the height for it (#783).</summary>
    internal const double PlotFloorMax = 360;

    /// <summary>
    /// The trace height that <see cref="FitStreamPlotFloor"/> always leaves. The legend and the axes
    /// of the plot take a height that does not change with the plot's height, so the lowest floor
    /// is that height plus this.
    /// </summary>
    internal const double MinTracesHeight = 16;

    /// <summary>The trace height that a small landscape window keeps, with a scroll if it must (#1302).</summary>
    private const double SmallWindowTracesHeight = 80;

    /// <summary>
    /// Lowers the plot's floor in a portrait stream so that the bottom of the plot, where REC is,
    /// stays inside the visible part of the page (review of PR #1202).
    /// </summary>
    /// <remarks>
    /// With the rate notice and the recording result above the plot at 1.3x text, the 360 px floor
    /// put REC under the tab bar, so the user had to scroll or close the result to record again.
    /// The floor is now the height from the top of the plot to the bottom of the viewport, at most
    /// <see cref="PlotFloorMax"/>. The plot gives up only that shortfall, so the traces keep the
    /// rest. When REC fits only with less than <see cref="MinTracesHeight"/> of traces, the floor
    /// stays at <see cref="PlotFloorMax"/> and the page scrolls, as before. The lowest floor is the
    /// plot's own legend and axes (<see cref="LivePlot.ChromeHeight"/>) plus that trace height: a
    /// fixed 300 px went back to 360 px when 6 px were missing, with the system bars (review of
    /// PR #1202). The top of the plot does not depend on its height, so the next layout pass
    /// settles. The style with the stream button in the device row
    /// sets its own floor.
    /// </remarks>
    private void FitStreamPlotFloor()
    {
        var viewport = ShellScroll.Viewport.Height;
        if (viewport <= 0 || PlotArea.TranslatePoint(default, ShellColumn) is not { } top) { return; }
        // The legend and the axes, from the last render. Before any render, no floor below the most.
        // In a small window ("wide" with no button in the row) a strip of 16 px says nothing, and the
        // stop button is above the plot, so the page scrolls to a useful plot instead (#1302).
        var traces = Classes.Contains("wide") ? SmallWindowTracesHeight : MinTracesHeight;
        var least = Plot.ChromeHeight > 0 ? Plot.ChromeHeight + traces : PlotFloorMax;
        // A lower plot that still leaves REC below the page gives the traces away for nothing.
        var room = Math.Floor(viewport - top.Y);
        // With no room the page scrolls. In a small window (#1302) the plot is then as high as the
        // window, not 360 px, so that one scroll shows all of it. With analog inputs only, the legend gives
        // way for that, so REC, the traces and the names that fit are on the screen together (#1351).
        var scrolled = Plot.FitsWindow ? viewport : Math.Max(least, viewport);
        var floor = Math.Min(room >= least ? room : scrolled, PlotFloorMax);
        if (Resources.TryGetValue(StreamPlotFloorKey, out var current) && current is double now && now == floor) { return; }
        Resources[StreamPlotFloorKey] = floor;
    }

    /// <summary>
    /// Sets the "wide" class in landscape, the same test <see cref="MobileMainView"/> uses for its
    /// side rail. The styles in the view give a stream the whole screen then (#796).
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Classes.Set("wide", e.NewSize.Width > e.NewSize.Height);
        UpdateLayoutClasses(e.NewSize);
    }

    /// <summary>
    /// The body text size. The view binds it to the FontSizeBody token, so it follows the system
    /// font size, which Android changes in place with no resize (#865, #982 review).
    /// </summary>
    public static readonly StyledProperty<double> BodyFontSizeProperty =
        AvaloniaProperty.Register<MobileShellView, double>(nameof(BodyFontSize), FontScale.DesignedSizes["FontSizeBody"]);

    public double BodyFontSize
    {
        get => GetValue(BodyFontSizeProperty);
        set => SetValue(BodyFontSizeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyFontSizeProperty) { UpdateLayoutClasses(Bounds.Size); }
    }

    private void UpdateLayoutClasses(Size size)
    {
        var scale = Math.Max(1, TextScale(BodyFontSize));
        Classes.Set("rateInRow", PutsRateInDeviceRow(size, scale));
        var buttonInRow = PutsButtonInDeviceRow(size);
        Classes.Set("buttonInRow", buttonInRow);
        Classes.Set("tight", size.Width < (buttonInRow ? ButtonInDeviceRowWidth * scale : TightWidth));
        var stackDevice = size.Width < StackDeviceWidth * scale;
        Classes.Set("stackDevice", stackDevice);
        // Above the device card, the button needs 60 px of height. Under the card it needs 160.
        Classes.Set("buttonFirst", stackDevice || (!buttonInRow && size.Height < 200 * scale));
        // Reserve the space for a full IPv4 address, the port, Connect and margins
        // before the user types. Changing the text must never move a button (#1050).
        Classes.Set("stackAddress", size.Width < 400 * scale);
        // Use the actual viewport: the keyboard can make even a portrait phone short.
        var isShort = size.Height < 460 * scale;
        Classes.Set("short", isShort);
        // The first-use steps take 336 px. The IP row and a scan result of four lines need the rest,
        // so a portrait phone with its keyboard open does not get the second column (#1270).
        Classes.Set("guideBeside", isShort && size.Width >= 640);
        // With large text a portrait phone has no room for the empty plot card's badge: it pushed a
        // scan result and the status line under the fold (#1217). The card then shows only its text.
        Classes.Set("noRoomForBadge", size.Height < 600 * scale);
    }

    /// <summary>The system text scale that a body text size means: 1.0 at the designed size.</summary>
    internal static double TextScale(double bodyFontSize) => bodyFontSize / FontScale.DesignedSizes["FontSizeBody"];

    /// <summary>
    /// The least width of this view, at the designed text size, that holds the device bar (with
    /// DISCONNECT and part of the device name), the rate picker and its hint, and the stream button
    /// in one row: 40 px of padding, about 270 px of device bar, 181 px of picker, 180 px of button
    /// and the gaps (#982 review).
    /// </summary>
    internal const double RateInDeviceRowWidth = 720;

    /// <summary>
    /// Whether the rate picker goes in the device row while streaming (#982): in landscape, and
    /// only when the row is wide enough for the text size, so that it never covers DISCONNECT.
    /// </summary>
    internal static bool PutsRateInDeviceRow(Size size, double textScale) =>
        size.Width > size.Height && size.Width >= RateInDeviceRowWidth * Math.Max(1, textScale);

    /// <summary>
    /// The least width of this view, at the designed text size, that holds the device bar and the
    /// stream button in one row while streaming (#1302): 40 px of padding, about 310 px of device
    /// bar with the whole name, a gap of 10 px and 180 px of button.
    /// </summary>
    internal const double ButtonInDeviceRowWidth = 540;

    /// <summary>
    /// Whether the stream button goes beside the device bar: in landscape, and only when the row is
    /// wide enough. In Android split screen and in a pop-up window the view is often wider than it
    /// is high and only 250 to 480 dp wide; the button is then under the bar, as in portrait, so
    /// that it cannot cover Disconnect (#1302).
    /// </summary>
    /// <remarks>
    /// Not by the text size: a small phone in landscape has no height for a second row at 1.3x text,
    /// and the plot lost its traces. The "tight" styles make the row fit there.
    /// </remarks>
    internal static bool PutsButtonInDeviceRow(Size size) =>
        size.Width > size.Height && size.Width >= ButtonInDeviceRowWidth;

    /// <summary>
    /// Under this width the "tight" styles give the device name the width of the chevron and of the
    /// page margins (#1302). At any text size, so that a phone with the full screen keeps its look.
    /// </summary>
    private const double TightWidth = 340;

    /// <summary>
    /// Under this width, at the designed text size, Disconnect goes under the device name: a pop-up
    /// window that is wider than it is high also has the side rail (review of PR #1310).
    /// </summary>
    private const double StackDeviceWidth = 240;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Android may reuse this view after its old activity was deactivated (#763).
        _inBackground = false;
        _lifetime.Attached();
    }

    /// <summary>
    /// True while the Android head destroys an activity that Android makes again at once for a
    /// configuration change (#1282). The view goes to the next activity with its view model.
    /// </summary>
    public static bool KeepOnDetach { get; set; }

    /// <remarks>
    /// The activity is gone, so the stream stops and the device is released, as it did before
    /// #763. The foreground service keeps a stream alive across HOME and the app switcher, where
    /// the activity is only stopped and this view stays attached; it was never meant to hold a
    /// device for a screen that no longer exists.
    /// </remarks>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _lifetime.Detached(keep: KeepOnDetach);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Points the view at <paramref name="viewModel"/>: the bindings, and the plot's series and
    /// sample count, which the plot reads directly rather than through a binding.
    /// </summary>
    private void Bind(MobileShellViewModel viewModel)
    {
        DataContext = viewModel;
        Plot.Series = viewModel.Series;
        Plot.SampleCount = viewModel.TotalSamples;
        Plot.InvalidateVisual();
    }

    /// <summary>
    /// Enter in the address or the port box connects, as a tap on <b>Connect</b> does, and closes
    /// the keyboard (#783). On a phone it is the keyboard's Go key, where the keyboard has one.
    /// </summary>
    private void OnManualEntryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) { return; }
        e.Handled = true;
        // No text box has the focus after this, so the phone closes its keyboard.
        TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
        if (ViewModel.ManualConnectCommand.CanExecute(null)) { ViewModel.ManualConnectCommand.Execute(null); }
    }

    internal static void OnAddressTextInput(object? sender, TextInputEventArgs e)
    {
        // Only a single separator key. Never rewrite an address pasted as a whole (#1051).
        if (e.Text == ",") { e.Text = "."; }
    }

    /// <summary>
    /// The app went to the background. Called by <see cref="MobileMainView"/>, which already
    /// listens for it; ends a running discovery sweep (#591).
    /// </summary>
    internal void OnAppDeactivated()
    {
        _inBackground = true;
        ViewModel.StopScanForBackground();
    }

    internal void OnAppActivated()
    {
        _inBackground = false;
        RedrawPlot(force: true);
    }

    /// <summary>The Android Back gesture on Live Graph: closes the Device sheet if it is open (#628).</summary>
    internal bool CloseDeviceSheet() => ViewModel.CloseDeviceSheet();
}
