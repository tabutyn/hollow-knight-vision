using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed class StencilDiagnosticsWindow : Window
{
    private readonly FrameView image = new();
    private readonly TextBlock source = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock menu = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock hud = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox regions = new() { Content = "Selector search regions", IsChecked = true };
    private readonly CheckBox masks = new() { Content = "HUD masks", IsChecked = true };
    private readonly Button followLive = new() { Content = "Live capture" };
    private string? reference;
    private int revision;
    private bool ended;
    private AutoNavigationRunner.StartupStencilEvidence current;

    internal StencilDiagnosticsWindow(string supportRoot, Action reloadLive)
    {
        Title = "Stencil detection";
        Width = 970;
        Height = 560;
        MinWidth = 630;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var open = new Button { Content = "Open PNG…" };
        var reload = new Button { Content = "Reload references" };
        var close = new Button { Content = "Close", IsCancel = true };
        var toolbar = new StackPanel
        {
            Spacing = 8, Orientation = Orientation.Horizontal, Children = { followLive, open, reload, close }
        };
        var sidebar = new StackPanel
        {
            Spacing = 12,
            Children = { regions, masks, new Separator(), menu, hud }
        };
        var details = new ScrollViewer { Content = sidebar, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var body = new Grid { ColumnDefinitions = new("*,235"), ColumnSpacing = 14, Children = { image, details } };
        Grid.SetColumn(details, 1);
        var layout = new Grid
        {
            Margin = new Thickness(16), RowDefinitions = new("Auto,Auto,*"), RowSpacing = 10,
            Children = { toolbar, source, body }
        };
        Grid.SetRow(source, 1);
        Grid.SetRow(body, 2);
        Content = layout;

        followLive.Click += (_, _) => FollowLive();
        open.Click += async (_, _) =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Open a stencil frame",
                    FileTypeFilter = [new("PNG image") { Patterns = ["*.png"] }]
                });
                using var file = files.SingleOrDefault();
                if (file?.TryGetLocalPath() is { } path) await OpenReferenceAsync(path, supportRoot);
            }
            catch (Exception error) { if (!ended) source.Text = error.Message; }
        };
        reload.Click += async (_, _) =>
        {
            if (reference is { } path) await OpenReferenceAsync(path, supportRoot);
            else reloadLive();
        };
        close.Click += (_, _) => Close();
        regions.IsCheckedChanged += (_, _) => UpdateOverlay();
        masks.IsCheckedChanged += (_, _) => UpdateOverlay();
        Closed += (_, _) =>
        {
            ended = true;
            image.ReleaseImage();
        };
        FollowLive();
    }

    internal void FollowLive()
    {
        revision++;
        reference = null;
        followLive.IsEnabled = false;
        ClearLive();
    }

    internal void ClearLive()
    {
        if (!ended && reference is null) Clear("Waiting for a Hollow Knight frame.");
    }

    internal void PresentLive(BgraFrame frame, AutoNavigationRunner.StartupStencilEvidence evidence, string? issue)
    {
        if (!ended && reference is null)
            Present(frame, evidence, issue is null ? $"Live frame {frame.CaptureId:N0}"
                : $"Could not read stencil references. {issue}");
    }

    internal async Task OpenReferenceAsync(string path, string supportRoot)
    {
        var request = ++revision;
        reference = path;
        followLive.IsEnabled = true;
        var name = Path.GetFileName(path);
        Clear($"Reading {name}…");
        try
        {
            var (frame, evidence) = await Task.Run(() =>
            {
                var frame = CpuBgraNormalizer.Normalize(BgraPngReader.Read(path, captureId: 0,
                    maximumDimension: 4096, maximumBytes: 128 * 1024 * 1024));
                var inspect = AutoNavigationRunner.CreateGymStencilSource(supportRoot);
                return (frame, inspect(frame));
            });
            if (!ended && request == revision) Present(frame, evidence, $"Saved frame · {name}");
        }
        catch (Exception error)
        {
            if (!ended && request == revision) Clear(error.Message);
        }
    }

    private void Present(BgraFrame frame, AutoNavigationRunner.StartupStencilEvidence evidence, string caption)
    {
        current = evidence;
        source.Text = caption;
        image.ShowFrame(frame);
        UpdateOverlay();
        var observed = (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds;
        menu.Text = DescribeMenu(evidence.Menu, observed);
        hud.Text = DescribeHud(evidence.Hud, observed);
    }

    private void Clear(string message)
    {
        image.ReleaseImage();
        current = default;
        source.Text = message;
        menu.Text = hud.Text = "";
    }

    private void UpdateOverlay() => image.SetStencilOverlay(
        new(current.Menu, current.Hud, regions.IsChecked == true, masks.IsChecked == true));

    private static string DescribeMenu(MenuStencilResult? evidence, double observed)
    {
        if (evidence is not { IsMatch: true } result) return "No menu match";
        var context = LabelingContractCatalog.ContextName(result.ContextIdentifier);
        var state = observed - result.SourceTimestamp > .30 ? "Held match" : result.Phase.ToString();
        var detail = new List<string> { $"{context} · {result.Confidence:P0}", $"{state} · {result.Anchors.Count} anchors" };
        if (result.LanguageIdentifier is { } language) detail.Add($"Language {language}");
        if (result.SelectedOption is { } selected)
            detail.Add($"{selected} · {(result.SelectedPairAccepted ? "selector pair" : "unconfirmed selector")}");
        if (result.CheckedProfileSlots.Count > 0)
        {
            detail.Add($"Slots checked {string.Join(", ", result.CheckedProfileSlots)}");
            detail.Add(result.OccupiedProfileSlots.Count > 0
                ? $"Occupied slots {string.Join(", ", result.OccupiedProfileSlots)}" : "No occupied slots measured");
        }
        return string.Join(Environment.NewLine, detail);
    }

    private static string DescribeHud(HudStencilResult? evidence, double observed)
    {
        if (evidence is not { } result) return "No HUD match";
        var status = result.HoldsHealthMask || observed - result.SourceTimestamp > .25 ? "Held HUD masks"
            : result.EstablishesGameplay ? "Gameplay HUD" : "Partial HUD match";
        var health = result.MeasuredHealth is { } count ? $"{count} health measured" : $"{result.Health.Count} health matches";
        var mana = result.ManaMain is { } gauge ? $"{Environment.NewLine}Mana {gauge.Kind}" : "";
        return $"{status}{Environment.NewLine}{health}{mana}";
    }
}
