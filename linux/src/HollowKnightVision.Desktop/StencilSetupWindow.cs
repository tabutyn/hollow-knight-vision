using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class StencilSetupWindow : Window
{
    internal sealed record Screen(string Identifier, string Name, string Status, string Guidance,
        SavedLabelingExample? Example, bool Complete)
    {
        public override string ToString() => $"{Name} · {Status}";
    }

    private sealed record LanguageChoice(string Identifier, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly ComboBox language = new();
    private readonly ComboBox mode = new();
    private readonly ListBox screens = new();
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SelectableTextBlock receipt = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button capture = new() { Content = "Capture reference", Classes = { "primary" } };
    private readonly Button edit = new() { Content = "Edit reference" };
    private readonly Button inspect = new() { Content = "Inspect reference" };
    private readonly Button reset = new() { Content = "Reset stencils…" };
    private bool loading;
    private bool hasFreshCapture;

    internal StencilSetupWindow(string selectedLanguage, GameRuntimeMode selectedMode,
        Action<Screen, bool> openReference)
    {
        Title = "Stencil setup";
        Width = 675;
        Height = 545;
        MinWidth = 435;
        MinHeight = 385;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var languages = StencilInitializationCoordinator.SupportedLanguages
            .Select(choice => new LanguageChoice(choice.Identifier, choice.Name)).ToArray();
        language.ItemsSource = languages;
        language.SelectedItem = languages.First(choice => choice.Identifier == selectedLanguage);
        mode.ItemsSource = Enum.GetValues<GameRuntimeMode>();
        mode.SelectedItem = selectedMode;
        AutomationProperties.SetName(language, "Stencil language");
        AutomationProperties.SetName(mode, "Game mode");
        AutomationProperties.SetName(screens, "Stencil screens");
        var settings = new WrapPanel
        {
            Children =
            {
                new StackPanel { Margin = new Thickness(0, 0, 20, 0), Spacing = 4,
                    Children = { new TextBlock { Text = "Language" }, language } },
                new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Game mode" }, mode } }
            }
        };
        var actions = new WrapPanel { Children = { capture, edit, inspect, reset } };
        foreach (var button in actions.Children) button.Margin = new Thickness(0, 0, 8, 4);
        var selected = new StackPanel { Spacing = 8, Children = { details, actions, receipt } };
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(20) };
        Grid.SetRow(summary, 1);
        Grid.SetRow(screens, 2);
        Grid.SetRow(selected, 3);
        layout.Children.Add(settings);
        layout.Children.Add(summary);
        layout.Children.Add(screens);
        layout.Children.Add(selected);
        Content = layout;

        language.SelectionChanged += (_, _) => SettingsChanged?.Invoke();
        mode.SelectionChanged += (_, _) => SettingsChanged?.Invoke();
        screens.SelectionChanged += (_, _) => PresentSelection();
        capture.Click += (_, _) => { if (screens.SelectedItem is Screen screen) openReference(screen, false); };
        edit.Click += (_, _) => { if (screens.SelectedItem is Screen screen) openReference(screen, true); };
        inspect.Click += (_, _) =>
        {
            if (screens.SelectedItem is Screen { Example: { } example }) InspectRequested?.Invoke(example);
        };
        reset.Click += (_, _) => ResetRequested?.Invoke();
        SetLoading(true);
    }

    internal string Language => ((LanguageChoice)language.SelectedItem!).Identifier;
    internal GameRuntimeMode Mode => mode.SelectedItem is GameRuntimeMode value ? value : GameRuntimeMode.Normal;
    internal event Action? SettingsChanged;
    internal event Action? ResetRequested;
    internal event Action<SavedLabelingExample>? InspectRequested;

    internal void SetReceipt(string message)
    {
        receipt.Text = message;
        receipt.IsVisible = true;
    }

    internal void SetLoading(bool value)
    {
        loading = value;
        if (value) summary.Text = "Reading stencil references…";
        PresentSelection();
    }

    internal void SetCaptureAvailable(bool available)
    {
        if (hasFreshCapture == available) return;
        hasFreshCapture = available;
        PresentSelection();
    }

    internal void SetScreens(Screen[] rows)
    {
        var identifier = (screens.SelectedItem as Screen)?.Identifier;
        screens.ItemsSource = rows;
        screens.SelectedItem = rows.FirstOrDefault(row => row.Identifier == identifier)
            ?? rows.FirstOrDefault(row => !row.Complete) ?? rows.FirstOrDefault();
        summary.Text = $"{rows.Count(row => row.Complete)} of {rows.Length} screens complete";
        SetLoading(false);
    }

    internal void SetError(string message)
    {
        screens.ItemsSource = Array.Empty<Screen>();
        summary.Text = message;
        SetLoading(false);
    }

    private void PresentSelection()
    {
        var screen = screens.SelectedItem as Screen;
        capture.IsEnabled = !loading && hasFreshCapture && screen is not null;
        edit.IsEnabled = !loading && screen?.Example is not null;
        inspect.IsEnabled = edit.IsEnabled;
        reset.IsEnabled = !loading;
        details.Text = screen?.Guidance ?? "";
    }
}
