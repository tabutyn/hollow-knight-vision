using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Dialogs;
using Avalonia.Markup.Xaml;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal record DesktopOptions(string SupportRoot, string TrainingRuntimeRoot, string HostExecutable,
    string PackageRoot, string? NotebookTrace, bool AutomationControl)
{
    internal GameRuntimeMode? GameMode { get; init; }
    internal string? GamePath { get; init; }
    internal bool Standalone { get; init; }
    internal GroundFrameAudits? GroundAudits { get; init; }
    internal IReadOnlyDictionary<string, string> BuildInfo { get; init; } = new Dictionary<string, string>();

    internal static DesktopOptions Parse(string[] arguments)
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var support = Path.Combine(Path.IsPathFullyQualified(dataHome ?? "")
            ? dataHome!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
            "HollowKnightVision");
        var runtimeOverride = Environment.GetEnvironmentVariable("HKV_TRAINING_ENV");
        var trainingRuntime = string.IsNullOrEmpty(runtimeOverride)
            ? Path.Combine(support, "training-v1", "runtime", "linux")
            : Path.GetFullPath(runtimeOverride);
        var baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var parentDirectory = Path.GetDirectoryName(baseDirectory);
        var packageRoot = Path.GetFileName(baseDirectory) == "desktop" && parentDirectory is not null
            ? parentDirectory
            : baseDirectory;
        var host = Path.Combine(packageRoot, "hollow-knight-vision");
        string? trace = null;
        var automationControl = false;
        GameRuntimeMode? mode = null;
        string? gamePath = null;
        var standalone = false;
        var auditOptions = new List<string>();
        for (var i = 0; i < arguments.Length; i++)
        {
            var option = arguments[i];
            if (option == HollowKnightVisionLaunchOptions.AutomationControlFlag)
            {
                automationControl = true;
                continue;
            }
            if (option == "--standalone")
            {
                standalone = true;
                continue;
            }
            var equals = option.IndexOf('=');
            var value = equals >= 0 ? option[(equals + 1)..]
                : ++i < arguments.Length ? arguments[i] : throw new ArgumentException($"Missing value after {option}.");
            if (equals >= 0) option = option[..equals];
            switch (option)
            {
                case "--support": support = value; break;
                case "--host": host = value; break;
                case "--notebook-trace": trace = Path.GetFullPath(value); break;
                case "--ground-audit-directory":
                case "--ground-raw-audit-directory":
                    auditOptions.Add($"{option}={Path.GetFullPath(value)}");
                    break;
                case "--game-path" when gamePath is null: gamePath = Path.GetFullPath(value); break;
                case "--game-mode" when mode is null:
                    mode = value.ToLowerInvariant() switch
                    {
                        "normal" => GameRuntimeMode.Normal,
                        "modded" => GameRuntimeMode.Modded,
                        _ => throw new ArgumentException("--game-mode requires normal or modded.")
                    };
                    break;
                default: throw new ArgumentException($"Unknown desktop option {option}.");
            }
        }
        return new(LabelingModelLifecycle.ResolveSupportRoot(support), trainingRuntime, Path.GetFullPath(host),
            packageRoot, trace, automationControl)
        {
            GameMode = mode,
            GamePath = gamePath,
            Standalone = standalone,
            GroundAudits = GroundFrameAudits.Launch(auditOptions),
            BuildInfo = ReplayProvenance.ReadBuildInfo(packageRoot)
        };
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This desktop executable requires Linux.");
            return 2;
        }
        try
        {
            App.Options = DesktopOptions.Parse(args);
            return AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .UseManagedSystemDialogs()
                .StartWithClassicDesktopLifetime([]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}

public sealed partial class App : Application
{
    internal static DesktopOptions Options { get; set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
