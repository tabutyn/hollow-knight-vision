using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed record AtlasMapRoom(HackerAtlasRoom Room, AtlasPoint Position)
{
    public HackerAtlasRect Bounds => Room.Bounds.Offset(Position.X, Position.Y);
}

internal readonly record struct AtlasMapLine(AtlasPoint A, AtlasPoint B, IPen Paint);
internal readonly record struct AtlasMapMark(AtlasPoint Position, IBrush Fill, double Radius, string? Label = null);
internal readonly record struct AtlasMapArea(string Name, HackerAtlasRect Bounds);
internal readonly record struct AtlasMapTile(Guid Room, long Id, HackerAtlasRect Bounds, BgraFrame Image);

public sealed class AtlasMapView : Control
{
    private sealed record TileBitmap(BgraFrame Source, WriteableBitmap Bitmap);
    private static readonly Pen Boundary = new(new SolidColorBrush(Color.Parse("#506477")), 1);
    private readonly Dictionary<(Guid Room, long Tile), TileBitmap> tiles = [];
    private IReadOnlyList<AtlasMapTile> mapTiles = [];
    private IReadOnlyList<AtlasMapArea> areas = [];
    private IReadOnlyList<AtlasMapLine> lines = [];
    private IReadOnlyList<AtlasMapMark> marks = [];
    private IPointer? dragging;
    private bool editing;
    private Point lastPointer;
    private Point origin;
    private double zoom = 1;
    private bool fit = true;

    public AtlasMapView()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    internal bool PanOnLeft { get; set; } = true;
    internal IReadOnlyList<AtlasMapLine> OverlayLines => lines;
    internal event Func<GroundTruthPointerPhase, AtlasPoint, double, bool>? Edit;
    internal event Action? CancelEdit;
    internal event Action? EditUndo;

    internal void SetMap(IReadOnlyList<AtlasMapRoom> rooms)
    {
        SetMap(rooms.SelectMany(room => room.Room.AtlasTiles.Select(tile => new AtlasMapTile(
                room.Room.Id, tile.Id, tile.Bounds.Offset(room.Position.X, room.Position.Y), tile.Image))).ToArray(),
            rooms.Select(room => new AtlasMapArea(room.Room.SceneName, room.Bounds)).ToArray());
    }

    internal void SetMap(IReadOnlyList<AtlasMapTile> mapTiles, IReadOnlyList<AtlasMapArea> areas)
    {
        this.mapTiles = mapTiles;
        this.areas = areas;
        InvalidateVisual();
    }

    internal void SetOverlay(IReadOnlyList<AtlasMapLine> lines, IReadOnlyList<AtlasMapMark> marks)
    {
        this.lines = lines;
        this.marks = marks;
        InvalidateVisual();
    }

    internal void Fit()
    {
        fit = true;
        InvalidateVisual();
    }

    internal void Center(AtlasPoint point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        if (fit) FitMap();
        origin = new(Bounds.Width / 2 - point.X * zoom, Bounds.Height / 2 + point.Y * zoom);
        InvalidateVisual();
    }

    internal void Release()
    {
        CancelPointer();
        foreach (var tile in tiles.Values) tile.Bitmap.Dispose();
        tiles.Clear();
    }

    internal void CancelPointer()
    {
        var pointer = dragging;
        dragging = null;
        if (editing) CancelEdit?.Invoke();
        editing = false;
        pointer?.Capture(null);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var visible = new Rect(Bounds.Size);
        context.FillRectangle(Brushes.Black, visible);
        if (fit) FitMap();

        var retained = new HashSet<(Guid, long)>();
        foreach (var tile in mapTiles)
        {
            var rect = Screen(tile.Bounds);
            if (!visible.Intersects(rect)) continue;
            var key = (tile.Room, tile.Id);
            retained.Add(key);
            if (!tiles.TryGetValue(key, out var cached) || !ReferenceEquals(cached.Source, tile.Image))
            {
                cached?.Bitmap.Dispose();
                cached = new(tile.Image, CopyTile(tile.Image));
                tiles[key] = cached;
            }
            context.DrawImage(cached.Bitmap, rect);
        }
        foreach (var area in areas)
        {
            var outline = Screen(area.Bounds);
            context.DrawRectangle(null, Boundary, outline);
            if (areas.Count > 1 && !string.IsNullOrEmpty(area.Name)
                && outline.Width >= 70 && outline.Height >= 25 && visible.Intersects(outline))
            {
                var name = new FormattedText(area.Name, System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.White);
                var top = new Point(outline.Left + 4, outline.Top + 4);
                context.FillRectangle(Brushes.Black, new Rect(top, new Size(name.Width + 8, name.Height + 4)));
                context.DrawText(name, top + new Vector(4, 2));
            }
        }
        foreach (var key in tiles.Keys.Where(key => !retained.Contains(key)).ToArray())
        {
            tiles[key].Bitmap.Dispose();
            tiles.Remove(key);
        }
        foreach (var line in lines)
            context.DrawLine(line.Paint, Screen(line.A), Screen(line.B));
        foreach (var mark in marks)
        {
            var at = Screen(mark.Position);
            context.DrawEllipse(mark.Fill, Boundary, at, mark.Radius, mark.Radius);
            if (mark.Label is { } label)
            {
                var text = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.Black);
                context.DrawText(text, at - new Vector(text.Width / 2, text.Height / 2));
            }
        }
    }

    private static WriteableBitmap CopyTile(BgraFrame image)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var output = bitmap.Lock();
        var rowBytes = checked(image.Width * BgraFrame.BytesPerPixel);
        for (var y = 0; y < image.Height; y++)
            Marshal.Copy(image.Pixels, y * image.Stride, output.Address + y * output.RowBytes, rowBytes);
        return bitmap;
    }

    private void FitMap()
    {
        if (mapTiles.Count == 0 || Bounds.Width <= 40 || Bounds.Height <= 40) return;
        var extent = (areas.Count > 0 ? areas.Select(area => area.Bounds) : mapTiles.Select(tile => tile.Bounds))
            .Aggregate((a, b) => a.Union(b));
        if (extent.IsEmpty) return;
        zoom = Math.Clamp(Math.Min((Bounds.Width - 40) / extent.Width, (Bounds.Height - 40) / extent.Height), .01, 8);
        origin = new(Bounds.Width / 2 - extent.MidX * zoom, Bounds.Height / 2 + extent.MidY * zoom);
        fit = false;
    }

    private Point Screen(AtlasPoint point) => new(origin.X + point.X * zoom, origin.Y - point.Y * zoom);

    private Rect Screen(HackerAtlasRect rect) =>
        new(Screen(new AtlasPoint(rect.MinX, rect.MaxY)), new Size(rect.Width * zoom, rect.Height * zoom));

    private AtlasPoint Atlas(Point point) => new((point.X - origin.X) / zoom, (origin.Y - point.Y) / zoom);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (mapTiles.Count == 0 || editing) return;
        var point = e.GetPosition(this);
        var anchor = Atlas(point);
        zoom = Math.Clamp(zoom * Math.Pow(1.2, e.Delta.Y), .01, 12);
        origin = new(point.X - anchor.X * zoom, point.Y + anchor.Y * zoom);
        fit = false;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (dragging is not null || mapTiles.Count == 0) return;
        var properties = e.GetCurrentPoint(this).Properties;
        var pan = properties.IsMiddleButtonPressed || PanOnLeft && properties.IsLeftButtonPressed;
        var point = e.GetPosition(this);
        if (!pan && (!properties.IsLeftButtonPressed
            || Edit?.Invoke(GroundTruthPointerPhase.Began, Atlas(point), 8 / zoom) != true)) return;
        Focus();
        editing = !pan;
        lastPointer = point;
        dragging = e.Pointer;
        dragging.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (dragging != e.Pointer) return;
        var point = e.GetPosition(this);
        if (editing) Edit?.Invoke(GroundTruthPointerPhase.Changed, Atlas(point), 8 / zoom);
        else
        {
            origin += point - lastPointer;
            fit = false;
            InvalidateVisual();
        }
        lastPointer = point;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (dragging != e.Pointer) return;
        var didEdit = editing;
        dragging = null;
        editing = false;
        e.Pointer.Capture(null);
        if (didEdit) Edit?.Invoke(GroundTruthPointerPhase.Ended, Atlas(e.GetPosition(this)), 8 / zoom);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (dragging == e.Pointer) CancelPointer();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CancelPointer();
        else if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control)) EditUndo?.Invoke();
        else { base.OnKeyDown(e); return; }
        e.Handled = true;
    }
}
