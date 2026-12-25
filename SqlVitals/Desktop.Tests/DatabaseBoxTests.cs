using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SqlVitals.Desktop.Pages.Settings;
using SqlVitals.Desktop.Services;
using SqlVitals.Desktop.Tests.Fakes;
using SqlVitals.Desktop.ViewModels.Settings;
using SqlVitals.Engine.ChatNotifications;
using SqlVitals.Engine.History;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.Tests;

/// <summary>
/// The connection editor's Database box, the app's one combo box to type in (#320): the shared
/// template has the text box WPF looks for by name, and everything the box did still works in it.
/// To look at: %TEMP%\SqlVitalsTests\page-template-rollout\database-box-*.png.
/// </summary>
[Collection(PresentationSourceCollection.Name)]
public sealed class DatabaseBoxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SqlVitalsTests", Guid.NewGuid().ToString("N"));

    public static TheoryData<string> Themes => new() { "DarkTheme", "LightTheme" };

    // The editor of a new connection to a server with three databases, in a window.
    private void Shown(string theme, string? png, Action<ConnectionEditorViewModel, ComboBox, TextBox> test) => UiThread.Run(() =>
    {
        using var themed = MergedPagesTests.Themed(theme);
        using var monitoring = new MonitoringManager(new HistoryWriter(Path.Combine(_dir, "history.db"), (_, _) => { }), (_, _) => new FakeRepository());
        using var chat = new ChatNotificationService(new NoSender(), "DBA-PC01", _ => { });
        var context = new SettingsContext(new ConnectionSettingsService(_dir), monitoring, chat, _ => Task.CompletedTask, new FakeDialogService())
        {
            Theme         = new FakeThemeService(),
            ListDatabases = async _ =>
            {
                await Task.Delay(20);
                return ["Archive", "Sales", "master"];
            },
        };
        var model  = new ConnectionEditorViewModel(context, connectionId: null) { Server = "sql01", UserName = "app", Password = "s3cret" };
        var editor = new ConnectionEditor(model);
        var page   = new Page { Content = editor };
        page.SetResourceReference(Page.BackgroundProperty, "BgDeep");
        TemplateRolloutTests.Hosted(page, () => Task.CompletedTask, null, () =>
        {
            var box  = editor.CmbDatabase;
            var text = Assert.IsType<TextBox>(box.Template.FindName("PART_EditableTextBox", box));
            Assert.True(text.IsVisible);
            Window.GetWindow(page)!.Activate();
            test(model, box, text);
            if (png is not null)
                TemplateRolloutTests.Render(page, png);
        }, width: 1100, height: 760);
    });

    // As the keyboard types it: through the text box's own editor, where the caret is.
    private static void Type(TextBox text, string typed)
    {
        text.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, text, typed)) { RoutedEvent = TextCompositionManager.TextInputEvent });
        UiThread.Wait(Task.Delay(50));
    }

    // The box looks at a key before its text does.
    private static void Press(TextBox text, Key key)
    {
        text.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(text)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        UiThread.Wait(Task.Delay(50));
    }

    [Theory, MemberData(nameof(Themes))]
    public void ItIsTypedIn_AndTheConnectionHasWhatWasTyped(string theme) => Shown(theme, $"database-box-{theme}.png", (model, box, text) =>
    {
        // The mouse finds the text to click into, and the arrow beside it.
        Assert.Same(text, Above<TextBox>(box.InputHitTest(new Point(20, box.ActualHeight / 2))));
        Assert.NotNull(Above<ToggleButton>(box.InputHitTest(new Point(box.ActualWidth - 6, box.ActualHeight / 2))));

        // Given to the box, the keyboard is in its text.
        box.Focus();
        Assert.True(text.IsKeyboardFocused);

        Type(text, "Rep");
        Type(text, "orts");
        Assert.Equal("Reports", text.Text);
        Assert.Equal("Reports", model.Database);
        Assert.False(box.IsDropDownOpen);
        Assert.Equal(7, text.CaretIndex);
        TemplateRolloutTests.Render((FrameworkElement)Window.GetWindow(box)!.Content, $"database-box-typed-{theme}.png");

        // What the connection has shows in the box, as after Discard.
        model.Database = "Sales";
        Assert.Equal("Sales", text.Text);

        // On the box's own colour, to read and to see the caret.
        var behind = ControlPicture.Behind((FrameworkElement)Window.GetWindow(box)!.Content, [text])[text];
        Assert.Equal(((SolidColorBrush)Application.Current.Resources["BgCard"]).Color, behind);
        Assert.True(ControlPicture.Contrast(((SolidColorBrush)text.Foreground).Color, behind) >= 4.5);
        Assert.True(ControlPicture.Contrast(((SolidColorBrush)text.CaretBrush).Color, behind) >= 4.5);
    });

    [Fact]
    public void ItsArrow_ListsTheServersDatabases_AndThePickedOneIsTheConnections() => Shown("DarkTheme", null, (model, box, text) =>
    {
        box.Focus();
        Type(text, "Sal");
        TemplateRolloutTests.Click(UiThread.Find<ToggleButton>(box).Single());
        Assert.True(model.IsDatabaseListOpen);

        // The list arrives while it is open: it stays open, and what was typed stays.
        UiThread.WaitUntil(() => box.Items.Count == 3);
        UiThread.Wait(Task.Delay(100));
        Assert.True(box.IsDropDownOpen);
        Assert.Equal("Sal", text.Text);
        Assert.Equal("Sal", model.Database);
        var master = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromItem("master");
        Assert.True(master.IsVisible && master.ActualHeight > 10);

        // With the mouse.
        master.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.False(box.IsDropDownOpen);
        Assert.False(model.IsDatabaseListOpen);
        Assert.Equal(("master", "master"), (text.Text, model.Database));

        // The keyboard opens and closes it too, and the name stays.
        Press(text, Key.F4);
        Assert.True(box.IsDropDownOpen);
        Press(text, Key.F4);
        Assert.False(box.IsDropDownOpen);
        Assert.Equal(("master", "master"), (text.Text, model.Database));

        // Typed over, it is no longer the name picked.
        text.SelectAll();
        Type(text, "tempdb");
        Assert.Equal(("tempdb", "tempdb"), (text.Text, model.Database));
        Assert.Null(box.SelectedItem);
    });

    [Theory, MemberData(nameof(Themes))]
    public void Disabled_ItIsGrey_AndTakesNoTyping(string theme) => Shown(theme, null, (model, box, text) =>
    {
        model.Database = "Sales";
        box.IsEnabled = false;
        box.UpdateLayout();

        box.Focus();
        text.Focus();
        Assert.False(box.IsKeyboardFocusWithin);
        Assert.Equal(((SolidColorBrush)Application.Current.Resources["TextDisabled"]).Color, ((SolidColorBrush)text.Foreground).Color);
        Type(text, "x");
        Assert.Equal(("Sales", "Sales"), (text.Text, model.Database));

        box.IsEnabled  = true;
        box.IsReadOnly = true;
        Assert.True(text.IsReadOnly);
    });

    private static T? Above<T>(IInputElement? hit) where T : DependencyObject
    {
        var at = hit as DependencyObject;
        while (at is not null and not T)
            at = at is Visual ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at);
        return at as T;
    }

    private sealed class NoSender : IWebhookSender
    {
        public Task<WebhookResult> SendAsync(Uri url, string json, ChatService service, CancellationToken cancel = default) =>
            throw new InvalidOperationException("No chat in these tests.");

        public Task<WebhookResult> PingAsync(Uri url, CancellationToken cancel = default) =>
            throw new InvalidOperationException("No chat in these tests.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }
}
