using System.Text;

namespace HollowKnightVision.Windows.Core;

public static class GameTextImage
{
    public static string DataLanguage(string language) => language switch
    {
        "en" => "eng",
        "es" => "spa",
        "fr" => "fra",
        "it" => "ita",
        "ja" => "jpn",
        "ko" => "kor",
        "pt-BR" => "por",
        "ru" => "rus",
        "zh-Hans" => "chi_sim",
        "zh-Hant" => "chi_tra",
        "de" => "deu",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported game text language.")
    };

    public static (byte[] Pixels, int Width, int Height) Encode(BgraFrame frame)
    {
        var factor = Math.Min(2, 1280d / Math.Max(frame.Width, frame.Height));
        var width = Math.Max(1, (int)Math.Round(frame.Width * factor));
        var height = Math.Max(1, (int)Math.Round(frame.Height * factor));
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"P5\n{width} {height}\n255\n"));
        var pixels = new byte[header.Length + width * height];
        header.CopyTo(pixels, 0);
        for (var y = 0; y < height; y++)
        {
            var row = frame.Row((int)((long)y * frame.Height / height));
            var target = pixels.AsSpan(header.Length + y * width, width);
            for (var x = 0; x < width; x++)
            {
                var source = (int)((long)x * frame.Width / width) * BgraFrame.BytesPerPixel;
                // Menus and dialogue put light glyphs on dark backgrounds.
                var luminance = (29 * row[source] + 150 * row[source + 1] + 77 * row[source + 2] + 128) >> 8;
                target[x] = (byte)(255 - luminance);
            }
        }
        return (pixels, width, height);
    }
}
