using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal static class LinuxGameTextRecognition
{
    private sealed record Word(string Text, int Left, int Top, int Right, int Bottom, double Confidence);

    internal static async Task<IReadOnlyList<GameTextLine>> ReadAsync(BgraFrame frame, string language, CancellationToken token)
    {
        var (pixels, width, height) = GameTextImage.Encode(frame);
        var dataLanguage = GameTextImage.DataLanguage(language);
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "tesseract");
        var start = new ProcessStartInfo(File.Exists(local) ? local : "tesseract")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "stdin", "stdout", "-l", dataLanguage, "--oem", "1", "--psm", "11",
                     "--dpi", "150", "-c", "load_system_dawg=0", "-c", "load_freq_dawg=0", "tsv" })
            start.ArgumentList.Add(argument);
        start.Environment["OMP_THREAD_LIMIT"] = "1";

        using var process = Start(start);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var limit = deadline.Token;
        var output = process.StandardOutput.ReadToEndAsync(limit);
        var errors = process.StandardError.ReadToEndAsync(limit);
        try
        {
            var send = WriteImageAsync(process.StandardInput.BaseStream, pixels, limit);
            await Task.WhenAll(send, output, errors, process.WaitForExitAsync(limit)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Tesseract could not read {dataLanguage}. {(await errors.ConfigureAwait(false)).Trim()}");
            if (await send.ConfigureAwait(false) is { } writeError) throw writeError;
            return Parse(await output.ConfigureAwait(false), width, height, dataLanguage);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Tesseract took longer than eight seconds.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }

    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new IOException("Could not start Tesseract."); }
        catch (Win32Exception e) when (e.NativeErrorCode == 2)
        { throw new FileNotFoundException("Install Tesseract and the game's language data to read game text.", e); }
    }

    private static async Task<IOException?> WriteImageAsync(Stream stream, byte[] pixels, CancellationToken token)
    {
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(pixels, token).ConfigureAwait(false);
            }
            return null;
        }
        catch (IOException e) { return e; }
    }

    private static GameTextLine[] Parse(string tsv, int width, int height, string language)
    {
        var lines = new Dictionary<(int Page, int Block, int Paragraph, int Line), List<Word>>();
        using var reader = new StringReader(tsv);
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t', 12);
            if (fields is not ["5", var page, var block, var paragraph, var line, _, var x, var y, var w, var h,
                    var confidence, var text] || string.IsNullOrWhiteSpace(text)
                || !Integer(page, out var pageId) || !Integer(block, out var blockId)
                || !Integer(paragraph, out var paragraphId) || !Integer(line, out var lineId)
                || !Integer(x, out var left) || !Integer(y, out var top)
                || !Integer(w, out var wordWidth) || !Integer(h, out var wordHeight)
                || left < 0 || top < 0 || wordWidth <= 0 || wordHeight <= 0
                || wordWidth > width - left || wordHeight > height - top
                || !double.TryParse(confidence, NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
                || score is not (>= 0 and <= 100)) continue;
            var key = (pageId, blockId, paragraphId, lineId);
            if (!lines.TryGetValue(key, out var words)) lines.Add(key, words = []);
            words.Add(new(text.Trim(), left, top, left + wordWidth, top + wordHeight, score / 100));
        }

        var result = new List<GameTextLine>();
        var separator = language is "jpn" or "chi_sim" or "chi_tra" ? "" : " ";
        foreach (var words in lines.Values)
        {
            var confidence = words.Average(word => word.Confidence);
            if (confidence < .35) continue;
            var left = words.Min(word => word.Left);
            var top = words.Min(word => word.Top);
            var bounds = new StencilRect(left / (double)width, top / (double)height,
                (words.Max(word => word.Right) - left) / (double)width,
                (words.Max(word => word.Bottom) - top) / (double)height);
            result.Add(new(result.Count + 1, string.Join(separator, words.Select(word => word.Text)), bounds, confidence));
        }
        return result.ToArray();

        static bool Integer(string value, out int result) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }
}
