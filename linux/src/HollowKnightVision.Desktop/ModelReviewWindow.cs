using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class ModelReviewWindow : Window
{
    internal sealed record Repair(SavedLabelingExample Example, string? ClassIdentifier, Guid? AnnotationId);
    private sealed record ReferenceRow(LabelingObjectReference First, LabelingObjectReference? Second);
    private sealed record ClassOption(string? Identifier, string Name)
    {
        public override string ToString() => Name;
    }
    private static readonly DataFormat<string> ReferenceDrag = DataFormat.CreateStringApplicationFormat("hkv-reference-star");

    private readonly LabelingScreenshotReviewSession session;
    private readonly LabelingObjectReferenceStore preferences;
    private readonly Func<bool> canDelete;
    private readonly Action<LabelingScreenshotDeletionResult> deleted;
    private readonly LabelingVisualIdentity identity;
    private readonly Dictionary<string, string> names;
    private readonly Dictionary<string, IReadOnlyList<LabelingObjectReference>> referencesByClass = new(StringComparer.Ordinal);
    private readonly ListBox classes = new();
    private readonly ListBox references = new();
    private readonly ListBox screenshots = new();
    private readonly ComboBox highlight = new();
    private readonly FrameView preview = new() { ShowReferences = true, ShowBoxCaptions = false, IsHitTestVisible = false };
    private readonly Button repair = new() { Content = "Open labels", Classes = { "primary" } };
    private readonly Button delete = new() { Content = "Delete screenshot…" };
    private readonly Button objectsTab = new() { Content = "Objects" };
    private readonly Button screenshotsTab = new() { Content = "Screenshots" };
    private readonly StackPanel legend = new() { Spacing = 4 };
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon };
    private readonly TextBlock imageUnavailable = new() { HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly TextBlock emptyReferences = new() { Text = "No positive references for this class.", TextWrapping = TextWrapping.Wrap };
    private readonly Grid objectPane;
    private readonly Grid screenshotPane;
    private LabelingObjectReference? selectedReference;
    private LabelingObjectReference? preferredReference;
    private SavedLabelingExample? current;
    private bool objects;
    private bool updating;
    private bool confirming;

    internal string? SelectedClass { get; private set; }

    internal ModelReviewWindow(LabelingScreenshotReviewSession session, LabelingObjectReferenceStore preferences,
        IReadOnlyList<MenuStencilLabel> definitions, IReadOnlyList<MenuStencilLabel> custom, bool objects,
        string? selectedClass, Func<bool> canDelete, Action<LabelingScreenshotDeletionResult> deleted)
    {
        this.session = session;
        this.preferences = preferences;
        this.canDelete = canDelete;
        this.deleted = deleted;
        identity = new(custom.Select(item => item.Identifier));
        names = definitions.ToDictionary(item => item.Identifier, item => item.Name, StringComparer.Ordinal);
        var choices = definitions.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(item => new ClassOption(item.Identifier, item.Name)).ToArray();
        SelectedClass = selectedClass is not null && names.ContainsKey(selectedClass) ? selectedClass : null;

        Title = "Review model labels";
        Width = 1180;
        Height = 710;
        MinWidth = 850;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        classes.ItemsSource = choices;
        AutomationProperties.SetName(classes, "Object classes");
        classes.SelectionChanged += (_, _) =>
        {
            if (updating || classes.SelectedItem is not ClassOption choice) return;
            SelectedClass = choice.Identifier;
            selectedReference = null;
            notice.Text = null;
            ShowReferences();
        };
        SetListStyle(references, "Reference crops");
        references.SelectionMode = SelectionMode.Toggle;
        references.ItemTemplate = new FuncDataTemplate<ReferenceRow>((row, _) => row is null ? null : ReferenceCards(row), false);
        // Each crop and star handles its own pointer and keyboard input.
        references.SelectionChanged += (_, _) => references.SelectedItem = null;
        Grid.SetColumn(references, 1);
        Grid.SetColumn(emptyReferences, 1);
        emptyReferences.Margin = new Thickness(8);
        objectPane = new Grid { ColumnDefinitions = new("155,*"), ColumnSpacing = 6,
            Children = { classes, references, emptyReferences } };

        highlight.ItemsSource = new[] { new ClassOption(null, "All classes") }.Concat(choices);
        highlight.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(highlight, "Highlight class");
        highlight.SelectionChanged += (_, _) =>
        {
            if (updating || highlight.SelectedItem is not ClassOption choice) return;
            SelectedClass = choice.Identifier;
            DrawPreview(session.Selected);
        };
        SetListStyle(screenshots, "Saved gameplay screenshots");
        screenshots.ItemTemplate = new FuncDataTemplate<SavedLabelingExample>(
            (example, _) => example is null ? null : ScreenshotRow(example), false);
        screenshots.SelectionChanged += (_, _) =>
        {
            if (updating || screenshots.SelectedItem is not SavedLabelingExample selected) return;
            notice.Text = null;
            session.Select(selected.Id);
            DrawPreview(selected);
        };
        Grid.SetRow(screenshots, 1);
        screenshotPane = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 8, Children = { highlight, screenshots } };

        var previewLayout = new Grid { Background = Brushes.Black, Children = { preview, imageUnavailable } };
        previewLayout.Tapped += (_, _) => Open();
        ToolTip.SetTip(previewLayout, "Open preview in the label editor");
        repair.Click += (_, _) => Open();
        delete.Click += async (_, _) => await DeleteScreenshotAsync();
        var legendScroll = new ScrollViewer { Content = legend, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 98 };
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => Close();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { repair, delete, close } };
        var bottom = new StackPanel { Spacing = 8, Children = { legendScroll, details, notice, controls } };
        Grid.SetRow(bottom, 1);
        var detailPane = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 8, Children = { previewLayout, bottom } };
        Grid.SetColumn(detailPane, 1);
        var body = new Grid { ColumnDefinitions = new("410,*"), ColumnSpacing = 14,
            Children = { objectPane, screenshotPane, detailPane } };
        Grid.SetRow(body, 1);
        objectsTab.Click += (_, _) => ShowPage(true);
        screenshotsTab.Click += (_, _) => ShowPage(false);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { objectsTab, screenshotsTab } };
        Content = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 10, Margin = new Thickness(16),
            Children = { tabs, body } };
        Closed += (_, _) => preview.ReleaseImage();
        ShowPage(objects);
    }

    private static void SetListStyle(ListBox list, string name)
    {
        list.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, name);
    }

    private void ShowPage(bool showObjects)
    {
        objects = showObjects;
        objectPane.IsVisible = objects;
        screenshotPane.IsVisible = !objects;
        delete.IsVisible = !objects;
        objectsTab.Classes.Set("primary", objects);
        screenshotsTab.Classes.Set("primary", !objects);
        notice.Text = null;
        updating = true;
        try
        {
            if (objects)
            {
                var choices = (IEnumerable<ClassOption>)classes.ItemsSource!;
                var choice = choices.FirstOrDefault(item => item.Identifier == SelectedClass) ?? choices.FirstOrDefault();
                SelectedClass = choice?.Identifier;
                classes.SelectedItem = choice;
                if (choice is not null) classes.ScrollIntoView(choice);
            }
            else highlight.SelectedItem = ((IEnumerable<ClassOption>)highlight.ItemsSource!)
                .First(item => item.Identifier == SelectedClass);
        }
        finally { updating = false; }
        if (objects) ShowReferences();
        else UpdateScreenshots();
    }

    private IReadOnlyList<LabelingObjectReference> References(string identifier)
    {
        if (!referencesByClass.TryGetValue(identifier, out var values))
            referencesByClass[identifier] = values = LabelingObjectReferencePolicy.References(session.Examples, identifier);
        return values;
    }

    private LabelingObjectReference? Preferred(string identifier)
    {
        var available = References(identifier).Where(item => File.Exists(item.Example.ImagePath));
        var saved = preferences.ExampleIdentifier(identifier);
        return available.FirstOrDefault(item => item.Example.Id == saved) ?? available.FirstOrDefault();
    }

    private void ShowReferences(bool revealSelection = false)
    {
        var values = SelectedClass is null ? [] : References(SelectedClass);
        preferredReference = SelectedClass is null ? null : Preferred(SelectedClass);
        selectedReference = values.FirstOrDefault(item => SameReference(item, selectedReference))
            ?? preferredReference ?? values.FirstOrDefault();
        emptyReferences.IsVisible = values.Count == 0;
        references.IsVisible = values.Count > 0;
        var rows = values.Chunk(2).Select(pair => new ReferenceRow(pair[0], pair.ElementAtOrDefault(1))).ToArray();
        references.ItemsSource = rows;
        if (revealSelection && rows.FirstOrDefault(row => SameReference(row.First, selectedReference)
                || row.Second is { } second && SameReference(second, selectedReference)) is { } active)
            references.ScrollIntoView(active);
        DrawPreview(selectedReference?.Example);
    }

    private static bool SameReference(LabelingObjectReference left, LabelingObjectReference? right) =>
        right is not null && left.Example.Id == right.Example.Id && left.Annotation.Id == right.Annotation.Id;

    private Control ReferenceCards(ReferenceRow row)
    {
        var grid = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 6, Children = { ReferenceCard(row.First) } };
        if (row.Second is { } second)
        {
            var card = ReferenceCard(second);
            Grid.SetColumn(card, 1);
            grid.Children.Add(card);
        }
        return grid;
    }

    private Control ReferenceCard(LabelingObjectReference reference)
    {
        var thumbnail = new ModelReviewThumbnail(reference.Example, reference.Annotation) { Height = 65 };
        var open = new Button { Content = thumbnail, Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var preferred = SameReference(reference, preferredReference);
        var star = new Button { Content = preferred ? "★" : "☆", Foreground = Brushes.Gold, Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            IsEnabled = File.Exists(reference.Example.ImagePath) };
        var description = $"Reference from {reference.Example.Manifest.CreatedAt.ToLocalTime():g}";
        AutomationProperties.SetName(open, description);
        ToolTip.SetTip(open, description);
        AutomationProperties.SetName(star, preferred ? "Preferred reference screenshot" : "Prefer this reference screenshot");
        ToolTip.SetTip(star, preferred ? "Preferred reference screenshot" : "Prefer this reference screenshot");
        open.Click += (_, _) =>
        {
            selectedReference = reference;
            notice.Text = null;
            DrawPreview(reference.Example);
        };
        star.Click += (_, _) => Prefer(reference);
        var card = new Grid { Children = { open, star } };
        if (star.IsEnabled) EnableReferenceDrag(card, star, reference);
        return card;
    }

    private void EnableReferenceDrag(Grid card, Button star, LabelingObjectReference reference)
    {
        Point? origin = null;
        star.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (args.GetCurrentPoint(star).Properties.IsLeftButtonPressed) origin = args.GetPosition(star);
        }, RoutingStrategies.Tunnel);
        star.PointerMoved += async (_, args) =>
        {
            if (origin is not { } started || !args.GetCurrentPoint(star).Properties.IsLeftButtonPressed
                || SelectedClass is not { } identifier) return;
            var offset = args.GetPosition(star) - started;
            if (Math.Max(Math.Abs(offset.X), Math.Abs(offset.Y)) < 6) return;
            origin = null;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(ReferenceDrag, identifier));
            await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Move);
        };
        star.AddHandler(PointerReleasedEvent, (_, _) => origin = null, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(card, true);
        DragDrop.AddDragOverHandler(card, (_, args) =>
        {
            args.DragEffects = Matches(args) ? DragDropEffects.Move : DragDropEffects.None;
            args.Handled = true;
        });
        DragDrop.AddDropHandler(card, (_, args) =>
        {
            if (Matches(args)) Prefer(reference);
            args.Handled = true;
        });
        bool Matches(DragEventArgs args) => SelectedClass is { } active
            && args.DataTransfer.TryGetValue(ReferenceDrag) == active;
    }

    private void Prefer(LabelingObjectReference reference)
    {
        if (SelectedClass is null || !File.Exists(reference.Example.ImagePath)) return;
        try
        {
            preferences.SetExampleIdentifier(SelectedClass, reference.Example.Id);
            selectedReference = reference;
            ShowReferences(revealSelection: true);
            notice.Text = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { notice.Text = error.Message; }
    }

    private void UpdateScreenshots()
    {
        updating = true;
        try
        {
            screenshots.ItemsSource = session.Examples;
            screenshots.SelectedItem = session.Selected;
            if (session.Selected is { } selected) screenshots.ScrollIntoView(selected);
        }
        finally { updating = false; }
        DrawPreview(session.Selected);
    }

    private static Control ScreenshotRow(SavedLabelingExample example)
    {
        var text = new TextBlock
        {
            Text = $"{example.Manifest.CreatedAt.ToLocalTime():g}\n{example.Manifest.Annotations.Count} boxes",
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        return new Grid { ColumnDefinitions = new("130,*"), ColumnSpacing = 10,
            Children = { new ModelReviewThumbnail(example) { Height = 70 }, text } };
    }

    private IBrush ClassBrush(string identifier)
    {
        var color = identity.Rgb(identifier);
        return new SolidColorBrush(Color.FromRgb((byte)Math.Round(color.Red * 255),
            (byte)Math.Round(color.Green * 255), (byte)Math.Round(color.Blue * 255)));
    }

    private void DrawPreview(SavedLabelingExample? example)
    {
        current = example;
        preview.ReleaseImage();
        repair.IsEnabled = false;
        delete.IsEnabled = example is not null;
        legend.Children.Clear();
        imageUnavailable.Text = example is null ? (objects ? "Select a reference crop" : "No saved gameplay screenshots") : "Image unavailable";
        imageUnavailable.IsVisible = true;
        if (example is null)
        {
            details.Text = "";
            return;
        }

        var manifest = example.Manifest;
        var annotations = manifest.Annotations;
        var identifiers = annotations.Select(item => item.ClassIdentifier).Distinct(StringComparer.Ordinal).ToArray();
        var colors = identifiers.ToDictionary(identifier => identifier, ClassBrush, StringComparer.Ordinal);
        foreach (var identifier in identifiers.OrderBy(ClassName, StringComparer.CurrentCultureIgnoreCase))
            AddLegendEntry(identifier, colors[identifier]);
        if (annotations.Any(item => item.IsHardNegative)) AddLegendEntry(null, Brushes.HotPink);
        try
        {
            preview.OpenImage(example.ImagePath);
            preview.ReferencePen = annotation => new Pen(annotation.IsHardNegative ? Brushes.HotPink : colors[annotation.ClassIdentifier],
                objects && annotation.Id == selectedReference?.Annotation.Id ? 4 : annotation.ClassIdentifier == SelectedClass ? 3 : 2,
                annotation.IsHardNegative ? DashStyle.Dash : null);
            preview.SetAnnotations(annotations);
            imageUnavailable.IsVisible = false;
            repair.IsEnabled = true;
        }
        catch (Exception error) when (ModelReviewThumbnail.IsImageError(error))
        {
            ToolTip.SetTip(imageUnavailable, error.Message);
        }
        var date = manifest.CreatedAt.ToLocalTime().ToString("g");
        details.Text = objects
            ? $"{date} · {annotations.Count} boxes"
            : $"{screenshots.SelectedIndex + 1} / {session.Examples.Count} · {date} · {annotations.Count} boxes";
    }

    private string ClassName(string identifier) => names.GetValueOrDefault(identifier, LabelingVisualIdentity.DisplayName(identifier));

    private void AddLegendEntry(string? identifier, IBrush color)
    {
        var swatch = new Border { Width = 22, Height = 17, BorderBrush = color, BorderThickness = new Thickness(2) };
        var reference = identifier is null ? null : Preferred(identifier);
        if (reference is not null) swatch.Child = new ModelReviewThumbnail(reference.Example, reference.Annotation);
        legend.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { swatch, new TextBlock { Text = identifier is null ? "Hard negative" : ClassName(identifier),
                VerticalAlignment = VerticalAlignment.Center, FontWeight = identifier is not null && identifier == SelectedClass
                    ? FontWeight.SemiBold : FontWeight.Normal } } });
    }

    private void Open()
    {
        if (current is not null && repair.IsEnabled)
            Close(new Repair(current, SelectedClass, objects ? selectedReference?.Annotation.Id : null));
    }

    private async Task DeleteScreenshotAsync()
    {
        if (confirming || objects || current is not { } example) return;
        if (!canDelete())
        {
            notice.Text = "Wait for detector training to finish before deleting a screenshot.";
            return;
        }
        confirming = true;
        try
        {
            if (!await MainWindow.ShowLibraryDialogAsync(this, "Delete screenshot",
                    "Delete this screenshot, its labels, and any exemptions? This cannot be undone.", "Delete screenshot", confirm: true)) return;
            var result = session.DeleteConfirmed([example.Id]);
            if (result.Deleted.Count > 0)
            {
                referencesByClass.Clear();
                UpdateScreenshots();
                deleted(result);
            }
            notice.Text = result.Failures.Values.FirstOrDefault();
        }
        catch (Exception error) { notice.Text = error.Message; }
        finally { confirming = false; }
    }
}
