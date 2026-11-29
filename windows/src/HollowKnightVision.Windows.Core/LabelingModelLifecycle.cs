namespace HollowKnightVision.Windows.Core;

/// <summary>The dashboard's model lifecycle, independent of WPF and live game state.</summary>
public sealed class LabelingModelLifecycle(LabelingModelReviewStore reviews, LabelingModelVersionStore versions)
{
    // The configured application support folder may itself be a relocated library.
    // Resolve that folder before appending any store, run, or manifest components.
    public static string ResolveSupportRoot(string supportRoot)
    {
        var directory = new DirectoryInfo(supportRoot);
        try
        {
            if (directory.Exists && directory.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo target
                && target.Exists)
                return target.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Keep model-store error handling available when the target cannot be read.
        }
        return directory.FullName;
    }

    public IReadOnlyList<LabelingModelCandidate> Candidates { get; private set; } = [];
    public void Refresh()
    {
        var candidates = reviews.LoadCandidates();
        versions.SynchronizeCandidates(candidates);
        versions.ReconcileDevelopmentCandidates(candidates);
        Candidates = candidates;
    }
    public LabelingModelCandidate? Latest(string classIdentifier = LabelingModelVersionStore.SharedObjectModel) =>
        Candidates.LastOrDefault(candidate => candidate.Summary.ClassIdentifier == classIdentifier);

    // Mac's dashboard does this on appearance and after a completed training run.
    public void PromoteLatest(string classIdentifier = LabelingModelVersionStore.SharedObjectModel)
    {
        if (Latest(classIdentifier) is { } candidate) Promote(candidate);
    }
    public void Promote(LabelingModelCandidate candidate)
    {
        if (!string.Equals(candidate.Summary.ModelFormat, "onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Windows requires an ONNX export; a Core ML model cannot be activated here.");
        versions.Promote(candidate);
    }
    public string ActiveVersionName(string classIdentifier = LabelingModelVersionStore.SharedObjectModel) =>
        versions.ActiveSelection(classIdentifier) is { } major ? $"v{major}.0" : "Default";
    public string? TrainingCheckpointPath(string classIdentifier = LabelingModelVersionStore.SharedObjectModel) =>
        versions.TrainingCheckpointPath(classIdentifier, Candidates);
    public string[] ActiveRunDirectories() => versions.ActiveModelArtifacts()
        .Select(artifact => Path.GetDirectoryName(artifact.ModelPath)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<LabelingActiveModelArtifact> ActiveArtifacts() => versions.ActiveModelArtifacts();
    public bool HasTrainedGameplayModel(IReadOnlySet<Guid> exampleIds) => versions.HasTrainedGameplayModel(exampleIds, Candidates);
}
