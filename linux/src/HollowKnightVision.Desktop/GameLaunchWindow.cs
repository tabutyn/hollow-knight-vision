using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed record LinuxGameLaunch(GameRuntimeMode Mode, string Executable, bool Standalone)
{
    internal static LinuxGameLaunch Resolve(GameRuntimeMode mode, string? path, bool standalone)
    {
        var modded = mode == GameRuntimeMode.Modded;
        var executable = string.IsNullOrWhiteSpace(path)
            ? HollowKnightGameLauncher.FindCompatibleExecutable(modded, standalone: standalone)
                ?? throw new FileNotFoundException($"No compatible {mode.ToString().ToLowerInvariant()} installation was found. Choose its executable.")
            : HollowKnightGameLauncher.ResolveExecutable(Directory.Exists(path)
                ? Path.Combine(path, "hollow_knight.x86_64") : path);
        executable = HollowKnightGameLauncher.CanonicalLinuxPath(executable);
        if (!string.Equals(Path.GetFileName(executable), "hollow_knight.x86_64", StringComparison.Ordinal)
            || !File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "UnityPlayer.so")))
            throw new InvalidOperationException("Choose the native Linux Hollow Knight executable, hollow_knight.x86_64.");
        HollowKnightGameLauncher.ValidateInstallation(executable, modded);
        if (standalone && HollowKnightGameLauncher.UsesLinuxSteam(executable))
            throw new InvalidOperationException("Choose a licensed standalone installation outside the Steam library.");
        return new(mode, executable, standalone);
    }
}

internal sealed class GameLaunchWindow : Window
{
    private readonly TextBox executable;
    private readonly CheckBox standalone;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button normal = new() { Content = "Normal" };
    private readonly Button modded = new() { Content = "Modded", Classes = { "primary" } };
    private readonly Button browse = new() { Content = "Browse…" };
    private readonly Button close = new() { Content = "Close", IsCancel = true };
    private bool busy;

    internal GameLaunchWindow(string? path, bool launchStandalone)
    {
        Title = "Launch Hollow Knight";
        Width = 605;
        MinWidth = 430;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        executable = new()
        {
            Text = path,
            Watermark = "Use a discovered installation",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        standalone = new() { Content = "Launch a standalone copy without Steam", IsChecked = launchStandalone };
        var source = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { executable, browse } };
        Grid.SetColumn(browse, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { normal, modded, close } };
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Normal uses the stock game. Modded requires the Vision input receiver.", TextWrapping = TextWrapping.Wrap },
                source, standalone, actions, status
            }
        };
        normal.Click += async (_, _) => await SelectAsync(GameRuntimeMode.Normal);
        modded.Click += async (_, _) => await SelectAsync(GameRuntimeMode.Modded);
        browse.Click += async (_, _) => await BrowseAsync();
        close.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = busy;
    }

    private async Task BrowseAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose the native Hollow Knight executable",
                FileTypeFilter = [new("Hollow Knight for Linux") { Patterns = ["*.x86_64"] }]
            });
            using var file = files.SingleOrDefault();
            if (file?.TryGetLocalPath() is { } path) executable.Text = path;
        }
        catch (Exception error) { status.Text = error.Message; }
    }

    private async Task SelectAsync(GameRuntimeMode mode)
    {
        var path = executable.Text?.Trim();
        var direct = standalone.IsChecked == true;
        SetBusy(true);
        status.Text = "Checking the installation…";
        try
        {
            var selection = await Task.Run(() => LinuxGameLaunch.Resolve(mode, path, direct));
            SetBusy(false);
            Close(selection);
        }
        catch (Exception error) { status.Text = error.Message; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        normal.IsEnabled = modded.IsEnabled = browse.IsEnabled = close.IsEnabled
            = executable.IsEnabled = standalone.IsEnabled = !value;
    }
}
