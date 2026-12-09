namespace MultiTrackPlayer.Core.Models;

/// <summary>映像の正規化表示範囲。GPUとWPFで同じ切り出し・端の制限を使う。</summary>
public sealed record VideoViewport
{
    public const double MaximumZoom = 8;
    public double Zoom { get; }
    public double Left { get; }
    public double Top { get; }
    public double Extent => 1 / Zoom;
    public static VideoViewport Fit { get; } = new(1, 0, 0);

    private VideoViewport(double zoom, double left, double top)
    {
        Zoom = zoom;
        Left = Math.Clamp(left, 0, 1 - 1 / zoom);
        Top = Math.Clamp(top, 0, 1 - 1 / zoom);
    }

    public VideoViewport Wheel(int delta, double anchorX, double anchorY)
    {
        if (!double.IsFinite(anchorX) || !double.IsFinite(anchorY)) return this;
        anchorX = Math.Clamp(anchorX, 0, 1);
        anchorY = Math.Clamp(anchorY, 0, 1);
        double zoom = Math.Clamp(Zoom * Math.Pow(1.1, delta / 120.0), 1, MaximumZoom);
        return zoom == 1 ? Fit : new(zoom,
            Left + anchorX / Zoom - anchorX / zoom,
            Top + anchorY / Zoom - anchorY / zoom);
    }

    public VideoViewport Drag(double dx, double dy)
        => Zoom == 1 || !double.IsFinite(dx) || !double.IsFinite(dy) ? this
            : new(Zoom, Left - dx / Zoom, Top - dy / Zoom);
}
