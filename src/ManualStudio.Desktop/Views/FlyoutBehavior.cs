using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// Attached helpers for <see cref="Flyout"/> menu buttons: clicking any action button inside the flyout
/// closes the flyout automatically unless the clicked button sets <see cref="KeepOpenProperty"/>.
/// </summary>
public static class FlyoutBehavior
{
    private static readonly ConditionalWeakTable<FlyoutBase, object> HookedFlyouts = new();

    public static readonly AttachedProperty<bool> AutoCloseProperty =
        AvaloniaProperty.RegisterAttached<Button, bool>("AutoClose", typeof(FlyoutBehavior));

    public static readonly AttachedProperty<bool> KeepOpenProperty =
        AvaloniaProperty.RegisterAttached<Button, bool>("KeepOpen", typeof(FlyoutBehavior));

    static FlyoutBehavior()
    {
        AutoCloseProperty.Changed.AddClassHandler<Button>((owner, e) =>
        {
            if (e.NewValue is not true) return;
            TryHook(owner);
            owner.AttachedToVisualTree += (_, _) => TryHook(owner);
        });
    }

    public static bool GetAutoClose(Button element) => element.GetValue(AutoCloseProperty);
    public static void SetAutoClose(Button element, bool value) => element.SetValue(AutoCloseProperty, value);

    public static bool GetKeepOpen(Button element) => element.GetValue(KeepOpenProperty);
    public static void SetKeepOpen(Button element, bool value) => element.SetValue(KeepOpenProperty, value);

    private static void TryHook(Button owner)
    {
        if (owner.Flyout is not Flyout flyout)
            return;
        if (!HookedFlyouts.TryAdd(flyout, new object()))
            return;

        Control? wiredContent = null;
        void OnContentButtonClick(object? sender, RoutedEventArgs e)
        {
            if (e.Source is Button clicked && GetKeepOpen(clicked))
                return;
            // Defer hide until after Button.OnClick invokes Command.Execute.
            Dispatcher.UIThread.Post(flyout.Hide, DispatcherPriority.Input);
        }

        void WireContent()
        {
            if (flyout.Content is Control content && !ReferenceEquals(wiredContent, content))
            {
                wiredContent?.RemoveHandler(Button.ClickEvent, OnContentButtonClick);
                wiredContent = content;
                content.AddHandler(Button.ClickEvent, OnContentButtonClick, RoutingStrategies.Bubble);
            }
        }

        WireContent();
        flyout.Opened += (_, _) => WireContent();
    }
}
