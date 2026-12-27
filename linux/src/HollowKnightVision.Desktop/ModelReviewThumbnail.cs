using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class ModelReviewThumbnail : Control
{
    private readonly SavedLabelingExample example;
    private readonly LabelingExampleAnnotation? crop;
    private Bitmap? image;

    internal ModelReviewThumbnail(SavedLabelingExample example, LabelingExampleAnnotation? crop = null)
    {
        this.example = example;
        this.crop = crop;
        ClipToBounds = true;
        IsHitTestVisible = false;
        Loaded += (_, _) => LoadImage();
        Unloaded += (_, _) =>
        {
            image?.Dispose();
            image = null;
        };
    }

    private void LoadImage()
    {
        if (image is not null) return;
        try
        {
            using var input = File.OpenRead(example.ImagePath);
            // Keep screenshot thumbnails small and retain enough detail for small reference boxes.
            var fraction = Math.Max(.16, crop?.Width ?? 1);
            var decodeWidth = Math.Min(example.Manifest.ImageWidth, (int)Math.Ceiling(200 / fraction));
            image = Bitmap.DecodeToWidth(input, decodeWidth);
        }
        catch (Exception error) when (IsImageError(error)) { }
        InvalidateVisual();
    }

    internal static bool IsImageError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or NotSupportedException;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (image is null)
        {
            var missing = new FormattedText("Image unavailable", System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.LightGray);
            context.DrawText(missing, new Point(Math.Max(2, (Bounds.Width - missing.Width) / 2),
                Math.Max(0, (Bounds.Height - missing.Height) / 2)));
            return;
        }
        var size = image.Size;
        var source = new Rect(size);
        if (crop is { } box)
            source = source.Intersect(new Rect(box.X * size.Width, box.Y * size.Height,
                box.Width * size.Width, box.Height * size.Height));
        if (source.Width <= 0 || source.Height <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var scale = Math.Min(Bounds.Width / source.Width, Bounds.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        context.DrawImage(image, source, new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height));
    }
}
