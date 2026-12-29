using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Daqifi.Desktop.View;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Desktop.DialogService;

public class DialogService : IDialogService
{
    private readonly HashSet<Control> _views = [];

    static DialogService()
    {
        // WPF's UIPropertyMetadata change callback → Avalonia class handler.
        IsRegisteredViewProperty.Changed.AddClassHandler<Control>(IsRegisteredViewPropertyChanged);
    }


    #region IDialogService Members

    /// <summary>
    /// Registers a View.
    /// </summary>
    /// <param name="view">The registered View.</param>
    public void Register(Control view)
    {
        // Get owner window
        var owner = GetOwner(view);
        if (owner == null)
        {
            // Perform a late register when the View hasn't been loaded yet.
            // This will happen if e.g. the View is contained in a Frame.
            view.Loaded += LateRegister;
            return;
        }

        // Register for owner window closing, since we then should unregister View reference,
        // preventing memory leaks
        owner.Closed += OwnerClosed;

        _views.Add(view);
    }


    /// <summary>
    /// Unregisters a View.
    /// </summary>
    /// <param name="view">The unregistered View.</param>
    public void Unregister(Control view)
    {
        _views.Remove(view);
    }


    /// <summary>
    /// Shows a dialog.
    /// </summary>
    /// <param name="ownerViewModel">
    /// A ViewModel that represents the owner window of the dialog.
    /// </param>
    /// <param name="viewModel">The ViewModel of the new dialog.</param>
    /// <typeparam name="T">The type of the dialog to show.</typeparam>
    /// <returns>
    /// A nullable value of type bool that signifies how a window was closed by the user.
    /// </returns>
    public Task<bool?> ShowDialogAsync<T>(object ownerViewModel, object viewModel) where T : Window
    {
        return ShowDialogAsync(ownerViewModel, viewModel, typeof(T));
    }
    #endregion


    #region Attached properties

    /// <summary>
    /// Attached property describing whether a Control is acting as a View in MVVM.
    /// </summary>
    public static readonly AttachedProperty<bool> IsRegisteredViewProperty =
        AvaloniaProperty.RegisterAttached<DialogService, Control, bool>("IsRegisteredView");


    /// <summary>
    /// Gets value describing whether Control is acting as View in MVVM.
    /// </summary>
    public static bool GetIsRegisteredView(Control target)
    {
        return target.GetValue(IsRegisteredViewProperty);
    }


    /// <summary>
    /// Sets value describing whether Control is acting as View in MVVM.
    /// </summary>
    public static void SetIsRegisteredView(Control target, bool value)
    {
        target.SetValue(IsRegisteredViewProperty, value);
    }


    /// <summary>
    /// Is responsible for handling IsRegisteredViewProperty changes, i.e. whether
    /// Control is acting as View in MVVM or not.
    /// </summary>
    private static void IsRegisteredViewPropertyChanged(Control target, AvaloniaPropertyChangedEventArgs e)
    {
        // The visual designer will run this code when setting the attached property, however at
        // that point the app container has not been built, so resolving the service would throw.
        if (Design.IsDesignMode) return;

        if (e.NewValue is bool newValue)
        {
            // The ONE app container (App.Initialize builds it before the first registered view is
            // constructed) — so this and every view model resolve the same singleton, which is what
            // makes the view registered here findable by FindOwnerWindow later.
            var dialogService = App.ServiceProvider.GetRequiredService<IDialogService>();
            if (newValue)
            {
                dialogService.Register(target);
            }
            else
            {
                dialogService.Unregister(target);
            }
        }
    }

    #endregion

    /// <summary>
    /// Shows a dialog. Avalonia dialogs are async and take the owner in
    /// ShowDialog (there is no Window.Owner setter).
    /// </summary>
    /// <param name="ownerViewModel">
    /// A ViewModel that represents the owner window of the dialog.
    /// </param>
    /// <param name="viewModel">The ViewModel of the new dialog.</param>
    /// <param name="dialogType">The type of the dialog.</param>
    /// <returns>
    /// A nullable value of type bool that signifies how a window was closed by the user.
    /// </returns>
    private async Task<bool?> ShowDialogAsync(object ownerViewModel, object viewModel, Type dialogType)
    {
        // Create dialog and set properties
        var dialog = (Window)Activator.CreateInstance(dialogType)!;
        dialog.DataContext = viewModel;
        dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var owner = FindOwnerWindow(ownerViewModel);
        var opener = owner.FocusManager?.GetFocusedElement() as Control;
        var navigation = FocusReturn.MethodFor(opener);

        // Show dialog
        var result = await dialog.ShowDialog<bool?>(owner);

        // An async command disables the button that opened the dialog until the caller of this
        // method completes, and a disabled button cannot take the focus (#1277). Background
        // priority comes after that completion.
        Dispatcher.UIThread.Post(() => ReturnFocus(owner, opener, navigation), DispatcherPriority.Background);
        return result;
    }

    /// <summary>
    /// Gives the focus back to <paramref name="opener"/>, unless another control or another dialog
    /// has it. Focus itself refuses an opener that is hidden, disabled or gone.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static void ReturnFocus(Window owner, Control? opener, NavigationMethod navigation)
    {
        if (opener is null || TopLevel.GetTopLevel(opener) != owner || owner.OwnedWindows.Count > 0
            || owner.FocusManager is not { } focusManager)
        {
            return;
        }

        var focused = focusManager.GetFocusedElement();
        if (focused == opener)
        {
            // Avalonia focuses an enabled opener itself when the owner activates, but without the
            // focus rectangle. Only a new focus draws it. Not for a text box: Tab selects its text.
            if (navigation != NavigationMethod.Tab || opener is TextBox) { return; }
            focusManager.Focus(null);
        }
        else if (focused is not null && focused != owner)
        {
            return;
        }

        opener.Focus(navigation);
    }

    /// <summary>
    /// Finds window corresponding to specified ViewModel.
    /// </summary>
    private Window FindOwnerWindow(object ownerViewModel)
    {
        var view = _views.SingleOrDefault(v => ReferenceEquals(v.DataContext, ownerViewModel));
        if (view == null)
        {
            throw new ArgumentException("Viewmodel is not referenced by any registered View.");
        }

        // Get owner window
        var owner = view as Window ?? TopLevel.GetTopLevel(view) as Window;

        // Make sure owner window was found
        if (owner == null)
        {
            throw new InvalidOperationException("View is not contained within a Window.");
        }

        return owner;
    }


    /// <summary>
    /// Callback for late View register. It wasn't possible to do a instant register since the
    /// View wasn't at that point part of the logical nor visual tree.
    /// </summary>
    private void LateRegister(object? sender, RoutedEventArgs e)
    {
        var view = sender as Control;
        if (view != null)
        {
            // Unregister loaded event
            view.Loaded -= LateRegister;

            // Register the view
            Register(view);
        }
    }


    /// <summary>
    /// Handles owner window closed, View service should then unregister all Views acting
    /// within the closed window.
    /// </summary>
    private void OwnerClosed(object? sender, EventArgs e)
    {
        var owner = sender as Window;
        if (owner != null)
        {
            // Find Views acting within closed window
            IEnumerable<Control> windowViews =
                from view in _views
                where TopLevel.GetTopLevel(view) == owner
                select view;

            // Unregister Views in window
            foreach (var view in windowViews.ToArray())
            {
                Unregister(view);
            }
        }
    }


    /// <summary>
    /// Gets the owning Window of a view.
    /// </summary>
    /// <param name="view">The view.</param>
    /// <returns>The owning Window if found; otherwise null.</returns>
    private Window? GetOwner(Control view)
    {
        return view as Window ?? TopLevel.GetTopLevel(view) as Window;
    }

}
