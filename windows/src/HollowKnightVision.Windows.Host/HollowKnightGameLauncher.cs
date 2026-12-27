using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HollowKnightVision.Windows.Host;

public static partial class HollowKnightGameLauncher
{
    private const string SteamAppId = "367520";
    private const string RelativeGamePath = @"steamapps\common\Hollow Knight\hollow_knight.exe";

    public static string ResolveExecutable(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full)) throw new FileNotFoundException("Hollow Knight executable not found.", full);
            return full;
        }

        foreach (var candidate in CandidateExecutables())
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException(
            "Hollow Knight executable not found. Pass --game-path PATH.");
    }

    public static void ValidateInstallation(string executable, bool requireModded)
    {
        var gameRoot = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var managed = Path.Combine(gameRoot, "hollow_knight_Data", "Managed");
        var gameAssembly = Path.Combine(managed, "Assembly-CSharp.dll");
        if (!File.Exists(gameAssembly))
        {
            throw new InvalidOperationException(
                "The selected path is not a complete Hollow Knight installation.");
        }
        var loader = Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll");
        var receiver = ReceiverAssembly(executable);
        if (!requireModded && (File.Exists(loader) || File.Exists(receiver)))
        {
            throw new InvalidOperationException(
                "Normal mode requires an unmodified Hollow Knight installation. " +
                "Choose a stock executable with --game-path.");
        }
        if (requireModded && (!File.Exists(loader) || !File.Exists(receiver)))
        {
            throw new InvalidOperationException(
                "Modded mode requires the matching Modding API loader and " +
                "HollowKnightVisionInputReceiver. Choose that executable with --game-path.");
        }
    }

    internal static string ReceiverAssembly(string executable) => Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(executable))!, "hollow_knight_Data", "Managed",
        "Mods", "HollowKnightVisionInputReceiver", "HollowKnightVisionInputReceiver.dll");

    public static string? FindCompatibleExecutable(
        bool requireModded,
        string? explicitPath = null,
        IEnumerable<string>? additionalCandidates = null,
        bool standalone = false)
    {
        IEnumerable<string> candidates;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            candidates = File.Exists(full) ? [full] : [];
        }
        else
        {
            candidates = (additionalCandidates ?? []).Concat(CandidateExecutables());
        }
        foreach (var candidate in candidates
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Where(candidate => !IsDisabledBackup(candidate))
            .Where(candidate => !standalone || !OperatingSystem.IsLinux()
                || !(UsesLinuxSteam(candidate) || IsLinuxSteamCopy(candidate)))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                ValidateInstallation(candidate, requireModded);
                return candidate;
            }
            catch (InvalidOperationException)
            {
                // This candidate belongs to the other mode or is incomplete.
            }
        }
        return null;
    }

    private static bool IsDisabledBackup(string candidate) =>
        Path.GetFullPath(candidate)
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(component => component.EndsWith(
                ".hkv-disabled",
                StringComparison.OrdinalIgnoreCase));

    public static Process Start(string? explicitPath = null, bool standalone = false)
    {
        var executable = ResolveExecutable(explicitPath);
        if (OperatingSystem.IsLinux()) return StartLinux(executable, standalone);
        var steam = ResolveSteamExecutable();
        if (!standalone && steam is not null && IsSteamInstallation(executable))
        {
            return Process.Start(new ProcessStartInfo(steam)
            {
                Arguments = $"-applaunch {SteamAppId}",
                WorkingDirectory = Path.GetDirectoryName(steam)!,
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("Steam did not start Hollow Knight.");
        }
        return Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = true
        }) ?? throw new InvalidOperationException("Windows did not start Hollow Knight.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static Process StartLinux(string executable, bool standalone)
    {
        if ((File.GetUnixFileMode(executable) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute)) == 0)
            throw new InvalidOperationException("The native Hollow Knight executable is not executable.");
        var steam = UsesLinuxSteam(executable);
        if (standalone && (steam || IsLinuxSteamCopy(executable)))
            throw new InvalidOperationException("This Hollow Knight installation came from Steam. Choose a licensed standalone copy.");
        var launch = new ProcessStartInfo(steam ? "steam" : executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false
        };
        if (standalone)
        {
            foreach (var variable in new[] { "SteamAppId", "SteamGameId", "SteamOverlayGameId", "STEAM_COMPAT_APP_ID",
                "STEAM_COMPAT_DATA_PATH", "STEAM_COMPAT_CLIENT_INSTALL_PATH" })
                launch.Environment.Remove(variable);
        }
        else if (steam)
        {
            launch.ArgumentList.Add("-applaunch");
            launch.ArgumentList.Add(SteamAppId);
        }
        else if (File.Exists(Path.Combine(launch.WorkingDirectory, "hollow_knight_Data", "Plugins",
            "libsteam_api.so")) || File.Exists(Path.Combine(launch.WorkingDirectory, "steam_appid.txt")))
        {
            launch.Environment["SteamAppId"] = SteamAppId;
            launch.Environment["SteamGameId"] = SteamAppId;
        }
        return Process.Start(launch) ?? throw new InvalidOperationException("Linux did not start Hollow Knight.");
    }

    public static bool UsesLinuxSteam(string executable) =>
        LinuxSteamLibraries().Any(library =>
            File.Exists(Path.Combine(library, "steamapps", $"appmanifest_{SteamAppId}.acf"))
            && string.Equals(CanonicalLinuxPath(executable), CanonicalLinuxPath(LinuxSteamGame(library)), StringComparison.Ordinal));

    private static bool IsLinuxSteamCopy(string executable)
    {
        var folder = Path.GetDirectoryName(CanonicalLinuxPath(executable))!;
        var receipt = new FileInfo(Path.Combine(folder, "hkv-game-install.json"));
        try
        {
            if (!receipt.Exists || receipt.Length > 64 * 1024) return false;
            using var stream = receipt.OpenRead();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.True
                && root.TryGetProperty("steamLibrarySource", out var steam) && steam.ValueKind == JsonValueKind.True;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static string CanonicalLinuxPath(string path)
    {
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path)!;
        var result = root;
        var entries = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < entries.Length; index++)
        {
            var next = Path.Combine(result, entries[index]);
            FileSystemInfo item = index == entries.Length - 1 ? new FileInfo(next) : new DirectoryInfo(next);
            result = item.LinkTarget is null ? next : item.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? next;
        }
        return result;
    }

    private static string LinuxSteamGame(string library) => Path.Combine(
        library, "steamapps", "common", "Hollow Knight", "hollow_knight.x86_64");

    private static IEnumerable<string> LinuxSteamLibraries()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var roots = new[]
        {
            Path.Combine(Path.IsPathFullyQualified(dataHome ?? "") ? dataHome! : Path.Combine(home, ".local", "share"), "Steam"),
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam")
        };
        foreach (var root in roots)
        {
            yield return root;
            var librariesPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(librariesPath)) continue;
            foreach (Match match in LibraryPathRegex().Matches(File.ReadAllText(librariesPath)))
            {
                var library = match.Groups[1].Value;
                if (Path.IsPathFullyQualified(library)) yield return library;
            }
        }
    }

    private static bool IsSteamInstallation(string executable) => executable.Contains(
        $"{Path.DirectorySeparatorChar}steamapps{Path.DirectorySeparatorChar}common"
            + $"{Path.DirectorySeparatorChar}Hollow Knight{Path.DirectorySeparatorChar}",
        StringComparison.OrdinalIgnoreCase);

    private static string? ResolveSteamExecutable()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var (steamExe, steamPath) = ReadSteamRegistryPaths();
        var candidates = new[]
        {
            steamExe?.Replace('/', Path.DirectorySeparatorChar),
            string.IsNullOrWhiteSpace(steamPath) ? null : Path.Combine(steamPath, "steam.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Steam", "steam.exe")
        };
        return candidates.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static (string? Executable, string? Directory) ReadSteamRegistryPaths()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return (key?.GetValue("SteamExe") as string, key?.GetValue("SteamPath") as string);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Steam's registration is optional. Continue checking the standard install locations.
            return (null, null);
        }
    }

    private static IEnumerable<string> CandidateExecutables()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var library in LinuxSteamLibraries().Distinct(StringComparer.Ordinal))
                yield return LinuxSteamGame(library);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, "Games", "Hollow Knight", "hollow_knight.x86_64");
            yield return Path.Combine(home, "Games", "Hollow Knight Modded", "hollow_knight.x86_64");
            yield break;
        }

        yield return @"D:\Games\Hollow Knight\hollow_knight.exe";
        yield return @"D:\Modded\Hollow Knight\hollow_knight.exe";
        yield return @"D:\SteamLibrary\steamapps\common\Hollow Knight\hollow_knight.exe";
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Steam", RelativeGamePath);

        if (!OperatingSystem.IsWindows()) yield break;
        var (_, steamPath) = ReadSteamRegistryPaths();
        if (!string.IsNullOrWhiteSpace(steamPath))
        {
            yield return Path.Combine(steamPath, RelativeGamePath);
            var librariesPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(librariesPath))
            {
                foreach (Match match in LibraryPathRegex().Matches(File.ReadAllText(librariesPath)))
                {
                    var root = match.Groups[1].Value.Replace("\\\\", "\\");
                    if (!string.IsNullOrWhiteSpace(root))
                        yield return Path.Combine(root, RelativeGamePath);
                }
            }
        }

        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady))
        {
            yield return Path.Combine(drive.RootDirectory.FullName,
                "Games", "Hollow Knight", "hollow_knight.exe");
            yield return Path.Combine(drive.RootDirectory.FullName,
                "Modded", "Hollow Knight", "hollow_knight.exe");
            yield return Path.Combine(drive.RootDirectory.FullName,
                "SteamLibrary", RelativeGamePath);
        }
    }

    [GeneratedRegex("\\\"path\\\"\\s+\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryPathRegex();
}
