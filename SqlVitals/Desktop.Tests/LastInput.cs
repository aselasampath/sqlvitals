using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// What the user last touched, which WPF draws a <c>FocusVisualStyle</c> by: after the keyboard, not
/// after the mouse. A test can't move the real mouse, so its half is told to WPF.
/// </summary>
internal static class LastInput
{
    /// <summary>Until disposed, Windows' option to show the keyboard's marks always is off, as it is by default.</summary>
    public static IDisposable OnlyAfterTheKeyboard()
    {
        var always = typeof(KeyboardNavigation).GetProperty("AlwaysShowFocusVisual", BindingFlags.Static | BindingFlags.NonPublic)!;
        var was = always.GetValue(null);
        always.SetValue(null, false);
        return new Restore(() => always.SetValue(null, was));
    }

    public static void Was(InputDevice device) =>
        typeof(InputManager).GetProperty(nameof(InputManager.MostRecentInputDevice))!.GetSetMethod(nonPublic: true)!.Invoke(InputManager.Current, [device]);

    /// <summary>A key as Windows sends it, to what has the keyboard: WPF's own Tab and arrows work.</summary>
    public static void Key(Key key, Visual on)
    {
        Was(Keyboard.PrimaryDevice);
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(on)!, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
        Settle(on);
    }

    /// <summary>The mouse pressed on an element, which takes the focus if it does so for a click.</summary>
    public static void Click(UIElement on)
    {
        Was(Mouse.PrimaryDevice);
        on.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent, Source = on });
        Settle(on);
    }

    /// <summary>The focus moved in code.</summary>
    public static bool Focus(UIElement on, InputDevice after)
    {
        Was(after);
        var moved = on.Focus();
        Settle(on);
        return moved;
    }

    /// <summary>The mouse over an element: its template's triggers see it.</summary>
    public static void Hover(UIElement on, bool over = true)
    {
        var key = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        on.SetValue(key, over);
        Settle(on);
    }

    private static void Settle(Visual on)
    {
        UiThread.Wait(Task.Delay(20));
        Window.GetWindow(on)!.UpdateLayout();
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
