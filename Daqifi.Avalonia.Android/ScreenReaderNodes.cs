using Android.App;
using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using AndroidX.Core.View;
using AndroidX.Core.View.Accessibility;
using Avalonia;
using Avalonia.Android;
using Avalonia.Automation;
using Avalonia.Controls;
using View = Android.Views.View;

namespace Daqifi.Avalonia.Android;

/// <summary>
/// Corrects two things that Avalonia 12.2.2 tells TalkBack about each control (AvaloniaAccessHelper).
/// </summary>
/// <remarks>
/// <para>
/// A box with a value has no name. Avalonia puts the value in the text of the node, and the name only when there is no text.
/// The description is the help text of the control, so <see cref="KeepNames"/> puts the name there. Here it then moves to the
/// place where TalkBack looks for it.
/// </para>
/// <para>
/// A button that is hidden from screen readers (AccessibilityView="Raw"), such as the dark area beside a panel, stays
/// clickable, and TalkBack stops at everything clickable.
/// </para>
/// </remarks>
internal sealed class ScreenReaderNodes(AccessibilityDelegateCompat avalonia) : AccessibilityDelegateCompat
{
    /// <summary>Gives each box its name as the help text. Call it before the views are made.</summary>
    internal static void KeepNames()
    {
        AutomationProperties.NameProperty.Changed.AddClassHandler<TextBox, string?>(static (box, _) => KeepName(box));
        AutomationProperties.NameProperty.Changed.AddClassHandler<ComboBox, string?>(static (box, _) => KeepName(box));

        static void KeepName(Control box) => AutomationProperties.SetHelpText(box, AutomationProperties.GetName(box));
    }

    /// <summary>Puts the correction between Android and the Avalonia view of <paramref name="activity"/>.</summary>
    internal static void Correct(Activity activity)
    {
        if (activity.FindViewById<ViewGroup>(global::Android.Resource.Id.Content)?.GetChildAt(0) is AvaloniaView view
            && ViewCompat.GetAccessibilityDelegate(view) is { } avalonia and not ScreenReaderNodes)
        {
            ViewCompat.SetAccessibilityDelegate(view, new ScreenReaderNodes(avalonia));
        }
    }

    private static void Correct(AccessibilityNodeInfoCompat node)
    {
        var name = node.ContentDescription;
        if (node.Editable)
        {
            // With a description, TalkBack does not read the value.
            node.HintText = name;
            node.ContentDescription = null;
        }
        else if (node.ClassName == "android.widget.Spinner" && !string.IsNullOrEmpty(name))
        {
            node.ContentDescription = string.IsNullOrEmpty(node.Text) || node.Text == name ? name : $"{name}, {node.Text}";
        }
        else if (node is { Clickable: true, ScreenReaderFocusable: false } && string.IsNullOrEmpty(node.Text) && string.IsNullOrEmpty(name))
        {
            node.Clickable = false;
            node.RemoveAction(AccessibilityNodeInfoCompat.AccessibilityActionCompat.ActionClick);
            node.ImportantForAccessibility = false;
        }
    }

    public override AccessibilityNodeProviderCompat? GetAccessibilityNodeProvider(View? host) =>
        // Avalonia gives the same one each time, and Android asks for each node.
        _nodes ??= avalonia.GetAccessibilityNodeProvider(host) is { } nodes ? new Nodes(nodes) : null;

    private Nodes? _nodes;

    public override void OnInitializeAccessibilityNodeInfo(View? host, AccessibilityNodeInfoCompat? info) =>
        avalonia.OnInitializeAccessibilityNodeInfo(host, info);

    public override void OnInitializeAccessibilityEvent(View? host, AccessibilityEvent? e) => avalonia.OnInitializeAccessibilityEvent(host, e);

    private sealed class Nodes(AccessibilityNodeProviderCompat avalonia) : AccessibilityNodeProviderCompat
    {
        public override AccessibilityNodeInfoCompat? CreateAccessibilityNodeInfo(int virtualViewId) =>
            // Below zero it is the view itself, and not a control in it.
            virtualViewId < 0 ? avalonia.CreateAccessibilityNodeInfo(virtualViewId) : Corrected(avalonia.CreateAccessibilityNodeInfo(virtualViewId));

        public override AccessibilityNodeInfoCompat? FindFocus(int focus) => Corrected(avalonia.FindFocus(focus));

        public override bool PerformAction(int virtualViewId, int action, Bundle? arguments) => avalonia.PerformAction(virtualViewId, action, arguments);

        private static AccessibilityNodeInfoCompat? Corrected(AccessibilityNodeInfoCompat? node)
        {
            if (node is not null) { Correct(node); }
            return node;
        }
    }
}
