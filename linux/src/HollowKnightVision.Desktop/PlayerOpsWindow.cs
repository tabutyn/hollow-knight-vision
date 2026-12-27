using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal enum PlayerToolAction { Query, Apply, Invincibility, Randomize, RestoreEnemies, ResetRoom }

internal sealed class PlayerOpsWindow : Window
{
    private static readonly string[] FieldNames = ["Max health", "Health", "Lifeblood", "Mana", "Extra mana slots", "Geo"];
    private readonly TextBox[] fields = FieldNames.Select(_ => new TextBox { MinWidth = 95 }).ToArray();
    private readonly CheckBox invincible = new() { Content = "Invincible" };
    private readonly CheckBox afterLabel = new() { Content = "Randomize after saving gameplay labels" };
    private readonly Button load = new() { Content = "Load current" };
    private readonly Button apply = new() { Content = "Apply", IsDefault = true, Classes = { "primary" } };
    private readonly Button randomize = new() { Content = "Randomize now" };
    private readonly Button restore = new() { Content = "Restore enemies" };
    private readonly Button reset = new() { Content = "Reset room" };
    private readonly Button close = new() { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private bool loadingState, busy, available, canReset, hasState, confirmedInvincibility;

    internal PlayerOpsWindow(bool randomizeAfterLabel, Action<bool> savePreference, Action<PlayerToolAction> run)
    {
        Title = "Player tools";
        Width = 500;
        MinWidth = 360;
        CanResize = true;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var values = new Grid { ColumnDefinitions = new("*,Auto"), RowSpacing = 6, ColumnSpacing = 14 };
        for (var index = 0; index < FieldNames.Length; index++)
        {
            values.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = FieldNames[index], VerticalAlignment = VerticalAlignment.Center };
            var field = fields[index];
            AutomationProperties.SetName(field, FieldNames[index]);
            Grid.SetRow(label, index);
            Grid.SetRow(field, index);
            Grid.SetColumn(field, 1);
            values.Children.Add(label);
            values.Children.Add(field);
        }
        afterLabel.IsChecked = randomizeAfterLabel;
        var stateActions = new WrapPanel { Children = { load, apply, randomize } };
        var roomActions = new WrapPanel { Children = { restore, reset } };
        foreach (var button in new[] { load, apply, randomize, restore, reset }) button.Margin = new Thickness(0, 0, 6, 4);
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 10,
                Children =
                {
                    values, invincible, stateActions, roomActions,
                    new TextBlock { Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap,
                        Text = "Reset room returns to the entrance and starts empty active maps. Previous maps are kept." },
                    afterLabel, status, close
                }
            }
        };
        load.Click += (_, _) => run(PlayerToolAction.Query);
        apply.Click += (_, _) => run(PlayerToolAction.Apply);
        randomize.Click += (_, _) => run(PlayerToolAction.Randomize);
        restore.Click += (_, _) => run(PlayerToolAction.RestoreEnemies);
        reset.Click += (_, _) => run(PlayerToolAction.ResetRoom);
        close.Click += (_, _) => Close();
        invincible.IsCheckedChanged += (_, _) =>
        {
            if (!loadingState) run(PlayerToolAction.Invincibility);
        };
        afterLabel.IsCheckedChanged += (_, _) => savePreference(afterLabel.IsChecked == true);
        RefreshButtons();
    }

    internal bool WantsInvincibility => invincible.IsChecked == true;

    internal PlayerTestState? ReadDraft()
    {
        var values = new int[fields.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            if (int.TryParse(fields[index].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out values[index])) continue;
            SetStatus($"Enter a whole number for {FieldNames[index].ToLowerInvariant()}.");
            fields[index].Focus();
            return null;
        }
        return new PlayerTestState(values[0], values[1], values[2], values[3], values[4], values[5], WantsInvincibility).Normalized();
    }

    internal void SetPlayerState(PlayerTestState state, bool updateDraft = true)
    {
        if (updateDraft)
        {
            int[] values = [state.MaxHealth, state.Health, state.LifebloodSeed, state.Mana, state.ExtraManaSlots, state.Geo];
            for (var index = 0; index < fields.Length; index++) fields[index].Text = values[index].ToString(CultureInfo.InvariantCulture);
        }
        hasState = true;
        confirmedInvincibility = state.Invincible;
        RestoreInvincibility();
        RefreshButtons();
    }

    internal void RestoreInvincibility()
    {
        loadingState = true;
        invincible.IsChecked = confirmedInvincibility;
        loadingState = false;
    }

    internal void ResetState()
    {
        hasState = false;
        confirmedInvincibility = false;
        foreach (var field in fields) field.Text = "";
        RestoreInvincibility();
        RefreshButtons();
    }

    internal void SetAvailability(bool ready, bool resetReady, bool working)
    {
        if ((available, canReset, busy) == (ready, resetReady, working)) return;
        (available, canReset, busy) = (ready, resetReady, working);
        RefreshButtons();
    }

    internal void SetStatus(string message) => status.Text = message;

    private void RefreshButtons()
    {
        load.IsEnabled = randomize.IsEnabled = restore.IsEnabled = available && !busy;
        reset.IsEnabled = canReset && !busy;
        close.IsEnabled = !busy;
        apply.IsEnabled = invincible.IsEnabled = available && hasState && !busy;
        foreach (var field in fields) field.IsEnabled = apply.IsEnabled;
    }
}
