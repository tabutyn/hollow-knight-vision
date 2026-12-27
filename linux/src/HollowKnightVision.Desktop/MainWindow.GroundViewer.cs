using Avalonia.Interactivity;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private GroundViewerWindow? groundViewer;

    private void ShowGroundViewer(object? sender, RoutedEventArgs args)
    {
        if (groundViewer is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new GroundViewerWindow(RefreshGroundViewer);
        groundViewer = window;
        window.Closed += (_, _) => groundViewer = null;
        window.Show(this);
        RefreshGroundViewer();
    }

    private void RefreshGroundViewer()
    {
        if (groundViewer is not { } viewer) return;
        if (workspace == Workspace.GameplayAtlas)
        {
            var lines = GameplayAtlasView.OverlayLines;
            if (GameplayShowGround.IsChecked != true && displayedGameplayMap is { } map)
                lines = lines.Concat(map.Geometry.DisplayLines.Select(line => new AtlasMapLine(line.AtlasStart,
                    line.AtlasEnd, FloorPen))).ToArray();
            viewer.PresentGameplay(gameplayReading?.GroundFrame, lines, gameplayMapping);
        }
        else if (workspace == Workspace.Atlas)
            viewer.PresentHacker(AtlasView.OverlayLines);
    }
}
