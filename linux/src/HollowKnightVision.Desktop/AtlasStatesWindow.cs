using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal enum AtlasStateAction { Save, New, Load, Delete }

internal sealed class AtlasStatesWindow : Window
{
    internal sealed record Entry(AtlasSavedState? State, string Name, long? Bytes, bool HasMap)
    {
        public override string ToString()
        {
            var size = Bytes switch
            {
                null => "Size unavailable",
                < 1024 => $"{Bytes:N0} B",
                < 1048576 => $"{Bytes / 1024d:N1} KiB",
                _ => $"{Bytes / 1048576d:N1} MiB"
            };
            return State is { } state ? $"{Name} · {size} · {state.CreatedAt.ToLocalTime():g}" : $"{Name} · {size}";
        }
    }

    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListBox states = new();
    private readonly TextBox name = new() { Watermark = "State name" };
    private readonly Button save = new() { Content = "Save state", Classes = { "primary" } };
    private readonly Button create = new() { Content = "New Atlas" };
    private readonly Button load = new() { Content = "Load" };
    private readonly Button delete = new() { Content = "Delete…" };
    private readonly Button close = new() { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
    private Entry? activeEntry;
    private bool busy;

    internal AtlasStatesWindow(string domain, Func<AtlasStateAction, Entry?, string, Task> run)
    {
        Title = $"{domain} Atlas states";
        Width = 635;
        Height = 470;
        MinWidth = 440;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(states, "Atlas states");
        AutomationProperties.SetName(name, "New state name");
        var saveRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { name, save } };
        Grid.SetColumn(save, 1);
        var actions = new WrapPanel();
        foreach (var button in new[] { create, load, delete, close })
        {
            button.Margin = new Thickness(0, 0, 8, 4);
            actions.Children.Add(button);
        }
        var layout = new Grid { Margin = new Thickness(20), RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 10 };
        Grid.SetRow(states, 1);
        Grid.SetRow(actions, 2);
        layout.Children.Add(saveRow);
        layout.Children.Add(states);
        layout.Children.Add(actions);
        var receipt = new ScrollViewer { Height = 46, Content = status };
        Grid.SetRow(receipt, 3);
        layout.Children.Add(receipt);
        Content = layout;

        states.SelectionChanged += (_, _) => RefreshActions();
        name.TextChanged += (_, _) => RefreshActions();
        save.Click += async (_, _) => await run(AtlasStateAction.Save, null, name.Text?.Trim() ?? "");
        create.Click += async (_, _) => await run(AtlasStateAction.New, null, "");
        load.Click += async (_, _) => await run(AtlasStateAction.Load, states.SelectedItem as Entry, "");
        delete.Click += async (_, _) => await run(AtlasStateAction.Delete, states.SelectedItem as Entry, "");
        close.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = busy;
        SetBusy(true, "Reading Atlas states…");
    }

    internal bool IsBusy => busy;

    internal void SetEntries(Entry[] rows)
    {
        var prior = (states.SelectedItem as Entry)?.State?.Id;
        activeEntry = rows[0];
        states.ItemsSource = rows;
        states.SelectedItem = prior is { } id ? rows.FirstOrDefault(row => row.State?.Id == id) ?? activeEntry : activeEntry;
        RefreshActions();
    }

    internal void SetBusy(bool value, string message)
    {
        busy = value;
        status.Text = message;
        RefreshActions();
    }

    internal void ResetName() => name.Text = "";

    internal Task<bool> ConfirmDeleteAsync(Entry entry)
    {
        var remove = new Button { Content = "Delete" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Delete Atlas", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"Permanently delete {entry.Name} and its registered images?", TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal,
                        Spacing = 8, Children = { cancel, remove }
                    }
                }
            }
        };
        remove.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(this);
    }

    private void RefreshActions()
    {
        var selected = states.SelectedItem as Entry;
        name.IsEnabled = !busy && activeEntry?.HasMap == true;
        save.IsEnabled = name.IsEnabled && !string.IsNullOrWhiteSpace(name.Text);
        create.IsEnabled = !busy;
        load.IsEnabled = !busy && selected?.State is not null;
        delete.IsEnabled = !busy && selected?.HasMap == true;
        close.IsEnabled = !busy;
    }
}
