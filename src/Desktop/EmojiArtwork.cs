using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Arcanum.Desktop;

internal static class EmojiArtwork
{
    private static readonly string[] FirstFaces = ["😊", "😅", "🤔", "🥳", "😂", "🤩", "😮", "😌", "🤗", "😟", "😢", "😉"];
    private static readonly string[] ExtraFaces = ["😁", "😜", "🙃", "😎", "😮‍💨", "🥰", "🤨", "🧐", "😳", "😕", "😞", "😤"];
    private static readonly Lazy<Dictionary<string, BitmapSource>> Faces = new(LoadFaces);
    private static readonly Lazy<ZipArchive> Library = new(() => new ZipArchive(
        typeof(EmojiArtwork).Assembly.GetManifestResourceStream("Arcanum.Desktop.Assets.FluentEmoji.zip")
            ?? throw new InvalidOperationException("The color emoji library is missing.")));
    private static readonly Lazy<Dictionary<string, ZipArchiveEntry>> JoinedAliases = new(() =>
    {
        var aliases = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in Library.Value.Entries.Where(entry => entry.Name.Contains("-200d-", StringComparison.Ordinal)))
            aliases.TryAdd(entry.Name.Replace("-fe0f", "", StringComparison.Ordinal), entry);
        return aliases;
    });
    private static readonly Dictionary<string, BitmapSource> Recent = new(StringComparer.Ordinal);

    public static string FacePreview { get; } = string.Join("  ", FirstFaces) + "\n" + string.Join("  ", ExtraFaces);

    internal static IEnumerable<(int Index, int Length, BitmapSource Image)> FindAll(string text, int start = 0)
    {
        for (var index = start; index < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (Find(text.AsSpan(index, length)) is { } image)
                yield return (index, length, image);
            index += length;
        }
    }

    public static BitmapSource? Find(ReadOnlySpan<char> text)
    {
        if ((text.Length == 1 && (text[0] < '\u2000' || text[0] > '\u3299')) || text.Contains('\uFE0E'))
            return null;

        var face = text.Length == 3 && text[2] == '\uFE0F' ? text[..2] : text;
        if (char.IsHighSurrogate(face[0]) && Faces.Value.TryGetValue(face.ToString(), out var image))
            return image;

        var key = CodePointKey(text) + ".png";
        var entry = Library.Value.GetEntry(key);
        if (entry is null && text.Contains('\u200D'))
            entry = JoinedAliases.Value.GetValueOrDefault(key.Replace("-fe0f", "", StringComparison.Ordinal));
        if (entry is null)
            return null;

        if (Recent.TryGetValue(entry.Name, out image))
            return image;

        using var asset = entry.Open();
        var decoder = new PngBitmapDecoder(asset, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        image = TrimTransparentMargin(decoder.Frames[0]);
        if (Recent.Count >= 256)
            Recent.Clear();
        Recent.Add(entry.Name, image);
        return image;
    }

    private static string CodePointKey(ReadOnlySpan<char> text)
    {
        var key = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (key.Length != 0)
                key.Append('-');
            key.Append(rune.Value.ToString("x4", CultureInfo.InvariantCulture));
        }
        return key.ToString();
    }

    private static Dictionary<string, BitmapSource> LoadFaces()
    {
        var artwork = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        AddSheet("ReplyEmoji", FirstFaces, [14, 316, 620, 924], [159, 491, 826], 300);
        AddSheet("ReplyEmojiExtra", ExtraFaces, [59, 393, 725, 1058], [28, 373, 718], 322);
        return artwork;

        void AddSheet(string name, string[] faces, int[] columns, int[] rows, int size)
        {
            var sheet = new BitmapImage(new Uri($"pack://application:,,,/Arcanum;component/Assets/{name}.png"));
            for (var index = 0; index < faces.Length; index++)
            {
                var x = columns[index % columns.Length];
                var y = rows[index / columns.Length];
                // The party hat extends above the usual face bounds.
                var bounds = faces[index] == "🥳" ? new Int32Rect(921, 131, 312, 322) : new Int32Rect(x, y, size, size);
                artwork.Add(faces[index], TrimTransparentMargin(new CroppedBitmap(sheet, bounds)));
            }
        }
    }

    private static BitmapSource TrimTransparentMargin(BitmapSource image)
    {
        var rgba = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var width = rgba.PixelWidth;
        var height = rgba.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        rgba.CopyPixels(pixels, stride, 0);
        var left = width;
        var top = height;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (pixels[y * stride + x * 4 + 3] < 128)
                    continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = y;
            }
        }
        BitmapSource result = right < left ? rgba : new CroppedBitmap(rgba,
            new Int32Rect(left, top, right - left + 1, bottom - top + 1));
        result.Freeze();
        return result;
    }
}
