using System.Drawing.Drawing2D;

namespace AxisLabDemo;

/// <summary>窗口里的小预览：XY 俯视，显示软限位、已走轨迹（出胶段加粗）和当前位置。只是示意，细看用浏览器里的查看器。</summary>
public sealed class PreviewPanel : Panel
{
    private const double MinX = -5, MaxX = 200, MinY = -5, MaxY = 150;
    private static readonly Color Ground = Color.FromArgb(0x10, 0x23, 0x2b);
    private static readonly Color Glue = Color.FromArgb(0xf0, 0xb4, 0x3c);

    private readonly List<(double X, double Y, bool Glue)> _trail = new();

    public PreviewPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Ground;
    }

    public double X { get; private set; }
    public double Y { get; private set; }
    public bool Valve { get; private set; }

    public void ClearTrail() { _trail.Clear(); Invalidate(); }

    /// <summary>更新当前位置；位置变了才记进轨迹。</summary>
    public void Update(double x, double y, bool valve)
    {
        if (_trail.Count == 0 || double.Hypot(x - _trail[^1].X, y - _trail[^1].Y) > 0.05)
        {
            _trail.Add((x, y, valve));
            if (_trail.Count > 20000) _trail.RemoveRange(0, 5000);
        }
        X = x; Y = y; Valve = valve;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const int margin = 14;
        var scale = Math.Min((Width - 2 * margin) / (MaxX - MinX), (Height - 2 * margin) / (MaxY - MinY));
        if (scale <= 0) return;
        PointF P(double x, double y) => new((float)(margin + (x - MinX) * scale), (float)(Height - margin - (y - MinY) * scale));

        using (var grid = new Pen(Color.FromArgb(0x1d, 0x38, 0x42)))
        {
            for (var x = 0; x <= MaxX; x += 20) g.DrawLine(grid, P(x, MinY), P(x, MaxY));
            for (var y = 0; y <= MaxY; y += 20) g.DrawLine(grid, P(MinX, y), P(MaxX, y));
        }
        using (var limits = new Pen(Color.FromArgb(0xa7, 0x7d, 0x3a)) { DashStyle = DashStyle.Dash })
        {
            var a = P(MinX, MaxY); var b = P(MaxX, MinY);
            g.DrawRectangle(limits, a.X, a.Y, b.X - a.X, b.Y - a.Y);
        }

        using (var thin = new Pen(Color.FromArgb(0xf3, 0xf6, 0xf6), 1.5f))
        using (var thick = new Pen(Glue, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            for (var i = 1; i < _trail.Count; i++)
            {
                var from = P(_trail[i - 1].X, _trail[i - 1].Y);
                var to = P(_trail[i].X, _trail[i].Y);
                g.DrawLine(_trail[i].Glue ? thick : thin, from, to);
            }
        }

        var c = P(X, Y);
        using (var ring = new Pen(Color.White)) g.DrawEllipse(ring, c.X - 8, c.Y - 8, 16, 16);
        using (var dot = new SolidBrush(Valve ? Glue : Color.FromArgb(0x3f, 0xd0, 0xbd))) g.FillEllipse(dot, c.X - 3.5f, c.Y - 3.5f, 7, 7);
        using var text = new SolidBrush(Color.FromArgb(0xa9, 0xc3, 0xcb));
        g.DrawString($"X {X:0.0}   Y {Y:0.0} mm" + (Valve ? "   出胶" : ""), Font, text, margin, Height - margin - 14);
    }
}
