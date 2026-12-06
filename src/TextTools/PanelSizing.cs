using System.Windows;

namespace IllustratorTextTools;

[Flags]
internal enum PanelEdge { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

internal static class PanelSizing
{
    public static PanelEdge HitTest(Point point, Size size)
    {
        const double edge = 8, corner = 26;
        var horizontal = point.X <= edge ? PanelEdge.Left : point.X >= size.Width - edge ? PanelEdge.Right : PanelEdge.None;
        var vertical = point.Y <= edge ? PanelEdge.Top : point.Y >= size.Height - edge ? PanelEdge.Bottom : PanelEdge.None;
        if ((point.X <= corner || point.X >= size.Width - corner) && (point.Y <= corner || point.Y >= size.Height - corner))
            return (point.X < size.Width / 2 ? PanelEdge.Left : PanelEdge.Right) | (point.Y < size.Height / 2 ? PanelEdge.Top : PanelEdge.Bottom);
        return horizontal | vertical;
    }

    // Coordinates here are physical screen pixels. Keep the opposite edge's
    // midpoint (or the opposite corner) fixed throughout a proportional drag.
    public static Rect Resize(Rect start, Rect work, PanelEdge edge, Vector delta, double minWidth, double maxWidth, double aspect, double padding = 0)
    {
        var sx = edge.HasFlag(PanelEdge.Left) ? -1 : edge.HasFlag(PanelEdge.Right) ? 1 : 0;
        var sy = edge.HasFlag(PanelEdge.Top) ? -1 : edge.HasFlag(PanelEdge.Bottom) ? 1 : 0;
        var change = sx != 0 && sy != 0 ? (sx * delta.X + aspect * sy * delta.Y) / (1 + aspect * aspect)
            : sx != 0 ? sx * delta.X : sy * delta.Y / aspect;
        var ax = sx < 0 ? start.Right : sx > 0 ? start.Left : start.Left + start.Width / 2;
        var ay = sy < 0 ? start.Bottom : sy > 0 ? start.Top : start.Top + start.Height / 2;
        double Room(double anchor, double low, double high, int side)
        {
            var near = side < 0 ? anchor - low : high - anchor;
            var far = side < 0 ? high - anchor : anchor - low;
            return side == 0 ? 2 * Math.Min(near, far) / (1 + 2 * padding)
                : Math.Min(near / (1 + padding), padding > 0 ? far / padding : double.PositiveInfinity);
        }
        var horizontalRoom = Room(ax, work.Left, work.Right, sx);
        var verticalRoom = Room(ay, work.Top, work.Bottom, sy);
        var limit = Math.Min(maxWidth, Math.Min(horizontalRoom, verticalRoom / aspect));
        // At a screen boundary, minimum size wins and the position is clamped
        // below. A very small work area must still keep the entire panel visible.
        limit = Math.Max(Math.Min(minWidth, Math.Min(work.Width, work.Height / aspect) / (1 + 2 * padding)), limit);
        var width = Math.Clamp(start.Width + change, Math.Min(minWidth, limit), limit);
        var height = width * aspect;
        var x = ax - (sx < 0 ? width : sx > 0 ? 0 : width / 2);
        var y = ay - (sy < 0 ? height : sy > 0 ? 0 : height / 2);
        return new Rect(Math.Clamp(x - width * padding, work.Left, Math.Max(work.Left, work.Right - width * (1 + 2 * padding))) + width * padding,
            Math.Clamp(y - height * padding, work.Top, Math.Max(work.Top, work.Bottom - height * (1 + 2 * padding))) + height * padding, width, height);
    }
}
