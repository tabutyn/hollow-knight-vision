using Avalonia;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed record StencilOverlay(MenuStencilResult? Menu, HudStencilResult? Hud, bool SearchRegions, bool Masks)
{
    private static readonly Pen SearchPen = new(Brushes.DeepSkyBlue, 1, DashStyle.Dash);
    private static readonly Pen AnchorPen = new(Brushes.MediumSpringGreen, 1.5);
    private static readonly Pen RejectedPen = new(Brushes.IndianRed, 1);
    private static readonly Pen SelectionPen = new(Brushes.Gold, 2);
    private static readonly Pen HealthPen = new(Brushes.White, 1.5);
    private static readonly Pen EmptyPen = new(Brushes.Orange, 1.5);
    private static readonly Pen ManaPen = new(Brushes.DeepSkyBlue, 1.5);
    private static readonly Pen HeldPen = new(Brushes.White, 1, DashStyle.Dash);
    private static readonly IBrush HealthMask = new SolidColorBrush(Color.FromArgb(88, 255, 64, 64));
    private static readonly IBrush ManaMask = new SolidColorBrush(Color.FromArgb(88, 64, 204, 255));
    private static readonly IBrush GeoMask = new SolidColorBrush(Color.FromArgb(88, 255, 217, 26));

    internal void Draw(DrawingContext context, Rect image)
    {
        using var clip = context.PushClip(image);
        if (Menu is { IsMatch: true } menu)
        {
            if (SearchRegions)
                foreach (var region in menu.SelectorSearchRegions) DrawRect(region.Rect, SearchPen);
            foreach (var anchor in menu.Anchors)
                DrawRect(anchor.Reference?.VerifiedBounds(anchor.Rect) ?? anchor.Rect,
                    anchor.Confidence >= MenuStencilTracker.AnchorThreshold ? AnchorPen : RejectedPen);
            foreach (var selector in menu.SelectorCandidates)
                DrawRect(selector.Rect, menu.SelectedPairAccepted ? SelectionPen : RejectedPen);
        }
        if (Hud is { } hud)
        {
            if (Masks)
            {
                foreach (var mask in hud.HealthMasks) DrawRect(mask, hud.HoldsHealthMask ? HeldPen : null, HealthMask);
                foreach (var mask in hud.ManaMasks) DrawRect(mask, fill: ManaMask);
                DrawRect(hud.Geo, fill: GeoMask);
            }
            foreach (var match in hud.Health)
                DrawRect(match.Rect, match.Kind switch { "empty" => EmptyPen, "lifeblood" => ManaPen, _ => HealthPen });
            if (hud.ManaMain is { } mana) DrawRect(mana.Rect, ManaPen);
            foreach (var reserve in hud.ManaReserves) DrawRect(reserve.Rect, ManaPen);
        }

        void DrawRect(StencilRect bounds, Pen? pen = null, IBrush? fill = null)
        {
            if (!bounds.IsFinite || bounds.IsEmpty) return;
            var x = image.Width / FrameGeometry.ReferenceWidth;
            var y = image.Height / FrameGeometry.ReferenceHeight;
            context.DrawRectangle(fill, pen, new Rect(image.X + bounds.X * x, image.Y + bounds.Y * y,
                bounds.Width * x, bounds.Height * y));
        }
    }
}
