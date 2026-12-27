using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class GameTextWindow : Window
{
    private sealed record LanguageOption(string Code)
    {
        public override string ToString() => CultureInfo.GetCultureInfo(Code).DisplayName;
    }

    private sealed record ReviewModel(LocalThinkingModel Model)
    {
        public override string ToString() => Model.Title;
    }

    private static readonly LanguageOption[] Languages = MenuStencilLiveCaptureStore.SupportedLanguages
        .Order(StringComparer.Ordinal).Select(code => new LanguageOption(code)).ToArray();
    private static readonly ReviewModel[] ReviewModels = LocalThinkingModel.All.Select(model => new ReviewModel(model)).ToArray();
    private readonly CheckBox enabled = new() { Content = "Read game text" };
    private readonly ComboBox language = new() { ItemsSource = Languages };
    private readonly ComboBox notebook = new()
    {
        ItemsSource = new[] { "Temporary notebook", "Save slot 1", "Save slot 2", "Save slot 3", "Save slot 4" },
        SelectedIndex = 0
    };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly FrameView image = new();
    private readonly TextBox visibleLines = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
    private readonly TextBox log = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
    private readonly TextBlock count = new();
    private readonly CheckBox review = new() { Content = "Proofread and update notes" };
    private readonly ComboBox model = new() { ItemsSource = ReviewModels };
    private readonly CheckBox compatibility = new() { Content = "Use compatibility service" };
    private readonly Button load = new() { Content = "Load model" };
    private readonly TextBlock reviewStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox goal = new() { Watermark = "Playthrough goal" };
    private readonly TextBox quests = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
    private readonly TabItem questTab = new() { Header = "Quest notes" };
    private readonly TabControl tabs;
    private bool presenting;
    private GameTextScan? previousScan;
    private GameTextLogEntry[]? previousEntries;
    private GameTextReader? displayedReader;
    private SaveProfileAtlas? displayedProfile;
    private string? displayedGoal;

    internal GameTextWindow(Action<bool> setEnabled, Action<string> selectLanguage, Action<int> selectNotebook,
        Action<GameTextReviewOptions> setReview, Action<string> setGoal, Action toggleLoad)
    {
        Title = "Game text";
        Width = 940;
        Height = 640;
        MinWidth = 500;
        MinHeight = 350;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(notebook, "Playthrough notebook");
        AutomationProperties.SetName(language, "Game text language");
        AutomationProperties.SetName(visibleLines, "Recognized lines on screen");
        AutomationProperties.SetName(log, "Notebook transcript");
        AutomationProperties.SetName(model, "Notebook review model");
        AutomationProperties.SetName(goal, "Playthrough goal");
        AutomationProperties.SetName(quests, "Quest evidence");

        var commands = new WrapPanel { Orientation = Orientation.Horizontal };
        commands.Children.Add(enabled);
        commands.Children.Add(language);
        commands.Children.Add(notebook);
        var close = new Button { Content = "Close" };
        commands.Children.Add(close);
        foreach (var command in commands.Children) command.Margin = new Thickness(0, 0, 10, 4);
        var top = new StackPanel { Spacing = 6 };
        top.Children.Add(commands);
        top.Children.Add(status);

        var onScreen = new Grid { ColumnDefinitions = new("*,240"), ColumnSpacing = 10 };
        onScreen.Children.Add(image);
        Grid.SetColumn(visibleLines, 1);
        onScreen.Children.Add(visibleLines);
        var transcript = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 6 };
        transcript.Children.Add(count);
        Grid.SetRow(log, 1);
        transcript.Children.Add(log);
        var saveGoal = new Button { Content = "Save goal" };
        var goalRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        goalRow.Children.Add(goal);
        Grid.SetColumn(saveGoal, 1);
        goalRow.Children.Add(saveGoal);
        var modelRow = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in new Control[] { review, model, load, compatibility })
        {
            control.Margin = new Thickness(0, 0, 10, 4);
            modelRow.Children.Add(control);
        }
        var quest = new Grid { RowDefinitions = new("Auto,Auto,Auto,*"), RowSpacing = 8 };
        quest.Children.Add(goalRow);
        Grid.SetRow(modelRow, 1);
        quest.Children.Add(modelRow);
        Grid.SetRow(reviewStatus, 2);
        quest.Children.Add(reviewStatus);
        Grid.SetRow(quests, 3);
        quest.Children.Add(quests);
        questTab.Content = quest;

        tabs = new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "On screen", Content = onScreen },
                new TabItem { Header = "Log", Content = transcript },
                questTab,
            },
            SelectedIndex = 0,
        };
        var layout = new Grid { RowDefinitions = new("Auto,*"), Margin = new Thickness(16), RowSpacing = 10 };
        layout.Children.Add(top);
        Grid.SetRow(tabs, 1);
        layout.Children.Add(tabs);
        Content = layout;

        enabled.IsCheckedChanged += (_, _) => { if (!presenting) setEnabled(enabled.IsChecked == true); };
        language.SelectionChanged += (_, _) =>
        {
            if (!presenting && language.SelectedItem is LanguageOption selected) selectLanguage(selected.Code);
        };
        notebook.SelectionChanged += (_, _) =>
        {
            if (!presenting && notebook.SelectedIndex is >= 0 and <= 4) selectNotebook(notebook.SelectedIndex);
        };
        review.IsCheckedChanged += (_, _) => UpdateReview();
        model.SelectionChanged += (_, _) => UpdateReview();
        compatibility.IsCheckedChanged += (_, _) => UpdateReview();
        load.Click += (_, _) => toggleLoad();
        saveGoal.Click += (_, _) => setGoal(goal.Text ?? "");
        tabs.SelectionChanged += (_, _) => PresentQuestEvidence();
        close.Click += (_, _) => Close();
        Closed += (_, _) => image.ReleaseImage();

        void UpdateReview()
        {
            if (!presenting && model.SelectedItem is ReviewModel selected)
                setReview(new(review.IsChecked == true, selected.Model.Identifier, compatibility.IsChecked == true));
        }
    }

    internal void Present(GameTextReader reader, string languageCode, GameTextReviewOptions options,
        string? modelStatus, bool loading)
    {
        presenting = true;
        enabled.IsChecked = reader.Enabled;
        language.SelectedItem = Languages.First(option => option.Code == languageCode);
        notebook.SelectedIndex = reader.Profile?.Slot ?? 0;
        review.IsChecked = options.Enabled;
        model.SelectedItem = ReviewModels.First(option => option.Model == options.PreferredModel);
        compatibility.IsChecked = options.UseCompatibilityService;
        model.IsEnabled = compatibility.IsEnabled = !loading;
        load.Content = loading ? "Cancel load" : "Load model";
        reviewStatus.Text = modelStatus ?? "";
        reviewStatus.IsVisible = modelStatus is not null;
        displayedReader = reader;
        if (displayedProfile != reader.Profile || displayedGoal != reader.Goal)
        {
            displayedProfile = reader.Profile;
            goal.Text = displayedGoal = reader.Goal;
            goal.Watermark = reader.DefaultGoal;
        }
        presenting = false;
        var scan = reader.Scan;
        status.Text = reader.Issue ?? (scan is not null
            ? $"{scan.Context} · {scan.Language} · {scan.Milliseconds:F0} ms"
            : reader.Enabled ? "Waiting for a game frame…" : "Game text reading is off.");
        if (!ReferenceEquals(scan, previousScan))
        {
            previousScan = scan;
            if (scan is null) image.ReleaseImage();
            else
            {
                image.ShowFrame(scan.Image);
                image.SetGameText(scan.Lines);
            }
            visibleLines.Text = scan is null ? "" : scan.Lines.Count == 0 ? "No text recognized." : string.Join(
                Environment.NewLine + Environment.NewLine, scan.Lines.Select(line => $"{line.Id} · {line.Confidence:P0}\n{line.Text}"));
        }
        if (!ReferenceEquals(reader.Entries, previousEntries))
        {
            previousEntries = reader.Entries;
            count.Text = reader.Entries.Length == 1 ? "1 reading" : $"{reader.Entries.Length:N0} readings";
            log.Text = string.Join(Environment.NewLine + Environment.NewLine, reader.Entries.Select(entry =>
            {
                var observation = entry.Observation;
                var text = $"{entry.ContextText} · {entry.Updated.LocalDateTime:g}\n{observation.DisplayText}";
                if (observation.Annotation is { Length: > 0 } annotation)
                    text += $"\n{observation.DisplayLabel} · {annotation}";
                return text;
            }));
        }
        PresentQuestEvidence();
    }

    private void PresentQuestEvidence()
    {
        if (tabs.SelectedItem != questTab || displayedReader is not { } reader) return;
        var text = reader.QuestEvidence;
        if (text != quests.Text) quests.Text = text;
    }
}
