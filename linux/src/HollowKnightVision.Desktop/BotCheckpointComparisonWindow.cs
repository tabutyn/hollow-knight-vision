using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class BotCheckpointComparisonWindow : Window
{
    private sealed record ReferenceChoice(BotCheckpointComparisonChoice? Checkpoint)
    {
        public override string ToString() => Checkpoint?.ToString() ?? "Score one checkpoint";
    }

    private static readonly FilePickerFileType DatasetType = new("Bot expert dataset") { Patterns = ["*.npz"] };
    private static readonly FilePickerFileType ReportType = new("Bot comparison report") { Patterns = ["*.json"] };
    private readonly BotCheckpointComparisonChoice[] choices;
    private readonly string? activeId;
    private readonly Func<IReadOnlyList<BotCheckpointComparisonChoice>, string?, CancellationToken, Task<BotCheckpointComparisonResult>> evaluate;
    private readonly ComboBox candidate = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox reference = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox history = new()
    {
        ItemsSource = new[] { "Recorded action history", "Each policy’s own action history" },
        SelectedIndex = 0, IsVisible = false
    };
    private readonly Button chooseDataset = new() { Content = "Choose dataset…" };
    private readonly Button useLibrary = new() { Content = "Use library dataset", IsEnabled = false };
    private readonly Button run = new() { Content = "Compare", Classes = { "primary" } };
    private readonly Button save = new() { Content = "Save report…", IsEnabled = false };
    private readonly TextBlock datasetLabel = new() { Text = "Find the matching dataset in this library", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false, Foreground = Brushes.LightGray };
    private readonly ContentControl metrics = new();
    private CancellationTokenSource? running;
    private BotCheckpointComparisonResult? result;
    private string? dataset;
    private bool closeWhenIdle;
    private bool closed;

    internal BotCheckpointComparisonWindow(BotCaptureDomain domain, BotCheckpointComparisonChoice[] choices,
        string? selectedId, string? activeId,
        Func<IReadOnlyList<BotCheckpointComparisonChoice>, string?, CancellationToken, Task<BotCheckpointComparisonResult>> evaluate)
    {
        this.choices = choices;
        this.activeId = activeId;
        this.evaluate = evaluate;
        Title = $"{domain} checkpoint comparison";
        Width = 870;
        Height = 620;
        MinWidth = 580;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        candidate.ItemsSource = choices;
        AutomationProperties.SetName(candidate, "Checkpoint");
        AutomationProperties.SetName(reference, "Compare with");
        AutomationProperties.SetName(history, "Observation action history");
        candidate.SelectionChanged += (_, _) => SelectReferences();
        reference.SelectionChanged += (_, _) =>
        {
            ToolTip.SetTip(reference, SelectedReference?.Version.DisplayName);
            ResetResult();
        };
        history.SelectionChanged += (_, _) => ShowMetrics();
        chooseDataset.Click += async (_, _) => await ChooseDatasetAsync();
        useLibrary.Click += (_, _) => SelectDataset(null);
        run.Click += async (_, _) => await RunAsync();
        save.Click += async (_, _) => await SaveAsync();
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => Close();
        Closing += (_, args) =>
        {
            if (running is not { } task) return;
            args.Cancel = true;
            closeWhenIdle = true;
            task.Cancel();
        };
        Closed += (_, _) => closed = true;

        var candidateField = new StackPanel { Spacing = 5, Children = { new TextBlock { Text = "Checkpoint" }, candidate } };
        var referenceField = new StackPanel { Spacing = 5, Children = { new TextBlock { Text = "Compare with" }, reference } };
        Grid.SetColumn(referenceField, 1);
        var selectors = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10,
            Children = { candidateField, referenceField } };
        var datasetActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { chooseDataset, useLibrary, run } };
        var controls = new StackPanel { Spacing = 8, Children = { selectors, datasetLabel, datasetActions, status } };
        var scored = new StackPanel { Spacing = 8, Children = { summary, history, metrics } };
        var scroller = new ScrollViewer { Content = scored, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroller, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { save, close } };
        Grid.SetRow(actions, 2);
        Content = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 14, Margin = new Thickness(18),
            Children = { controls, scroller, actions } };
        candidate.SelectedItem = choices.FirstOrDefault(item => item.Version.Id == selectedId) ?? choices[0];
    }

    private BotCheckpointComparisonChoice? SelectedReference => (reference.SelectedItem as ReferenceChoice)?.Checkpoint;

    private void SelectReferences()
    {
        if (candidate.SelectedItem is not BotCheckpointComparisonChoice chosen) return;
        ToolTip.SetTip(candidate, chosen.Version.DisplayName);
        var previous = SelectedReference;
        var matching = choices.Where(item => item.Version.Id != chosen.Version.Id && item.ObservationSchema == chosen.ObservationSchema
            && item.DatasetHash == chosen.DatasetHash).Select(item => new ReferenceChoice(item)).ToArray();
        var single = new ReferenceChoice(null);
        reference.ItemsSource = new[] { single }.Concat(matching).ToArray();
        reference.SelectedItem = matching.FirstOrDefault(item => item.Checkpoint == previous)
            ?? matching.FirstOrDefault(item => item.Checkpoint?.Version.Id == activeId)
            ?? matching.FirstOrDefault() ?? single;
        ResetResult();
    }

    private void ResetResult()
    {
        result = null;
        summary.IsVisible = history.IsVisible = status.IsVisible = false;
        metrics.Content = null;
        save.IsEnabled = false;
        if (running is null) run.Content = SelectedReference is null ? "Score checkpoint" : "Compare";
    }

    private async Task ChooseDatasetAsync()
    {
        try
        {
            using var file = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose original expert dataset",
                FileTypeFilter = [DatasetType]
            })).SingleOrDefault();
            if (!closed && file is not null)
                SelectDataset(file.TryGetLocalPath() ?? throw new IOException("Choose a local expert dataset."));
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message, error: true); }
    }

    private void SelectDataset(string? path)
    {
        dataset = path;
        datasetLabel.Text = path ?? "Find the matching dataset in this library";
        useLibrary.IsEnabled = path is not null;
        ResetResult();
    }

    private async Task RunAsync()
    {
        if (running is { } pending)
        {
            pending.Cancel();
            return;
        }
        if (candidate.SelectedItem is not BotCheckpointComparisonChoice chosen) return;
        IReadOnlyList<BotCheckpointComparisonChoice> selection = SelectedReference is { } second ? [second, chosen] : [chosen];
        ResetResult();
        using var cancellation = new CancellationTokenSource();
        running = cancellation;
        candidate.IsEnabled = reference.IsEnabled = chooseDataset.IsEnabled = useLibrary.IsEnabled = false;
        run.Content = "Cancel";
        SetStatus("Scoring held-out demonstrations…");
        try
        {
            var measured = await evaluate(selection, dataset, cancellation.Token);
            if (closed || cancellation.IsCancellationRequested) return;
            result = measured;
            var report = measured.Report;
            summary.Text = $"Held-out decisions {report.ValidationExamples:N0} · Recording sessions {report.ValidationSessions.Length:N0}";
            summary.IsVisible = history.IsVisible = save.IsEnabled = true;
            ShowMetrics();
            SetStatus("");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!closed) SetStatus("Comparison cancelled.");
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message, error: true); }
        finally
        {
            running = null;
            if (!closed)
            {
                candidate.IsEnabled = reference.IsEnabled = chooseDataset.IsEnabled = true;
                useLibrary.IsEnabled = dataset is not null;
                run.Content = SelectedReference is null ? "Score checkpoint" : "Compare";
                if (closeWhenIdle) Close();
            }
        }
    }

    private void ShowMetrics()
    {
        if (result is not { } completed) return;
        var paired = completed.Report.Checkpoints.Length == 2;
        var scores = completed.Report.Checkpoints.Select(item => history.SelectedIndex == 1
            ? item.OwnActionHistory : item.RecordedActionHistory).ToArray();
        var table = new Grid { ColumnDefinitions = new(paired ? "220,*,*" : "220,*"), ColumnSpacing = 10, RowSpacing = 10 };
        AddRow("Metric", paired ? ["Reference", "Checkpoint"] : ["Checkpoint"], header: true);
        AddRow("Exact action agreement", scores.Select(item => $"{item.ExactActionAccuracy:P1}"));
        AddRow("Imitation loss", scores.Select(item => $"{item.NegativeLogLikelihood:F3}"));
        foreach (var head in scores[0].Heads)
            AddRow($"{char.ToUpperInvariant(head.Name[0])}{head.Name[1..]} balanced accuracy",
                scores.Select(score => $"{score.Heads.Single(item => item.Name == head.Name).BalancedAccuracy:P1}"));
        metrics.Content = table;

        void AddRow(string label, IEnumerable<string> values, bool header = false)
        {
            var row = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new(GridLength.Auto));
            var cells = new[] { label }.Concat(values).ToArray();
            for (var column = 0; column < cells.Length; column++)
            {
                var value = new TextBlock { Text = cells[column], TextWrapping = TextWrapping.Wrap,
                    FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal };
                Grid.SetRow(value, row);
                Grid.SetColumn(value, column);
                table.Children.Add(value);
            }
        }
    }

    private async Task SaveAsync()
    {
        if (result is not { } completed) return;
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save checkpoint comparison",
                SuggestedFileName = $"Bot comparison {DateTime.Now:yyyy-MM-dd HH-mm-ss}.json",
                DefaultExtension = "json",
                FileTypeChoices = [ReportType]
            });
            if (file is null || closed) return;
            var path = file.TryGetLocalPath() ?? throw new IOException("Choose a local report destination.");
            await File.WriteAllTextAsync(path, completed.Json);
            if (!closed) SetStatus($"Saved report to {path}");
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message, error: true); }
    }

    private void SetStatus(string message, bool error = false)
    {
        status.Text = message;
        status.IsVisible = message.Length > 0;
        status.Foreground = error ? Brushes.LightSalmon : Brushes.LightGray;
    }
}
