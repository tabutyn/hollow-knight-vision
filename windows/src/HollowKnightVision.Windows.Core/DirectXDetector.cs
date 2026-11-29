#if WINDOWS
using Windows.AI.MachineLearning;

namespace HollowKnightVision.Windows.Core;

/// <summary>One Windows ML session per detector. The caller serializes binding and evaluation.</summary>
internal sealed class DirectXDetector : IDisposable
{
    private readonly LearningModel model;
    private readonly LearningModelSession session;
    private readonly LearningModelBinding binding;
    private static readonly long[] ImageShape = [1, 3, FrameGeometry.ReferenceHeight, FrameGeometry.ReferenceWidth];

    internal DirectXDetector(string path)
    {
        model = LearningModel.LoadFromFilePath(path);
        try
        {
            var device = new LearningModelDevice(LearningModelDeviceKind.DirectXHighPerformance);
            session = new LearningModelSession(model, device);
            try { binding = new LearningModelBinding(session); }
            catch { session.Dispose(); throw; }
        }
        catch { model.Dispose(); throw; }
    }

    internal (float[] Scores, long[] ScoreShape, float[] Boxes, long[] BoxShape) Evaluate(float[] image)
    {
        using var input = TensorFloat.CreateFromShapeArrayAndDataArray(ImageShape, image);
        binding.Bind("image", input);
        var result = session.Evaluate(binding, string.Empty);
        using var scores = (TensorFloat)result.Outputs["scores"];
        using var boxes = (TensorFloat)result.Outputs["boxes"];
        return (scores.GetAsVectorView().ToArray(), scores.Shape.ToArray(),
            boxes.GetAsVectorView().ToArray(), boxes.Shape.ToArray());
    }

    public void Dispose()
    {
        session.Dispose();
        model.Dispose();
    }
}
#endif
