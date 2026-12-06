using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace IllustratorTextTools;

internal static class OperationGlow
{
    internal const double PanelWidth = PanelArtwork.Width, PanelHeight = PanelArtwork.Height, Padding = 56;
    internal const double FrameScale = (PanelWidth + 2 * Padding) / PanelWidth;
    internal const double FrameWidth = PanelWidth * FrameScale, FrameHeight = PanelHeight * FrameScale;
    internal const double PaddingY = (FrameHeight - PanelHeight) / 2;

    // Match Font UI's two soft green halos. Rasterize their immutable blur once;
    // the running animation only composites opacity, including during resizing.
    internal static BitmapSource CreateBitmap()
    {
        var canvas = new Canvas { Width = FrameWidth, Height = FrameHeight, IsHitTestVisible = false };
        AddHalo(canvas, 20, Color.FromArgb(210, 50, 255, 95), 42);
        AddHalo(canvas, 10, Color.FromArgb(255, 85, 255, 125), 16);
        canvas.Measure(new Size(FrameWidth, FrameHeight));
        canvas.Arrange(new Rect(0, 0, FrameWidth, FrameHeight));
        canvas.UpdateLayout();
        // A 2x cache also keeps the soft edge clean at larger sizes/high DPI.
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(FrameWidth * 2), (int)Math.Ceiling(FrameHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        bitmap.Freeze();
        return bitmap;
    }

    private static void AddHalo(Canvas canvas, double thickness, Color color, double radius)
    {
        var halo = new Border
        {
            Width = PanelWidth, Height = PanelHeight, CornerRadius = new CornerRadius(PanelArtwork.EdgeRadius + PanelArtwork.EdgeWidth / 2),
            BorderThickness = new Thickness(thickness), BorderBrush = new SolidColorBrush(color),
            Effect = new BlurEffect { Radius = radius }, IsHitTestVisible = false
        };
        Canvas.SetLeft(halo, Padding); Canvas.SetTop(halo, PaddingY);
        canvas.Children.Add(halo);
    }
}
