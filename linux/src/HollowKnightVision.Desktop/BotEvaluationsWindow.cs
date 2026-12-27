using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class BotEvaluationsWindow : Window
{
    private sealed record Entry(BotEvaluationArchive Archive)
    {
        public override string ToString()
        {
            var manifest = Archive.Manifest;
            var domain = manifest.BotDomain == "hacker" ? "Hacker" : "Gameplay";
            return $"{manifest.CreatedAt.ToLocalTime():g} · {domain} · {Archive.Model} · {manifest.Duration:F1} s · {manifest.StopReason}";
        }
    }

    internal BotEvaluationsWindow(IReadOnlyList<BotEvaluationArchive> archives, Action showFolder)
    {
        Title = "Bot evaluations";
        Width = 760;
        Height = 440;
        MinWidth = 460;
        MinHeight = 270;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var list = new ListBox { ItemsSource = archives.Select(archive => new Entry(archive)).ToArray(), SelectedIndex = 0 };
        AutomationProperties.SetName(list, "Saved bot evaluations");
        var review = new Button { Content = "Review selected", IsDefault = true, IsEnabled = list.SelectedItem is not null };
        var open = new Button { Content = "Open archive…" };
        var folder = new Button { Content = "Show evaluations folder" };
        var close = new Button { Content = "Close", IsCancel = true };
        var status = new TextBlock
        {
            Text = archives.Count == 0 ? "No local evaluations. Open an exported evaluation folder to review it here." : "",
            TextWrapping = TextWrapping.Wrap
        };
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { review, open, folder, close })
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            actions.Children.Add(button);
        }
        Grid.SetRow(actions, 1);
        Grid.SetRow(status, 2);
        Content = new Grid { Margin = new Thickness(16), RowDefinitions = new("*,Auto,Auto"), RowSpacing = 8,
            Children = { list, actions, status } };

        list.SelectionChanged += (_, _) => review.IsEnabled = list.SelectedItem is Entry;
        review.Click += (_, _) =>
        {
            if (list.SelectedItem is Entry entry) Close(entry.Archive);
        };
        open.Click += async (_, _) =>
        {
            try
            {
                var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Open a bot evaluation archive"
                });
                using var item = selected.SingleOrDefault();
                if (item?.TryGetLocalPath() is not { } path) return;
                var archive = await Task.Run(() => BotEvaluationArchive.Open(path));
                if (IsVisible) Close(archive);
            }
            catch (Exception error) { if (IsVisible) status.Text = error.Message; }
        };
        folder.Click += (_, _) =>
        {
            try { showFolder(); }
            catch (Exception error) { status.Text = error.Message; }
        };
        close.Click += (_, _) => Close();
    }
}
