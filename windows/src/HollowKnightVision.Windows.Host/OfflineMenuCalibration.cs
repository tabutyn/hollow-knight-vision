using System.Text.Json;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

internal static class OfflineMenuCalibration
{
    internal const string Flag = "--calibrate-menu-stencils";

    internal static int Run(string[] arguments, TextWriter output, TextWriter errors)
    {
        string? examples = null, destination = null;
        for (int i = 0; i < arguments.Length; i++)
        {
            var option = arguments[i].Split('=', 2);
            if (option is [Flag]) continue;
            var value = option.Length == 2 ? option[1] :
                i + 1 < arguments.Length && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal) ? arguments[++i] : null;
            if (string.IsNullOrWhiteSpace(value) ||
                !((option[0] == "--menu-stencil-examples" && examples is null) ||
                  (option[0] == "--menu-stencil-calibration-output" && destination is null)))
            {
                errors.WriteLine($"Expected {Flag} [--menu-stencil-examples=PATH] [--menu-stencil-calibration-output=PATH].");
                return 64;
            }
            if (option[0] == "--menu-stencil-examples") examples = value;
            else destination = value;
        }

        try
        {
            examples ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HollowKnightVision", "labeling-v1", "examples");
            examples = Path.TrimEndingDirectorySeparator(Path.GetFullPath(examples));
            destination = Path.GetFullPath(destination ?? MenuStencilCalibration.WritablePath(examples));
            var report = MenuStencilCalibrationGenerator.Run(examples, destination);
            output.WriteLine($"Menu stencil calibration scenes={report.SceneCount} measuredStates={report.MeasuredStateCount} "
                + $"derivedStates={report.DerivedStateCount} accepted={report.AcceptedMatchCount} rejected={report.RejectedMatchCount} "
                + $"candidates={report.FullScreenCandidateCount} output={destination}");
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or ArgumentException or OverflowException or MenuStencilCatalogUnavailableException)
        {
            errors.WriteLine($"Menu stencil calibration failed. {error.Message}");
            return 1;
        }
    }
}
