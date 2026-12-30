using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace SiberiaConnect;

/// <summary>Заставка на время загрузки WebView2: крупный знак, название и полоса загрузки внизу.</summary>
internal sealed class SplashPanel : Panel
{
    private static readonly Color Surface = Color.FromArgb(9, 14, 23);
    private static readonly Color BrandText = Color.FromArgb(244, 248, 255);
    private static readonly Color Rail = Color.FromArgb(16, 40, 57);
    private static readonly Color IceFrom = Color.FromArgb(0, 210, 255);
    private static readonly Color IceTo = Color.FromArgb(2, 132, 199);

    private readonly Bitmap _wolf;
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 33 };
    private readonly Stopwatch _clock = new();

    private int _progress = -1;   // -1 — бегущая полоска, 0..100 — прогресс скачивания

    public SplashPanel()
    {
        Dock = DockStyle.Fill;
        BackColor = Surface;
        DoubleBuffered = true;
        ResizeRedraw = true;
        _wolf = LoadWolf();
        _animation.Tick += (_, _) => Invalidate();
    }

    /// <summary>Статус под заставкой. progress: -1 — ожидание, 0..100 — скачивание.</summary>
    public void SetStatus(string text, int progress = -1)
    {
        _progress = progress;
        Invalidate();
    }

    private static Bitmap LoadWolf()
    {
        try
        {
            using var stream = AppInfo.Resource("wolf/wolf_first.jpg");
            if (stream != null)
            {
                using var original = new Bitmap(stream);
                return new Bitmap(original);
            }
        }
        catch (Exception ex) { Log.Write("splash logo: " + ex.Message); }

        return AppInfo.LoadBitmap();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SyncAnimation();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncAnimation();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _animation?.Stop();
        _clock?.Stop();
        base.OnHandleDestroyed(e);
    }

    private void SyncAnimation()
    {
        if (_animation == null || IsDisposed || Disposing) return;
        if (IsHandleCreated && Visible && SystemInformation.IsMenuAnimationEnabled)
        {
            _clock.Start();
            _animation.Start();
        }
        else
        {
            _animation.Stop();
            _clock.Stop();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bounds = ClientRectangle;
        if (bounds.Width < 8 || bounds.Height < 8) return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var scale = DeviceDpi / 96f;
        float Px(float logical) => logical * scale;

        using var brandFont = new Font("Segoe UI", 24F, FontStyle.Bold);
        using var center = new StringFormat { Alignment = StringAlignment.Center };
        using var titleBrush = new SolidBrush(BrandText);
        var midX = bounds.Width / 2f;
        var iconSize = Math.Min(Px(164), Math.Min(bounds.Width * .52f, bounds.Height * .32f));
        var brandHeight = brandFont.GetHeight(g);
        var gap = Px(20);
        var top = bounds.Height * .46f - (iconSize + gap + brandHeight) / 2f;
        var icon = new RectangleF(midX - iconSize / 2f, top, iconSize, iconSize);

        DrawIcon(g, icon, scale);
        g.DrawString("Siberia Connect", brandFont, titleBrush,
            new PointF(midX, icon.Bottom + gap), center);

        DrawBar(g, bounds, midX, scale);
    }

    private void DrawIcon(Graphics g, RectangleF bounds, float scale)
    {
        if (_wolf == null || bounds.Width <= 0) return;
        var radius = bounds.Width * .23f;
        using var path = RoundedRect(bounds, radius);
        var state = g.Save();
        g.SetClip(path, CombineMode.Intersect);
        // вписываем квадратный знак «по размеру» (cover), лишнее обрезается скруглением
        var factor = Math.Max(bounds.Width / _wolf.Width, bounds.Height / _wolf.Height);
        var width = _wolf.Width * factor;
        var height = _wolf.Height * factor;
        g.DrawImage(_wolf, bounds.X + (bounds.Width - width) / 2f, bounds.Y + (bounds.Height - height) / 2f, width, height);
        // мягко растворяем тёмные края фотографии в фоне окна #090E17, чтобы не было квадратной рамки
        var cx = bounds.X + bounds.Width / 2f;
        var cy = bounds.Y + bounds.Height / 2f;
        using var fadePath = new GraphicsPath();
        fadePath.AddEllipse(bounds.X - bounds.Width * .1f, bounds.Y - bounds.Height * .1f, bounds.Width * 1.2f, bounds.Height * 1.2f);
        using var vignette = new PathGradientBrush(fadePath)
        {
            CenterPoint = new PointF(cx, cy),
            CenterColor = Color.FromArgb(0, Surface),
            SurroundColors = new[] { Color.FromArgb(240, Surface) },
        };
        g.FillPath(vignette, fadePath);
        g.Restore(state);
    }

    private void DrawBar(Graphics g, RectangleF bounds, float midX, float scale)
    {
        var width = Math.Min(210f * scale, bounds.Width * .58f);
        var height = 5f * scale;
        var x = midX - width / 2f;
        var y = bounds.Height - 54f * scale;
        using var track = RoundedRect(new RectangleF(x, y, width, height), height / 2f);
        using var railBrush = new SolidBrush(Rail);
        g.FillPath(railBrush, track);

        using var fillBrush = new LinearGradientBrush(new PointF(x, y), new PointF(x + width, y), IceFrom, IceTo);
        using var glowPen = new Pen(Color.FromArgb(70, 0, 210, 255), height * 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (_progress >= 0)
        {
            var pct = Math.Max(0, Math.Min(100, _progress)) / 100f;
            var w = Math.Max(height, width * pct);
            if (pct > 0)
            {
                using var fill = RoundedRect(new RectangleF(x, y, w, height), height / 2f);
                g.DrawLine(glowPen, x + height / 2f, y + height / 2f, x + w - height / 2f, y + height / 2f);
                g.FillPath(fillBrush, fill);
            }
            return;
        }

        // бегущий сегмент, как в индикаторе загрузки Sota VPN
        const double period = 1.7;
        var t = (_clock.Elapsed.TotalSeconds % period) / period;
        var ease = t < .5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;   // плавный ход туда-обратно
        ease = ease <= .5 ? ease * 2 : (1 - ease) * 2;
        var seg = width * .36f;
        var sx = x + (width - seg) * (float)ease;
        using var fillSeg = RoundedRect(new RectangleF(sx, y, seg, height), height / 2f);
        g.DrawLine(glowPen, sx + height / 2f, y + height / 2f, sx + seg - height / 2f, y + height / 2f);
        g.FillPath(fillBrush, fillSeg);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animation.Stop();
        base.Dispose(disposing);
        if (disposing) { _animation.Dispose(); _wolf?.Dispose(); }
    }
}
