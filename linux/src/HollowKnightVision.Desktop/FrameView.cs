using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed class FrameView : Control
{
    private static readonly Pen PositivePen = new(Brushes.MediumSpringGreen, 2);
    private static readonly Pen NegativePen = new(Brushes.LightSalmon, 2, DashStyle.Dash);
    private static readonly Pen SelectedPen = new(Brushes.AliceBlue, 2);
    private static readonly Pen DetectionPen = new(Brushes.DeepSkyBlue, 2);
    private static readonly Pen GroundMatchPen = new(Brushes.MediumOrchid, 2);
    private static readonly Pen GroundDepthErrorPen = new(Brushes.Tomato, 2);
    private static readonly Pen GroundOccludedPen = new(Brushes.LightSlateGray, 2);
    private static readonly Pen FalsePositivePen = new(Brushes.Tomato, 2);
    private static readonly Pen FalseNegativePen = new(Brushes.Orange, 2);
    private Bitmap? image;
    private WriteableBitmap? liveImage;
    private IReadOnlyList<ObjectDetection> detections = [];
    private IReadOnlyList<GroundHypothesisFeature> groundPatches = [];
    private (int Segment, int Sequence)? selectedGroundPatch;
    private LabelingReviewErrors? modelErrors;
    private BotCaptureReviewFrame? botReview;
    private StencilOverlay? stencilOverlay;
    private IReadOnlyList<GameTextLine> textLines = [];
    private IReadOnlyList<LabelingExampleAnnotation> annotations = [];
    private Point? anchor;
    private int corner = -1;
    private LabelingExampleAnnotation? original;
    private LabelingExampleAnnotation? preview;
    private IPointer? pointer;

    public FrameView()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    internal bool Editing { get; set; }
    internal bool ShowReferences { get; set; }
    internal bool ShowBoxCaptions { get; set; } = true;
    internal Func<LabelingExampleAnnotation, Pen>? ReferencePen { get; set; }
    internal string? LabelClass { get; set; }
    internal bool DrawNegative { get; set; }
    internal Guid? Selected { get; private set; }
    internal event Action<LabelingExampleAnnotation>? AnnotationCommitted;
    internal event Action<Guid?>? SelectionChanged;

    internal Point? ImagePosition(Point point, bool clamp = false)
    {
        var area = ImageRect();
        return area.Width > 0 && area.Height > 0 && (clamp || area.Contains(point)) ? Relative(point, area) : null;
    }

    internal void ShowFrame(BgraFrame frame, IReadOnlyList<ObjectDetection>? overlays = null)
    {
        var size = new PixelSize(frame.Width, frame.Height);
        if (liveImage?.PixelSize != size)
        {
            ReleaseImage();
            liveImage = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            image = liveImage;
        }
        if (image != liveImage)
        {
            image?.Dispose();
            image = liveImage;
        }
        using (var buffer = liveImage.Lock())
        {
            var rowBytes = frame.Width * BgraFrame.BytesPerPixel;
            if (frame.Stride == buffer.RowBytes && buffer.RowBytes == rowBytes)
                Marshal.Copy(frame.Pixels, 0, buffer.Address, checked(rowBytes * frame.Height));
            else
                for (var row = 0; row < frame.Height; row++)
                    Marshal.Copy(frame.Pixels, row * frame.Stride, buffer.Address + row * buffer.RowBytes, rowBytes);
        }
        detections = overlays ?? [];
        InvalidateVisual();
    }

    internal void OpenImage(string path)
    {
        // Load before swapping so a broken file can't blank the working frame.
        using var input = File.OpenRead(path);
        var loaded = new Bitmap(input);
        UseImage(loaded);
    }

    internal void UseImage(Bitmap loaded)
    {
        ReleaseImage();
        image = loaded;
        InvalidateVisual();
    }

    internal void ReleaseImage()
    {
        image?.Dispose();
        if (liveImage != image) liveImage?.Dispose();
        image = null;
        liveImage = null;
        detections = [];
        groundPatches = [];
        selectedGroundPatch = null;
        modelErrors = null;
        botReview = null;
        stencilOverlay = null;
        textLines = [];
        InvalidateVisual();
    }

    internal void SetDetections(IReadOnlyList<ObjectDetection> overlays)
    {
        detections = overlays;
        InvalidateVisual();
    }

    internal void SetBotReview(BotCaptureReviewFrame? observation)
    {
        botReview = observation;
        InvalidateVisual();
    }

    internal void SetGroundPatches(IReadOnlyList<GroundHypothesisFeature> patches, (int Segment, int Sequence)? selected)
    {
        groundPatches = patches;
        selectedGroundPatch = selected;
        InvalidateVisual();
    }

    internal void SetModelErrors(LabelingReviewErrors errors)
    {
        modelErrors = errors;
        InvalidateVisual();
    }

    internal void SetGameText(IReadOnlyList<GameTextLine> lines)
    {
        textLines = lines;
        InvalidateVisual();
    }

    internal void SetStencilOverlay(StencilOverlay? overlay)
    {
        stencilOverlay = overlay;
        InvalidateVisual();
    }

    internal void SetAnnotations(IReadOnlyList<LabelingExampleAnnotation> labels)
    {
        annotations = labels;
        if (Selected is { } selection && labels.All(box => box.Id != selection))
            Select(null);
        InvalidateVisual();
    }

    internal void Select(Guid? id)
    {
        if (Selected == id) return;
        Selected = id;
        SelectionChanged?.Invoke(id);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (image is null) return;
        var area = ImageRect();
        if (area.Width <= 0 || area.Height <= 0) return;
        context.DrawImage(image, area);
        if (groundPatches.Count > 0) DrawGroundPatches(context, area, image.PixelSize);
        if (modelErrors is { } errors)
        {
            foreach (var box in errors.FalsePositives)
                DrawBox(context, area, box.X, box.Y, box.Width, box.Height, FalsePositivePen, $"False detection · {box.Confidence:P0}");
            foreach (var box in errors.FalseNegatives)
                DrawBox(context, area, box.X, box.Y, box.Width, box.Height, FalseNegativePen, "Missed object");
        }
        if (botReview is { } observation) BotClipOverlay.Draw(context, area, observation);
        stencilOverlay?.Draw(context, area);
        if (!Editing)
        {
            foreach (var line in textLines)
                DrawBox(context, area, line.Bounds.X, line.Bounds.Y, line.Bounds.Width, line.Bounds.Height,
                    PositivePen, $"{line.Id}");
            foreach (var detection in detections)
                DrawBox(context, area, detection.Box.X, detection.Box.Y, detection.Box.Width,
                    detection.Box.Height, DetectionPen, $"{detection.ClassIdentifier} {detection.Confidence:P0}");
            if (!ShowReferences) return;
        }
        foreach (var annotation in annotations)
        {
            if (preview?.Id == annotation.Id) continue;
            DrawAnnotation(context, area, annotation);
        }
        if (preview is { } pending) DrawAnnotation(context, area, pending);
    }

    private void DrawGroundPatches(DrawingContext context, Rect area, PixelSize size)
    {
        foreach (var patch in groundPatches)
        {
            var box = patch.ImageRect;
            var selected = selectedGroundPatch == (patch.SegmentId, patch.SequenceIndex);
            var paint = selected ? SelectedPen : patch.Classification switch
            {
                GroundHypothesisClassification.GroundPlane => PositivePen,
                GroundHypothesisClassification.GlobalMatch => GroundMatchPen,
                GroundHypothesisClassification.DepthError => GroundDepthErrorPen,
                _ => GroundOccludedPen
            };
            context.DrawRectangle(null, paint, Box(area, (double)box.X / size.Width, (double)box.Y / size.Height,
                (double)box.Width / size.Width, (double)box.Height / size.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var location = e.GetPosition(this);
        var area = ImageRect();
        if (!Editing || pointer is not null || !area.Contains(location) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        Focus();
        var point = Relative(location, area);
        // Handles have priority over another overlapping box.
        original = annotations.FirstOrDefault(box => box.Id == Selected);
        corner = original is null ? -1 : Array.FindIndex(Corners(Box(area, original.X, original.Y,
            original.Width, original.Height)), handle => Math.Abs(location.X - handle.X) <= 7 && Math.Abs(location.Y - handle.Y) <= 7);
        if (corner < 0)
            original = annotations.LastOrDefault(box => Box(area, box.X, box.Y, box.Width, box.Height).Contains(location));
        if (original is null && LabelClass is null) return;
        Select(original?.Id);
        anchor = point;
        preview = original;
        pointer = e.Pointer;
        pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (anchor is not { } start || pointer != e.Pointer) return;
        var area = ImageRect();
        if (area.Width == 0 || area.Height == 0) return;
        var point = Relative(e.GetPosition(this), area);
        var box = original;
        if (box is null && LabelClass is { } label)
            preview = new LabelingExampleAnnotation(preview?.Id ?? Guid.NewGuid(), label, start.X, start.Y,
                point.X - start.X, point.Y - start.Y, DrawNegative ? true : null).Standardized();
        else if (box is not null && corner < 0)
            preview = box with
            {
                X = Math.Clamp(box.X + point.X - start.X, 0, Math.Max(0, 1 - box.Width)),
                Y = Math.Clamp(box.Y + point.Y - start.Y, 0, Math.Max(0, 1 - box.Height))
            };
        else if (box is not null)
        {
            var fixedCorner = Corners(new Rect(box.X, box.Y, box.Width, box.Height))[(corner + 2) % 4];
            preview = (box with { X = fixedCorner.X, Y = fixedCorner.Y,
                Width = point.X - fixedCorner.X, Height = point.Y - fixedCorner.Y }).Standardized();
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pointer != e.Pointer) return;
        var edit = preview;
        var before = original;
        ClearGesture();
        e.Pointer.Capture(null);
        var area = ImageRect();
        if (edit is not null && edit != before && edit.Width * area.Width >= 4 && edit.Height * area.Height >= 4)
        {
            AnnotationCommitted?.Invoke(edit);
            Select(edit.Id);
        }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ClearGesture();
    }

    private void ClearGesture()
    {
        pointer = null;
        anchor = null;
        original = preview = null;
        corner = -1;
        InvalidateVisual();
    }

    private void DrawAnnotation(DrawingContext context, Rect area, LabelingExampleAnnotation annotation)
    {
        var selected = Editing && (annotation.Id == Selected || annotation.Id == preview?.Id);
        DrawBox(context, area, annotation.X, annotation.Y, annotation.Width, annotation.Height,
            selected ? SelectedPen : ReferencePen?.Invoke(annotation) ?? (annotation.IsHardNegative ? NegativePen : PositivePen),
            annotation.IsHardNegative ? $"{annotation.ClassIdentifier} · negative" : annotation.ClassIdentifier);
        if (selected)
            foreach (var point in Corners(Box(area, annotation.X, annotation.Y, annotation.Width, annotation.Height)))
                context.FillRectangle(Brushes.AliceBlue, new Rect(point.X - 3, point.Y - 3, 6, 6));
    }

    private void DrawBox(DrawingContext context, Rect image, double x, double y, double w, double h, Pen pen, string caption)
    {
        var box = Box(image, x, y, w, h);
        context.DrawRectangle(null, pen, box);
        if (!ShowBoxCaptions) return;
        var text = new FormattedText(caption, System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.White);
        var left = Math.Clamp(box.X, image.X, Math.Max(image.X, image.Right - text.Width - 8));
        var top = Math.Max(image.Y, box.Y - text.Height - 4);
        context.FillRectangle(Brushes.Black, new Rect(left, top, text.Width + 8, text.Height + 4));
        context.DrawText(text, new Point(left + 4, top + 2));
    }

    private Rect ImageRect()
    {
        if (image is null || Bounds.Width <= 0 || Bounds.Height <= 0) return default;
        var scale = Math.Min(Bounds.Width / image.PixelSize.Width, Bounds.Height / image.PixelSize.Height);
        var width = image.PixelSize.Width * scale;
        var height = image.PixelSize.Height * scale;
        return new((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
    }

    private static Point Relative(Point point, Rect image) =>
        new(Math.Clamp((point.X - image.X) / image.Width, 0, 1), Math.Clamp((point.Y - image.Y) / image.Height, 0, 1));

    private static Rect Box(Rect image, double x, double y, double width, double height) =>
        new(image.X + x * image.Width, image.Y + y * image.Height, width * image.Width, height * image.Height);

    private static Point[] Corners(Rect box) => [box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft];
}
