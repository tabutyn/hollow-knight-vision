using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class DetectorVersionsWindow : Window
{
    private sealed record DetectorChoice(string Identifier, string Name, IReadOnlyList<LabelingModelRestorePoint> Points)
    {
        public override string ToString() => Name;
    }

    private sealed record VersionChoice(LabelingModelRestorePoint? Point, bool Active)
    {
        public override string ToString() => (Point?.Version.DisplayName ?? "Default") + (Active ? "  ·  Selected" : "");
    }

    private readonly LabelingModelVersionStore store;
    private readonly Action<string, LabelingModelRestorePoint?> activate;
    private readonly ComboBox detectors = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox versions = new();
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Classes = { "secondary" } };
    private readonly Button use = new() { Content = "Use version", Classes = { "primary" } };

    internal DetectorVersionsWindow(LabelingModelVersionStore store, Func<string, string> labelName,
        Action<string, LabelingModelRestorePoint?> activate)
    {
        this.store = store;
        this.activate = activate;
        Title = "Detector versions";
        Width = 620;
        Height = 400;
        MinWidth = 450;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var shared = LabelingSharedModelPolicy.ModelIdentifier;
        var known = store.RestorePoints().ToLookup(point => point.ClassIdentifier, StringComparer.Ordinal);
        var classes = new[] { new DetectorChoice(shared, LabelingSharedModelPolicy.ModelName, known[shared].ToArray()) }
            .Concat(known.Where(group => group.Key != shared)
                .Select(group => new DetectorChoice(group.Key, labelName(group.Key), group.ToArray()))
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)).ToArray();
        detectors.ItemsSource = classes;
        AutomationProperties.SetName(detectors, "Detector");
        AutomationProperties.SetName(versions, "Saved detector versions");
        detectors.SelectionChanged += (_, _) =>
        {
            status.Text = null;
            RefreshVersions();
        };
        versions.SelectionChanged += (_, _) => ShowDetails();
        use.Click += (_, _) => UseSelected();
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => Close();

        var information = new StackPanel { Spacing = 12, Children = { details, status } };
        Grid.SetColumn(information, 1);
        var body = new Grid { ColumnDefinitions = new("180,*"), ColumnSpacing = 16,
            Children = { versions, information } };
        Grid.SetRow(body, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { use, close } };
        Grid.SetRow(actions, 2);
        Content = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12,
            Margin = new Thickness(16), Children = { detectors, body, actions } };
        detectors.SelectedIndex = 0;
    }

    private void RefreshVersions()
    {
        if (detectors.SelectedItem is not DetectorChoice detector) return;
        var active = store.ActiveSelection(detector.Identifier);
        var rows = detector.Points.OrderByDescending(point => point.Version.Major)
            .Select(point => new VersionChoice(point, point.Version.Major == active))
            .Append(new VersionChoice(null, active is null))
            .ToArray();
        versions.ItemsSource = rows;
        versions.SelectedItem = rows.FirstOrDefault(item => item.Active) ?? rows[^1];
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (detectors.SelectedItem is not DetectorChoice detector || versions.SelectedItem is not VersionChoice selected)
        {
            use.IsEnabled = false;
            return;
        }
        var shared = detector.Identifier == LabelingSharedModelPolicy.ModelIdentifier;
        if (selected.Point is not { } point)
        {
            use.IsEnabled = !selected.Active;
            details.Text = shared
                ? "Uses the bundled detector when no per-object versions are selected. Detector training chooses its starting checkpoint from completed runs."
                : "Uses no saved version for this object. A selected shared detector takes priority over per-object versions.";
            return;
        }

        string? path;
        try { path = store.ModelPath(detector.Identifier, point.Version.Major); }
        catch (Exception error)
        {
            use.IsEnabled = false;
            details.Text = error.Message;
            return;
        }
        var hasOnnx = path is not null && Path.GetExtension(path).Equals(".onnx", StringComparison.OrdinalIgnoreCase)
            && File.Exists(path);
        use.IsEnabled = hasOnnx && !selected.Active;
        var checkpoint = point.CheckpointFilename;
        var hasCheckpoint = path is not null && !string.IsNullOrWhiteSpace(checkpoint) && Path.GetFileName(checkpoint) == checkpoint
            && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, checkpoint));
        details.Text = $"{point.Version.DisplayName} · {point.CreatedAt.ToLocalTime():g}\n"
            + $"Source run {point.SourceRunIdentifier:D}\n\n"
            + (hasOnnx ? "ONNX model available" : "ONNX model unavailable")
            + (shared ? $"\n{(hasCheckpoint ? "Saved training checkpoint available" : "No saved training checkpoint")}" : "");
    }

    private void UseSelected()
    {
        if (detectors.SelectedItem is not DetectorChoice detector || versions.SelectedItem is not VersionChoice selected) return;
        try
        {
            activate(detector.Identifier, selected.Point);
            RefreshVersions();
            status.Foreground = Brushes.LightGreen;
            status.Text = $"{selected.Point?.Version.DisplayName ?? "Default"} selected.";
        }
        catch (Exception error)
        {
            status.Foreground = Brushes.LightSalmon;
            status.Text = error.Message;
        }
    }
}
