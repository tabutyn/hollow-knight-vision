using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class RecentFramesWindow : Window
{
    private const int ThumbnailWidth = 160;
    private const int ThumbnailHeight = 90;
    private readonly List<FrameView> thumbnails = [];

    internal RecentFramesWindow(IReadOnlyList<SavedLabelingExample> examples, IReadOnlyList<RecentCapturedFrame> captures,
        Action<SavedLabelingExample> openSaved, Action<RecentCapturedFrame> openCapture, Action resume)
    {
        Title = "Recent frames";
        Width = 940;
        Height = 580;
        MinWidth = 500;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var close = new Button { Content = "Close" };
        var live = new Button { Content = "Resume live", Classes = { "primary" } };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { live, close } };
        close.Click += (_, _) => Close();
        live.Click += (_, _) => Resume();
        Opened += (_, _) => close.Focus();
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.KeyModifiers != KeyModifiers.None) return;
            if (args.Key == Key.Escape) Close();
            else if (args.Key is Key.L or Key.X) Resume();
            else return;
            args.Handled = true;
        }, RoutingStrategies.Tunnel);

        var saved = Column("Recent labeled frames", "Saved labels appear here.",
            examples.Select(frame => SavedThumbnail(frame, openSaved)).ToArray());
        var captured = Column("Recent captured frames", "Resume live capture to collect frames.",
            captures.Select(frame => CapturedThumbnail(frame, openCapture)).ToArray());
        var columns = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 18, Children = { saved, captured } };
        Grid.SetColumn(captured, 1);
        Grid.SetRow(actions, 1);
        Content = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 12, Margin = new Thickness(16),
            Children = { columns, actions } };
        Closed += (_, _) =>
        {
            foreach (var thumbnail in thumbnails) thumbnail.ReleaseImage();
        };

        void Resume()
        {
            Close();
            resume();
        }
    }

    private Button SavedThumbnail(SavedLabelingExample example, Action<SavedLabelingExample> open)
    {
        var title = $"Open labeled frame · {LabelingContractCatalog.ContextName(example.Manifest.ContextIdentifier)}";
        var image = Thumbnail();
        try
        {
            using var input = File.OpenRead(example.ImagePath);
            image.UseImage(Bitmap.DecodeToWidth(input, ThumbnailWidth));
            image.SetAnnotations(example.Manifest.Annotations);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        {
            return new Button
            {
                Content = "Image unavailable", IsEnabled = false, Width = ThumbnailWidth, Height = ThumbnailHeight,
                Margin = new Thickness(0, 0, 6, 6)
            };
        }
        return ThumbnailButton(image, title, () => open(example));
    }

    private Button CapturedThumbnail(RecentCapturedFrame frame, Action<RecentCapturedFrame> open)
    {
        var image = Thumbnail();
        image.ShowFrame(CpuBgraNormalizer.Normalize(frame.Image, ThumbnailWidth, ThumbnailHeight), frame.Detections);
        var title = $"Open captured frame {frame.SourceFrameIdentifier} · {frame.Detections.Count} predictions";
        return ThumbnailButton(image, title, () => open(frame));
    }

    private FrameView Thumbnail()
    {
        var image = new FrameView
        {
            Width = ThumbnailWidth, Height = ThumbnailHeight, ShowReferences = true, ShowBoxCaptions = false,
            Focusable = false, IsHitTestVisible = false
        };
        thumbnails.Add(image);
        return image;
    }

    private Button ThumbnailButton(FrameView image, string title, Action open)
    {
        var button = new Button { Content = image, Padding = new Thickness(2), Margin = new Thickness(0, 0, 6, 6) };
        ToolTip.SetTip(button, title);
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) =>
        {
            Close();
            open();
        };
        return button;
    }

    private static Control Column(string title, string emptyMessage, IReadOnlyList<Button> buttons)
    {
        var heading = new TextBlock { Text = title, FontSize = 16 };
        Control body;
        if (buttons.Count == 0)
            body = new TextBlock { Text = emptyMessage, Classes = { "secondary" } };
        else
        {
            var items = new WrapPanel();
            foreach (var button in buttons) items.Children.Add(button);
            body = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }
        Grid.SetRow(body, 1);
        return new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 10, Children = { heading, body } };
    }
}
