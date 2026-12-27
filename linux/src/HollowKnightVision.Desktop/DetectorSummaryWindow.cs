using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class DetectorSummaryWindow : Window
{
    private sealed record RunChoice(LabelingModelCandidate Candidate)
    {
        public override string ToString() => Candidate.Summary.CompletedAt.ToLocalTime().ToString("G");
    }

    private sealed record ClassRow(string Identifier, string Name, int Frames, int Groups,
        LabelingClassReviewSummary? Errors)
    {
        public int ErrorCount => Errors is { } summary ? summary.FalsePositives + summary.FalseNegatives : 0;
        public override string ToString() => $"{Name} · {Frames} frames / {Groups} groups"
            + (Errors is { } summary ? $" · {summary.FalsePositives} FP / {summary.FalseNegatives} FN" : "");
    }

    private readonly ComboBox runs = new() { MinWidth = 150, PlaceholderText = "No completed detector runs" };
    private readonly ComboBox splits = new() { MinWidth = 115, PlaceholderText = "No review split" };
    private readonly ComboBox ordering = new() { ItemsSource = new[] { "Most errors", "Least covered" }, SelectedIndex = 0 };
    private readonly ListBox classes = new();
    private readonly FrameView preview = new();
    private readonly TextBlock runDetails = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock frameDetails = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button previous = new() { Content = "Previous error" };
    private readonly Button next = new() { Content = "Next error" };
    private readonly Button repair = new() { Content = "Open current labels" };
    private readonly DetectorHistory history;
    private readonly RunChoice[] candidates;
    private readonly IReadOnlyDictionary<Guid, SavedLabelingExample> examples;
    private readonly IReadOnlyList<string> identifiers;
    private readonly IReadOnlyDictionary<string, string> names;
    private readonly IReadOnlyDictionary<string, int> coverageFrames;
    private readonly IReadOnlyDictionary<string, int> coverageGroups;
    private ClassRow[] currentClasses = [];
    private LabelingReviewExample[] reviewed = [];
    private LabelingReviewExample[] failures = [];
    private int failureIndex;
    private int revision;
    private bool updatingSplits;
    private bool ended;

    internal DetectorSummaryWindow(IReadOnlyList<LabelingModelCandidate> candidates, Guid? selected,
        IReadOnlyList<SavedLabelingExample> examples, IReadOnlyList<string> identifiers, IReadOnlyList<MenuStencilLabel> custom)
    {
        this.candidates = candidates.Select(candidate => new RunChoice(candidate)).ToArray();
        this.identifiers = identifiers;
        this.examples = examples.ToDictionary(example => example.Id);
        names = LabelingContractCatalog.Contexts.SelectMany(context => context.Labels).Concat(custom)
            .GroupBy(label => LabelingClassIdentity.CanonicalIdentifier(label.Identifier), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        coverageFrames = examples.Where(example => example.Manifest.ContextIdentifier == "game")
            .SelectMany(example => example.Manifest.Annotations.Where(box => !box.IsHardNegative)
                .Select(box => LabelingClassIdentity.CanonicalIdentifier(box.ClassIdentifier)).Distinct(StringComparer.Ordinal))
            .GroupBy(identifier => identifier, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        coverageGroups = LabelingCampaignPolicy.Counts(examples);
        history = new DetectorHistory(LabelingCampaignPolicy.History(candidates));

        Title = "Detector model summary";
        Width = 1040;
        Height = 730;
        MinWidth = 720;
        MinHeight = 510;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(runs, "Detector run");
        AutomationProperties.SetName(splits, "Prediction review split");
        AutomationProperties.SetName(classes, "Detector class results");

        var close = new Button { Content = "Close", IsCancel = true };
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { runs, splits, ordering, close }
        };
        var actions = new WrapPanel();
        foreach (var button in new[] { previous, next, repair })
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            actions.Children.Add(button);
        }
        var imagePanel = new Grid { RowDefinitions = new("*,Auto,Auto"), RowSpacing = 8,
            Children = { preview, frameDetails, actions } };
        Grid.SetRow(frameDetails, 1);
        Grid.SetRow(actions, 2);
        var content = new Grid { ColumnDefinitions = new("0.95*,1.45*"), ColumnSpacing = 12,
            Children = { classes, imagePanel } };
        Grid.SetColumn(imagePanel, 1);
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new("Auto,Auto,Auto,*"), RowSpacing = 10,
            Children = { toolbar, runDetails, history, content } };
        Grid.SetRow(runDetails, 1);
        Grid.SetRow(history, 2);
        Grid.SetRow(content, 3);
        Content = layout;

        runs.ItemsSource = this.candidates;
        runs.SelectedItem = this.candidates.FirstOrDefault(item => item.Candidate.Id == selected)
            ?? this.candidates.FirstOrDefault();
        runs.SelectionChanged += (_, _) => UpdateRun();
        splits.SelectionChanged += (_, _) => { if (!updatingSplits) _ = ReviewSplitAsync(); };
        ordering.SelectionChanged += (_, _) => PresentClasses();
        classes.SelectionChanged += (_, _) => SelectClass();
        history.RunSelected += id => runs.SelectedItem = this.candidates.FirstOrDefault(item => item.Candidate.Id == id);
        previous.Click += (_, _) => { failureIndex--; PresentFailure(); };
        next.Click += (_, _) => { failureIndex++; PresentFailure(); };
        repair.Click += (_, _) =>
        {
            if (SelectedFailure is { } failure && classes.SelectedItem is ClassRow chosen
                && this.examples.TryGetValue(failure.ExampleIdentifier, out var example))
                Close((example, chosen.Identifier));
        };
        close.Click += (_, _) => Close();
        Opened += (_, _) => UpdateRun();
        Closed += (_, _) => { ended = true; preview.ReleaseImage(); };
    }

    private LabelingModelCandidate? Candidate => (runs.SelectedItem as RunChoice)?.Candidate;
    private LabelingReviewExample? SelectedFailure => failures.ElementAtOrDefault(failureIndex);

    private void UpdateRun()
    {
        var candidate = Candidate;
        history.Select(candidate?.Id);
        runDetails.Text = candidate?.Summary is { ValidationAnnotationCount: > 0,
            ValidationMetrics: { IsValid: true, MeanAveragePrecisionAt50PercentIOU: >= 0 and <= 1 and var score } } summary
            ? $"Validation mAP50 {score:P1} · {summary.ValidationAnnotationCount:N0} held-out annotations"
            : "No held-out validation score for this run.";
        var available = candidate?.PredictionReview?.Examples.Select(frame => frame.Split.ToLowerInvariant())
            .Where(split => split is "validation" or "training").Distinct().OrderDescending()
            .Select(split => split == "validation" ? "Validation" : "Training").ToArray() ?? [];
        updatingSplits = true;
        splits.ItemsSource = available;
        splits.SelectedIndex = available.Length == 0 ? -1 : 0;
        splits.IsEnabled = available.Length > 0;
        updatingSplits = false;
        _ = ReviewSplitAsync();
    }

    private async Task ReviewSplitAsync()
    {
        var request = ++revision;
        var candidate = Candidate;
        var split = (splits.SelectedItem as string)?.ToLowerInvariant();
        var review = candidate?.PredictionReview;
        classes.IsEnabled = false;
        repair.IsEnabled = next.IsEnabled = previous.IsEnabled = false;
        preview.ReleaseImage();
        frameDetails.Text = "Reading prediction results…";
        try
        {
            var result = await Task.Run(() =>
            {
                var frames = review?.Examples.Where(frame => frame.Split.Equals(split, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
                var trained = (candidate?.Summary.TrainedClassIdentifiers ?? candidate?.Summary.ClassIdentifiers ?? [])
                    .Select(LabelingClassIdentity.CanonicalIdentifier).ToHashSet(StringComparer.Ordinal);
                var summaries = review is not null && frames.Length > 0
                    ? LabelingPredictionReviewAnalyzer.Summaries(review with { Examples = frames }, identifiers)
                        .ToDictionary(summary => summary.ClassIdentifier, StringComparer.Ordinal)
                    : new Dictionary<string, LabelingClassReviewSummary>();
                var rows = identifiers.Select(identifier => new ClassRow(identifier, names.GetValueOrDefault(identifier, identifier),
                    coverageFrames.GetValueOrDefault(identifier), coverageGroups.GetValueOrDefault(identifier),
                    trained.Contains(identifier) ? summaries.GetValueOrDefault(identifier) : null)).ToArray();
                return (frames, rows);
            });
            if (ended || request != revision) return;
            reviewed = result.frames;
            currentClasses = result.rows;
            classes.IsEnabled = true;
            PresentClasses();
        }
        catch (Exception error) { if (!ended && request == revision) frameDetails.Text = error.Message; }
    }

    private void PresentClasses()
    {
        if (!classes.IsEnabled) return;
        var selected = (classes.SelectedItem as ClassRow)?.Identifier;
        var sorted = (ordering.SelectedIndex == 1
            ? currentClasses.OrderBy(row => row.Groups).ThenBy(row => row.Frames)
            : currentClasses.OrderByDescending(row => row.ErrorCount).ThenBy(row => row.Groups))
            .ThenBy(row => row.Name, StringComparer.CurrentCulture).ToArray();
        classes.ItemsSource = sorted;
        classes.SelectedItem = sorted.FirstOrDefault(row => row.Identifier == selected) ?? sorted.FirstOrDefault();
        SelectClass();
    }

    private void SelectClass()
    {
        if (!classes.IsEnabled) return;
        var selected = (classes.SelectedItem as ClassRow)?.Errors;
        failures = selected is null ? [] : reviewed.Where(frame => selected.FailingExampleIdentifiers.Contains(frame.ExampleIdentifier)).ToArray();
        failureIndex = 0;
        PresentFailure();
    }

    private void PresentFailure()
    {
        var failure = SelectedFailure;
        preview.ReleaseImage();
        previous.IsEnabled = failureIndex > 0;
        next.IsEnabled = failureIndex + 1 < failures.Length;
        repair.IsEnabled = failure is not null && examples.ContainsKey(failure.ExampleIdentifier);
        if (classes.SelectedItem is not ClassRow { Errors: { } errors } selected
            || Candidate is not { PredictionReview: { } review } candidate)
        {
            frameDetails.Text = "No prediction review for this class and split.";
            return;
        }
        var totals = $"{selected.Name} · {errors.TruePositives} matched · {errors.FalsePositives} false detections · {errors.FalseNegatives} missed";
        if (failure is null)
        {
            frameDetails.Text = totals;
            return;
        }
        var path = MainWindow.DetectorReviewImage(candidate, failure);
        if (path is null)
        {
            frameDetails.Text = $"{totals}\nSaved dataset image unavailable · Error {failureIndex + 1} / {failures.Length}";
            return;
        }
        try
        {
            preview.OpenImage(path);
            var frameErrors = LabelingPredictionReviewAnalyzer.Errors(failure, selected.Identifier,
                review.Metrics.ConfidenceThreshold, review.Metrics.IntersectionOverUnionThreshold);
            preview.SetModelErrors(frameErrors);
            frameDetails.Text = $"{totals}\nError {failureIndex + 1} / {failures.Length} · "
                + $"Red false detections {frameErrors.FalsePositives.Count} · Orange missed {frameErrors.FalseNegatives.Count}";
        }
        catch (Exception error) { frameDetails.Text = error.Message; }
    }

    private sealed class DetectorHistory(IReadOnlyList<LabelingCampaignPoint> points) : Control
    {
        private static readonly Pen GridPen = new(Brushes.DimGray, 1);
        private static readonly Pen ScorePen = new(Brushes.DeepSkyBlue, 2);
        private Guid? selected;
        internal event Action<Guid>? RunSelected;

        internal void Select(Guid? id)
        {
            selected = id;
            IsVisible = points.Count > 0;
            Height = IsVisible ? 120 : 0;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (points.Count == 0 || Bounds.Width < 75) return;
            Text(context, "Held-out mAP50 by run", new Point(4, 0));
            for (var i = 0; i <= 2; i++)
            {
                var value = i / 2d;
                var y = Plot(points[0].Run, value).Y;
                context.DrawLine(GridPen, new Point(51, y), new Point(Bounds.Width - 16, y));
                Text(context, value.ToString("P0"), new Point(4, y - 7));
            }
            Point? previous = null;
            foreach (var point in points)
            {
                var position = Plot(point.Run, point.Accuracy);
                if (previous is { } before) context.DrawLine(ScorePen, before, position);
                var active = selected == point.Id;
                context.DrawEllipse(active ? Brushes.Gold : Brushes.DeepSkyBlue, null, position, active ? 6 : 4, active ? 6 : 4);
                if (active || points.Count <= 10) Text(context, point.Run.ToString(), new Point(position.X - 4, Bounds.Height - 17));
                previous = position;
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs args)
        {
            var pointer = args.GetPosition(this);
            var point = points.MinBy(DistanceSquared);
            if (point is not null && DistanceSquared(point) <= 144)
            {
                RunSelected?.Invoke(point.Id);
                args.Handled = true;
            }

            double DistanceSquared(LabelingCampaignPoint candidate)
            {
                var position = Plot(candidate.Run, candidate.Accuracy);
                var delta = new Vector(position.X - pointer.X, position.Y - pointer.Y);
                return delta.SquaredLength;
            }
        }

        private Point Plot(int run, double score)
        {
            var progress = points.Count == 1 ? .5 : (double)(run - points[0].Run) / (points[^1].Run - points[0].Run);
            return new(56 + progress * (Bounds.Width - 77), 27 + (1 - score) * (Bounds.Height - 49));
        }

        private static void Text(DrawingContext context, string value, Point point) =>
            context.DrawText(new FormattedText(value, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.LightGray), point);
    }
}
