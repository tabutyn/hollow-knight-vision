using System.IO;
using HollowKnightVision.Windows.Core;
using Tesseract;

namespace HollowKnightVision.Windows.App;

internal sealed class WindowsGameTextRecognition : IDisposable
{
    // Sparse recognition often reads textured scenery as low-confidence text.
    private const double MinimumLineConfidence = .35;
    private readonly string dataRoot = Path.Combine(AppContext.BaseDirectory, "game-text", "tessdata");
    private TesseractEngine? engine;
    private string? loadedLanguage;

    internal static string DataLanguage(string language) => GameTextImage.DataLanguage(language);

    internal IReadOnlyList<GameTextLine> Read(BgraFrame frame, string language)
    {
        var dataLanguage = DataLanguage(language);
        if (loadedLanguage != dataLanguage || engine is null)
        {
            Dispose();
            if (!File.Exists(Path.Combine(dataRoot, dataLanguage + ".traineddata")))
                throw new FileNotFoundException("Game text language data is missing from the Vision installation.");
            engine = new(dataRoot, dataLanguage, EngineMode.LstmOnly, [], new Dictionary<string, object>
            {
                ["load_system_dawg"] = false,
                ["load_freq_dawg"] = false
            }, false);
            engine.SetVariable("user_defined_dpi", 150);
            loadedLanguage = dataLanguage;
        }

        using var image = Pix.LoadFromMemory(GameTextImage.Encode(frame).Pixels);
        using var page = engine.Process(image, PageSegMode.SparseText);
        using var iterator = page.GetIterator();
        iterator.Begin();
        var lines = new List<GameTextLine>();
        do
        {
            const PageIteratorLevel level = PageIteratorLevel.TextLine;
            var text = iterator.GetText(level)?.Trim();
            if (string.IsNullOrEmpty(text) || !iterator.TryGetBoundingBox(level, out var bounds)) continue;
            var confidence = iterator.GetConfidence(level) / 100d;
            if (!double.IsFinite(confidence) || confidence < MinimumLineConfidence) continue;
            var normalized = new StencilRect(bounds.X1 / (double)image.Width, bounds.Y1 / (double)image.Height,
                bounds.Width / (double)image.Width, bounds.Height / (double)image.Height);
            lines.Add(new(lines.Count + 1, text, normalized, confidence));
        } while (iterator.Next(PageIteratorLevel.TextLine));
        return lines;
    }

    public void Dispose()
    {
        engine?.Dispose();
        engine = null;
        loadedLanguage = null;
    }
}
