using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IllustratorTextTools;

// Artboard 21's path coordinates, normalized to the existing panel width.
internal static class PanelArtwork
{
    private const double Left = 183.4514, Top = 1237.9765, Scale = 566 / 837.340;
    internal const double Width = 566, Height = 942.183 * Scale;
    internal const double EdgeWidth = 15 * Scale, EdgeRadius = 80.681 * Scale;
    internal const double ButtonStroke = 4 * Scale, ButtonRadius = 25.404 * Scale;

    internal static readonly Rect UpperButton = Bounds(354.009, 626.8597, 480.054, 153.617);
    internal static readonly Rect LowerButton = Bounds(354.009, 400.9023, 480.054, 153.617);
    internal static readonly Rect Mask = Bounds(474.802094, 835.377159, 239.147555, 320.286903);
    // The supplied RGBA image has transparent margins around the mask.
    internal static readonly Rect MaskTarget = new(Mask.X + Mask.Width * 8 / 239,
        Mask.Y + Mask.Height * 41 / 320, Mask.Width * 224 / 239, Mask.Height * 189 / 320);
    internal static readonly Brush Fill = FrozenBrush(Color.FromRgb(4, 0, 0));
    internal static readonly Brush Green = FrozenBrush(Color.FromRgb(26, 189, 20));

    private static string Assets => Path.Combine(AppContext.BaseDirectory, "assets", "panel21");

    internal static Geometry[] LoadLabels()
    {
        var paths = File.ReadAllLines(Path.Combine(Assets, "board21-labels.txt"));
        if (paths.Length != 4) throw new InvalidDataException("文字助手面板资源不完整。");
        return paths.Select(path =>
        {
            var geometry = Geometry.Parse(path);
            geometry.Freeze();
            return geometry;
        }).ToArray();
    }

    internal static ImageSource LoadMask(int page)
    {
        var bitmap = new BitmapImage(new Uri(Path.Combine(Assets, $"mask-{page}.png")));
        bitmap.Freeze();
        return bitmap;
    }

    private static Rect Bounds(double left, double bottom, double width, double height) =>
        new((left - Left) * Scale, (Top - bottom - height) * Scale, width * Scale, height * Scale);

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
