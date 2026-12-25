using System.Windows;
using System.Windows.Input;

namespace DpiBypass.App.Infrastructure;

/// <summary>
/// Whether an element should show that the keyboard is on it.
/// </summary>
/// <remarks>
/// A click moves the keyboard too, so a style that draws its ring on
/// <c>IsKeyboardFocused</c> leaves one around everything that was last clicked. WPF's own
/// focus visuals ask how the focus got there; the styles here draw theirs in the template
/// and have to ask the same thing.
/// </remarks>
public static class KeyboardFocus
{
    private static readonly DependencyPropertyKey IsVisiblePropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsVisible", typeof(bool), typeof(KeyboardFocus), new PropertyMetadata(false));

    public static readonly DependencyProperty IsVisibleProperty = IsVisiblePropertyKey.DependencyProperty;

    static KeyboardFocus()
    {
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGot), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLost), handledEventsToo: true);
    }

    public static bool GetIsVisible(DependencyObject element) => (bool)element.GetValue(IsVisibleProperty);

    private static void OnGot(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, e.NewFocus)
            && (SystemParameters.KeyboardCues || InputManager.Current.MostRecentInputDevice is KeyboardDevice))
        {
            ((DependencyObject)sender).SetValue(IsVisiblePropertyKey, true);
        }
    }

    private static void OnLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, e.OldFocus)) ((DependencyObject)sender).ClearValue(IsVisiblePropertyKey);
    }
}
