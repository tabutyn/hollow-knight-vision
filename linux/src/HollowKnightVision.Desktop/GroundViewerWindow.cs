using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed class GroundViewerWindow : Window
{
    private readonly FrameView source = new();
    private readonly FrameView strip = new() { Height = 108, ShowReferences = true, ShowBoxCaptions = false };
    private readonly GroundOverview overview = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button freeze = new() { Content = "Freeze frame" };
    private readonly Button previous = new() { Content = "Previous patch" };
    private readonly Button next = new() { Content = "Next patch" };
    private readonly ComboBox lines = new() { MinWidth = 105 };
    private readonly Slider position = new() { SmallChange = 1, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly StackPanel patchPanel;
    private GameplayGroundFrame? current;
    private GroundViewerRowState? row;
    private IReadOnlyList<GroundHypothesisFeature> visible = [];
    private IReadOnlyList<GroundViewerSlot> stripSlots = [];
    private int[] lineIds = [];
    private bool syncing;
    private bool frozen;
    private bool hacker;

    internal GroundViewerWindow(Action refresh)
    {
        Title = "Ground viewer";
        Width = 1080;
        Height = 690;
        MinWidth = 570;
        MinHeight = 435;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(lines, "Ground line");
        AutomationProperties.SetName(position, "Reference patch index");
        AutomationProperties.SetName(source, "Tracked game frame");
        var close = new Button { Content = "Close", IsCancel = true };
        var header = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8, Children = { status, freeze, close } };
        Grid.SetColumn(freeze, 1);
        Grid.SetColumn(close, 2);

        var scene = new Grid { ColumnDefinitions = new("2*,*"), ColumnSpacing = 12, Children = { source, overview } };
        Grid.SetColumn(overview, 1);
        var selection = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto"), ColumnSpacing = 8,
            Children = { lines, previous, position, next } };
        Grid.SetColumn(previous, 1);
        Grid.SetColumn(position, 2);
        Grid.SetColumn(next, 3);
        patchPanel = new StackPanel { Spacing = 6, Children = { selection, strip, details } };
        RenderOptions.SetBitmapInterpolationMode(strip, BitmapInterpolationMode.None);

        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10,
            Children = { header, scene, patchPanel } };
        Grid.SetRow(scene, 1);
        Grid.SetRow(patchPanel, 2);
        Content = layout;
        freeze.Click += (_, _) =>
        {
            frozen = !frozen;
            freeze.Content = frozen ? "Follow live" : "Freeze frame";
            if (!frozen) refresh();
        };
        close.Click += (_, _) => Close();
        lines.SelectionChanged += (_, _) =>
        {
            var index = lines.SelectedIndex;
            if (!syncing && index >= 0 && index < lineIds.Length
                && current?.Tracking.AtlasFeatures.FirstOrDefault(feature => feature.SegmentId == lineIds[index]) is { } feature)
                Select(feature);
        };
        position.ValueChanged += (_, _) =>
        {
            if (!syncing && row is { } currentRow
                && GroundViewerRowAssembler.NearestFeature((int)position.Value - currentRow.Slots[0].SequenceIndex,
                    currentRow.Slots) is { } feature) Select(feature);
        };
        previous.Click += (_, _) => MovePatch(-1);
        next.Click += (_, _) => MovePatch(1);
        source.PointerPressed += SelectImagePatch;
        strip.PointerPressed += SelectStripPatch;
        strip.PointerWheelChanged += (_, args) =>
        {
            if (row is null || args.Delta.Y == 0) return;
            MovePatch(args.Delta.Y > 0 ? -1 : 1);
            args.Handled = true;
        };
        Closed += (_, _) =>
        {
            source.ReleaseImage();
            strip.ReleaseImage();
        };
    }

    internal void PresentGameplay(GameplayGroundFrame? frame, IReadOnlyList<AtlasMapLine> overviewLines, bool mapping)
    {
        if (!hacker && frozen) return;
        hacker = false;
        overview.SetLines(overviewLines);
        source.IsVisible = true;
        Grid.SetColumn(overview, 1);
        Grid.SetColumnSpan(overview, 1);
        freeze.IsVisible = true;
        freeze.IsEnabled = frame is not null;
        if (ReferenceEquals(current, frame) && frame is not null) return;
        var scopeChanged = current is null || frame is null || current.Generation != frame.Generation
            || current.Room != frame.Room || current.CoordinateEpoch != frame.CoordinateEpoch;
        current = frame;
        if (frame is null)
        {
            status.Text = mapping ? "Waiting for a tracked gameplay frame." : "Start Gameplay mapping to inspect tracked patches.";
            source.ReleaseImage();
            Select(null);
            return;
        }
        source.ShowFrame(frame.Image);
        var features = frame.Tracking.AtlasFeatures;
        var keys = features.Select(Key).ToHashSet();
        visible = frame.Tracking.Features.Where(feature => feature.Classification != GroundHypothesisClassification.Candidate
            && keys.Contains((feature.SegmentId, feature.SequenceIndex))).ToArray();
        status.Text = $"{frame.Room} · Frame {frame.Image.CaptureId:N0} · {frame.PoseSource}"
            + $"\nReference patches {features.Count:N0} · Camera inliers {frame.Tracking.InlierCount:N0}";
        var selected = !scopeChanged && row is { } prior
            ? features.FirstOrDefault(feature => Key(feature) == Key(prior.Selected)) : null;
        Select(selected ?? features.FirstOrDefault());
    }

    internal void PresentHacker(IReadOnlyList<AtlasMapLine> overviewLines)
    {
        hacker = true;
        frozen = false;
        current = null;
        freeze.Content = "Freeze frame";
        freeze.IsVisible = false;
        source.IsVisible = false;
        source.ReleaseImage();
        Grid.SetColumn(overview, 0);
        Grid.SetColumnSpan(overview, 2);
        overview.SetLines(overviewLines);
        status.Text = overviewLines.Count == 0 ? "Open an Atlas with authored terrain." : "Hacker Atlas ground and visible paths";
        Select(null);
    }

    private static (int Segment, int Sequence) Key(GroundHypothesisAtlasFeature feature) =>
        (feature.SegmentId, feature.SequenceIndex);
    private static string LineName(int line) => $"Line {line}";

    private void Select(GroundHypothesisAtlasFeature? feature)
    {
        row = feature is not null && current is { } frame
            ? GroundViewerRowState.Refreshed(feature, frame.Tracking.AtlasFeatures) : null;
        patchPanel.IsVisible = row is not null;
        if (row is not { } selected)
        {
            strip.ReleaseImage();
            source.SetGroundPatches([], null);
            return;
        }
        var selectedKey = Key(selected.Selected);
        source.SetGroundPatches(visible, selectedKey);
        details.Text = FormattableString.Invariant(
            $"Line {selectedKey.Segment} · Patch {selectedKey.Sequence} · Local X {selected.Selected.AtlasPosition.X:F1} · Y {selected.Selected.AtlasPosition.Y:F1}")
            + "\nGreen matched · Purple global match · Gray occluded · Red depth error";

        syncing = true;
        var detectedLines = current!.Tracking.AtlasFeatures.Select(item => item.SegmentId).Distinct().Order().ToArray();
        if (!detectedLines.SequenceEqual(lineIds))
        {
            lineIds = detectedLines;
            lines.ItemsSource = lineIds.Select(LineName).ToArray();
        }
        lines.SelectedIndex = Array.IndexOf(lineIds, selectedKey.Segment);
        position.Minimum = selected.Slots[0].SequenceIndex;
        position.Maximum = selected.Slots[^1].SequenceIndex;
        position.Value = selectedKey.Sequence;
        previous.IsEnabled = selectedKey.Sequence > position.Minimum;
        next.IsEnabled = selectedKey.Sequence < position.Maximum;
        syncing = false;
        DrawStrip(selected);
    }

    private void DrawStrip(GroundViewerRowState selected)
    {
        const int visibleSlots = 9;
        var index = selected.Selected.SequenceIndex - selected.Slots[0].SequenceIndex;
        var start = Math.Clamp(index - visibleSlots / 2, 0, Math.Max(0, selected.Slots.Count - visibleSlots));
        stripSlots = selected.Slots.Skip(start).Take(visibleSlots).ToArray();
        var luma = GroundViewerRowAssembler.StitchedPixels(stripSlots);
        var pixels = new byte[luma.Count * BgraFrame.BytesPerPixel];
        for (var i = 0; i < luma.Count; i++)
        {
            var offset = i * BgraFrame.BytesPerPixel;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = luma[i];
            pixels[offset + 3] = byte.MaxValue;
        }
        var width = stripSlots.Count * GroundHypothesisTracker.FeatureWidth;
        strip.ShowFrame(new(width, GroundHypothesisTracker.FeatureHeight, width * BgraFrame.BytesPerPixel,
            pixels, 0, DateTimeOffset.UnixEpoch));
        strip.SetAnnotations([new(Guid.Empty, "Selected patch", (double)(index - start) / stripSlots.Count,
            0, 1d / stripSlots.Count, 1)]);
    }

    private void MovePatch(int direction)
    {
        if (row is not { } selected) return;
        var sequence = selected.Selected.SequenceIndex;
        var neighbor = direction < 0 ? selected.Features.LastOrDefault(feature => feature.SequenceIndex < sequence)
            : selected.Features.FirstOrDefault(feature => feature.SequenceIndex > sequence);
        if (neighbor is not null) Select(neighbor);
    }

    private void SelectImagePatch(object? sender, PointerPressedEventArgs args)
    {
        if (current is not { } frame || !args.GetCurrentPoint(source).Properties.IsLeftButtonPressed
            || source.ImagePosition(args.GetPosition(source)) is not { } point) return;
        var x = point.X * frame.Image.Width;
        var y = point.Y * frame.Image.Height;
        var hit = visible.Where(feature => feature.ImageRect.X <= x && x < feature.ImageRect.Right
                && feature.ImageRect.Y <= y && y < feature.ImageRect.Bottom)
            .MinBy(feature =>
            {
                var rect = feature.ImageRect;
                return Math.Pow(rect.X + rect.Width / 2d - x, 2) + Math.Pow(rect.Y + rect.Height / 2d - y, 2);
            });
        if (hit is not null && frame.Tracking.AtlasFeatures.FirstOrDefault(feature =>
                Key(feature) == (hit.SegmentId, hit.SequenceIndex)) is { } selected)
        {
            Select(selected);
            args.Handled = true;
        }
    }

    private void SelectStripPatch(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(strip).Properties.IsLeftButtonPressed
            || strip.ImagePosition(args.GetPosition(strip)) is not { } point
            || GroundViewerRowAssembler.NearestFeature((int)(point.X * stripSlots.Count), stripSlots) is not { } selected) return;
        Select(selected);
        args.Handled = true;
    }

    private sealed class GroundOverview : Control
    {
        private IReadOnlyList<AtlasMapLine> lines = [];

        internal void SetLines(IReadOnlyList<AtlasMapLine> value)
        {
            lines = value;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
            if (lines.Count == 0 || Bounds.Width <= 24 || Bounds.Height <= 24) return;
            var left = lines.Min(line => Math.Min(line.A.X, line.B.X));
            var right = lines.Max(line => Math.Max(line.A.X, line.B.X));
            var bottom = lines.Min(line => Math.Min(line.A.Y, line.B.Y));
            var top = lines.Max(line => Math.Max(line.A.Y, line.B.Y));
            var scale = Math.Min((Bounds.Width - 24) / Math.Max(1, right - left),
                (Bounds.Height - 24) / Math.Max(1, top - bottom));
            Point Project(AtlasPoint point) => new(Bounds.Width / 2 + (point.X - (left + right) / 2) * scale,
                Bounds.Height / 2 - (point.Y - (bottom + top) / 2) * scale);
            foreach (var line in lines) context.DrawLine(line.Paint, Project(line.A), Project(line.B));
        }
    }
}
