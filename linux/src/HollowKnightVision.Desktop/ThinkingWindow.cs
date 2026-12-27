using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class ThinkingWindow : Window
{
    private readonly FrameView image = new();
    private readonly TextBlock caption = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { Text = "Waiting for a recognized game or menu frame.", TextWrapping = TextWrapping.Wrap };
    private readonly Button think = new() { Content = "Think now", IsEnabled = false };
    private readonly CheckBox control = new() { Content = "Control modded game", IsEnabled = false };
    private readonly TextBox prompt = TextPanel("Thinking request");
    private readonly TextBox schema = TextPanel("Allowed JSON schema");
    private readonly TextBox reply = TextPanel("Model reply");
    private bool available;
    private bool busy;
    private bool hasFrame;
    private bool driving;
    private bool updatingControl;

    internal ThinkingWindow(Action request, Action<bool> follow, Action<bool> setControl)
    {
        Title = "Thinking";
        Width = 920;
        Height = 630;
        MinWidth = 480;
        MinHeight = 350;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var followEvents = new CheckBox { Content = "Follow game events" };
        var close = new Button { Content = "Close" };
        var commands = new WrapPanel { Orientation = Orientation.Horizontal };
        commands.Children.Add(think);
        commands.Children.Add(followEvents);
        commands.Children.Add(control);
        commands.Children.Add(close);
        foreach (var item in commands.Children) item.Margin = new Thickness(0, 0, 10, 4);
        var top = new StackPanel { Spacing = 6 };
        top.Children.Add(commands);
        top.Children.Add(status);
        var captured = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 6 };
        captured.Children.Add(image);
        Grid.SetRow(caption, 1);
        captured.Children.Add(caption);
        var tabs = new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "Frame", Content = captured },
                new TabItem { Header = "Request", Content = prompt },
                new TabItem { Header = "Schema", Content = schema },
                new TabItem { Header = "Reply", Content = reply }
            },
            SelectedIndex = 0,
        };
        var layout = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 10, Margin = new Thickness(16) };
        layout.Children.Add(top);
        Grid.SetRow(tabs, 1);
        layout.Children.Add(tabs);
        Content = layout;
        think.Click += (_, _) => request();
        followEvents.IsCheckedChanged += (_, _) => follow(followEvents.IsChecked == true);
        control.IsCheckedChanged += (_, _) => { if (!updatingControl) setControl(control.IsChecked == true); };
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !busy && !driving && control.IsChecked != true) return;
            if (driving || control.IsChecked == true) setControl(false);
            else request();
            args.Handled = true;
        };
        close.Click += (_, _) => Close();
        Closed += (_, _) => image.ReleaseImage();
    }

    internal void SetAvailability(bool enabled)
    {
        available = enabled;
        UpdateThinkButton();
        if (!busy && !driving && !hasFrame)
            status.Text = enabled ? "Game frame ready." : "Waiting for a recognized game or menu frame.";
    }

    internal void ShowFrame(BgraFrame frame, string evidence)
    {
        image.ShowFrame(frame);
        hasFrame = true;
        caption.Text = evidence;
        prompt.Text = schema.Text = reply.Text = "";
    }

    internal void SetStatus(string message, bool working = false)
    {
        busy = working;
        status.Text = message;
        UpdateThinkButton();
    }

    internal void SetControl(bool enabled, bool armed, bool active)
    {
        driving = active;
        updatingControl = true;
        control.IsEnabled = enabled || armed;
        control.IsChecked = armed;
        updatingControl = false;
        UpdateThinkButton();
    }

    private void UpdateThinkButton()
    {
        think.Content = driving ? "Stop action" : busy ? "Cancel" : "Think now";
        think.IsEnabled = available || busy || driving;
    }

    internal void SetRequest(string text, string allowedSchema)
    {
        prompt.Text = text;
        schema.Text = allowedSchema;
    }

    internal void SetReply(string text) => reply.Text = text;

    private static TextBox TextPanel(string name)
    {
        var panel = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        AutomationProperties.SetName(panel, name);
        return panel;
    }
}
