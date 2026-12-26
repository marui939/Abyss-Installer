using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;

namespace Starward.PluginInjection.Installer;

internal static class AbyssTheme
{
    public static readonly Color Background = Color.FromArgb(33, 36, 41);

    public static readonly Color Surface = Color.FromArgb(44, 47, 53);

    public static readonly Color SurfaceRaised = Color.FromArgb(52, 56, 63);

    public static readonly Color SurfaceHover = Color.FromArgb(61, 66, 75);

    public static readonly Color Border = Color.FromArgb(58, 62, 70);

    public static readonly Color BorderLight = Color.FromArgb(82, 88, 100);

    public static readonly Color Text = Color.FromArgb(242, 243, 245);

    public static readonly Color TextSecondary = Color.FromArgb(186, 191, 201);

    public static readonly Color Muted = Color.FromArgb(150, 153, 158);

    public static readonly Color Dim = Color.FromArgb(112, 118, 128);

    public static readonly Color Accent = Color.FromArgb(255, 219, 41);

    public static readonly Color AccentHover = Color.FromArgb(255, 229, 100);

    public static readonly Color AccentDark = Color.FromArgb(32, 34, 39);

    public static readonly Color Green = Color.FromArgb(111, 227, 161);

    public static readonly Color Red = Color.FromArgb(255, 114, 104);

    public static readonly Color Blue = Color.FromArgb(104, 184, 255);

    public static Font Font(float size, FontStyle style = FontStyle.Regular)
    {
        return new Font("Microsoft YaHei UI", size, style, GraphicsUnit.Point);
    }

    public static Color Lerp(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(from.A + (to.A - from.A) * amount),
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    public static GraphicsPath RoundedRectangle(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return path;
        }
        float diameter = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        if (diameter <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }
        var arc = new RectangleF(rect.X, rect.Y, diameter, diameter);
        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = rect.X;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal class AbyssRoundedPanel : Panel
{
    public AbyssRoundedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = AbyssTheme.Surface;
    }

    public Color FillColor { get; set; } = AbyssTheme.Surface;

    public Color BorderColor { get; set; } = AbyssTheme.Border;

    public int CornerRadius { get; set; } = 12;

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (Width > 0 && Height > 0)
        {
            using GraphicsPath path = AbyssTheme.RoundedRectangle(new RectangleF(0, 0, Width, Height), CornerRadius);
            Region?.Dispose();
            Region = new Region(path);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using GraphicsPath path = AbyssTheme.RoundedRectangle(rect, CornerRadius);
        using var fill = new SolidBrush(FillColor);
        e.Graphics.FillPath(fill, path);
        using var pen = new Pen(BorderColor, 1f);
        e.Graphics.DrawPath(pen, path);
    }
}

internal sealed class AbyssButton : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };

    private bool _hover;

    private bool _pressed;

    private float _hoverAmount;

    private float _pressAmount;

    public AbyssButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Size = new Size(120, 40);
        _timer.Tick += (_, _) => OnAnimationTick();
    }

    public bool Primary { get; set; }

    public bool Compact { get; set; }

    private void EnsureAnimation()
    {
        if (!_timer.Enabled)
        {
            _timer.Start();
        }
    }

    private void OnAnimationTick()
    {
        bool active = false;
        float hoverTarget = _hover && Enabled ? 1f : 0f;
        float pressTarget = _pressed && Enabled ? 1f : 0f;
        _hoverAmount = Approach(_hoverAmount, hoverTarget, 0.18f, ref active);
        _pressAmount = Approach(_pressAmount, pressTarget, 0.28f, ref active);
        Invalidate();
        if (!active)
        {
            _timer.Stop();
        }
    }

    private static float Approach(float value, float target, float speed, ref bool active)
    {
        float next = value + (target - value) * speed;
        if (Math.Abs(target - next) < 0.01f)
        {
            return target;
        }
        active = true;
        return next;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        EnsureAnimation();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        EnsureAnimation();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            EnsureAnimation();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressed = false;
        EnsureAnimation();
        base.OnMouseUp(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        EnsureAnimation();
        base.OnEnabledChanged(e);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        Invalidate();
        base.OnTextChanged(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Enabled && e.KeyCode is Keys.Space or Keys.Enter)
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float radius = Compact ? 6f : Height / 2f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using GraphicsPath path = AbyssTheme.RoundedRectangle(rect, radius);
        Color fill;
        Color border;
        Color text;
        FontStyle style;
        if (!Enabled)
        {
            fill = Primary ? Color.FromArgb(93, 84, 43) : Color.FromArgb(45, 49, 56);
            border = Primary ? Color.FromArgb(93, 84, 43) : AbyssTheme.Border;
            text = Color.FromArgb(135, 140, 150);
            style = Primary ? FontStyle.Bold : FontStyle.Regular;
        }
        else if (Primary)
        {
            fill = AbyssTheme.Lerp(AbyssTheme.Accent, AbyssTheme.AccentHover, _hoverAmount);
            fill = AbyssTheme.Lerp(fill, Color.FromArgb(234, 197, 24), _pressAmount);
            border = fill;
            text = AbyssTheme.AccentDark;
            style = FontStyle.Bold;
        }
        else
        {
            fill = AbyssTheme.Lerp(AbyssTheme.SurfaceRaised, AbyssTheme.SurfaceHover, _hoverAmount);
            fill = AbyssTheme.Lerp(fill, Color.FromArgb(70, 75, 86), _pressAmount);
            border = AbyssTheme.Lerp(AbyssTheme.Border, AbyssTheme.BorderLight, _hoverAmount);
            text = AbyssTheme.Lerp(AbyssTheme.TextSecondary, AbyssTheme.Text, _hoverAmount);
            style = FontStyle.Regular;
        }
        using (var brush = new SolidBrush(fill))
        {
            e.Graphics.FillPath(brush, path);
        }
        if (Primary && Enabled && _hoverAmount > 0.01f)
        {
            using var glow = new Pen(Color.FromArgb((int)(32 * _hoverAmount), 255, 232, 130), 1f);
            e.Graphics.DrawPath(glow, path);
        }
        else
        {
            using var pen = new Pen(border, 1f);
            e.Graphics.DrawPath(pen, path);
        }
        using Font font = AbyssTheme.Font(Compact ? 8.6f : 10.5f, style);
        TextRenderer.DrawText(e.Graphics, Text, font, ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AbyssCheckBox : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };

    private bool _checked;

    private bool _hover;

    private float _checkAmount;

    private float _hoverAmount;

    public AbyssCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(24, 24);
        Cursor = Cursors.Hand;
        TabStop = true;
        _timer.Tick += (_, _) => OnAnimationTick();
    }

    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value)
            {
                return;
            }
            _checked = value;
            EnsureAnimation();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void EnsureAnimation()
    {
        if (!_timer.Enabled)
        {
            _timer.Start();
        }
    }

    private void OnAnimationTick()
    {
        bool active = false;
        float checkTarget = _checked && Enabled ? 1f : 0f;
        float hoverTarget = _hover && Enabled ? 1f : 0f;
        _checkAmount = Approach(_checkAmount, checkTarget, 0.24f, ref active);
        _hoverAmount = Approach(_hoverAmount, hoverTarget, 0.22f, ref active);
        Invalidate();
        if (!active)
        {
            _timer.Stop();
        }
    }

    private static float Approach(float value, float target, float speed, ref bool active)
    {
        float next = value + (target - value) * speed;
        if (Math.Abs(target - next) < 0.01f)
        {
            return target;
        }
        active = true;
        return next;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        EnsureAnimation();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        EnsureAnimation();
        base.OnMouseLeave(e);
    }

    protected override void OnClick(EventArgs e)
    {
        if (Enabled)
        {
            Checked = !Checked;
        }
        base.OnClick(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Enabled && e.KeyCode == Keys.Space)
        {
            Checked = !Checked;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        EnsureAnimation();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(2f, 2f, Width - 4f, Height - 4f);
        using GraphicsPath path = AbyssTheme.RoundedRectangle(rect, 5.5f);
        Color fill;
        Color border;
        if (!Enabled)
        {
            fill = Color.FromArgb(45, 49, 56);
            border = Color.FromArgb(65, 70, 82);
        }
        else
        {
            Color baseFill = AbyssTheme.Lerp(Color.FromArgb(45, 49, 56), Color.FromArgb(57, 62, 72), _hoverAmount);
            fill = AbyssTheme.Lerp(baseFill, AbyssTheme.AccentHover, _checkAmount);
            border = AbyssTheme.Lerp(AbyssTheme.Lerp(AbyssTheme.BorderLight, AbyssTheme.Accent, _checkAmount), AbyssTheme.AccentHover, _hoverAmount * _checkAmount);
        }
        using (var brush = new SolidBrush(fill))
        {
            e.Graphics.FillPath(brush, path);
        }
        using (var pen = new Pen(border, 1.2f))
        {
            e.Graphics.DrawPath(pen, path);
        }
        if (_checkAmount > 0.02f)
        {
            float scale = Width / 24f;
            float progress = _checkAmount;
            float shrink = 0.72f + 0.28f * progress;
            float cx = Width / 2f, cy = Height / 2f;
            PointF Map(float x, float y)
            {
                float px = (x * scale - cx) * shrink + cx;
                float py = (y * scale - cy) * shrink + cy;
                return new PointF(px, py);
            }
            using var pen = new Pen(Color.FromArgb((int)(255 * progress), Enabled ? AbyssTheme.AccentDark : Color.FromArgb(130, 120, 80)), Math.Max(2.1f, Width * 0.105f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            e.Graphics.DrawLines(pen, new[] { Map(6.2f, 12.2f), Map(10.2f, 16.0f), Map(17.8f, 7.6f) });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AbyssProgressBar : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };

    private double _displayValue;

    private double _targetValue;

    private long _shimmerStart = Environment.TickCount64;

    public AbyssProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 10;
        _timer.Tick += (_, _) => OnAnimationTick();
    }

    public int Value
    {
        get => (int)Math.Round(_targetValue);
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if ((int)Math.Round(_targetValue) == clamped && _displayValue == clamped)
            {
                return;
            }
            _targetValue = clamped;
            if (!_timer.Enabled)
            {
                _timer.Start();
            }
            Invalidate();
        }
    }

    private void OnAnimationTick()
    {
        double diff = _targetValue - _displayValue;
        if (Math.Abs(diff) < 0.08)
        {
            _displayValue = _targetValue;
        }
        else
        {
            _displayValue += diff * 0.18;
        }
        Invalidate();
        if (Math.Abs(_targetValue - _displayValue) < 0.01 && (_targetValue >= 100 || _targetValue <= 0))
        {
            _timer.Stop();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0, 0, Width, Height);
        using (GraphicsPath trackPath = AbyssTheme.RoundedRectangle(track, Height / 2f))
        using (var trackBrush = new SolidBrush(Color.FromArgb(52, 56, 64)))
        {
            e.Graphics.FillPath(trackBrush, trackPath);
        }
        if (_displayValue <= 0.01)
        {
            return;
        }
        float fillWidth = Math.Max(Height, (float)(Width * Math.Clamp(_displayValue / 100.0, 0, 1)));
        var fill = new RectangleF(0, 0, Math.Min(Width, fillWidth), Height);
        using GraphicsPath fillPath = AbyssTheme.RoundedRectangle(fill, Height / 2f);
        using (var gradient = new LinearGradientBrush(new RectangleF(0, 0, Math.Max(1, Width), Height), Color.FromArgb(255, 205, 26), Color.FromArgb(255, 235, 122), LinearGradientMode.Horizontal))
        {
            e.Graphics.FillPath(gradient, fillPath);
        }
        if (_timer.Enabled && fill.Width > 24)
        {
            GraphicsState state = e.Graphics.Save();
            try
            {
                e.Graphics.SetClip(fillPath);
                float travel = (float)((Environment.TickCount64 - _shimmerStart) % 1400) / 1400f;
                float x = -36 + travel * (fill.Width + 72);
                using var shine = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
                using GraphicsPath band = AbyssTheme.RoundedRectangle(new RectangleF(x, -2, 26, Height + 4), 10f);
                e.Graphics.FillPath(shine, band);
            }
            finally
            {
                e.Graphics.Restore(state);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AbyssLogoBadge : Control
{
    private static readonly Image Logo = LoadLogo("AbyssLauncher.logo.png");

    public AbyssLogoBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(46, 46);
    }

    private static Image LoadLogo(string resourceName)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource: {resourceName}");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        memory.Position = 0;
        using Image source = Image.FromStream(memory);
        return new Bitmap(source);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var tile = new RectangleF(2f, 2f, Width - 4f, Height - 4f);
        using GraphicsPath path = AbyssTheme.RoundedRectangle(tile, tile.Width * 0.24f);
        using var brush = new LinearGradientBrush(tile, Color.FromArgb(255, 230, 92), Color.FromArgb(243, 197, 26), 55f);
        e.Graphics.FillPath(brush, path);
        float logoSize = tile.Width * 0.76f;
        var logoRect = new RectangleF(tile.X + (tile.Width - logoSize) / 2f, tile.Y + (tile.Height - logoSize) / 2f, logoSize, logoSize);
        e.Graphics.DrawImage(Logo, logoRect);
    }
}

internal sealed class AbyssStarwardBadge : Control
{
    private static readonly Image Logo = LoadLogo("AbyssLauncher.starward-logo.png");

    public AbyssStarwardBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(46, 46);
    }

    private static Image LoadLogo(string resourceName)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource: {resourceName}");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        memory.Position = 0;
        using Image source = Image.FromStream(memory);
        return new Bitmap(source);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var tile = new RectangleF(2f, 2f, Width - 4f, Height - 4f);
        using GraphicsPath path = AbyssTheme.RoundedRectangle(tile, tile.Width * 0.24f);
        using (var background = new SolidBrush(Color.FromArgb(40, 44, 52)))
        {
            e.Graphics.FillPath(background, path);
        }
        GraphicsState state = e.Graphics.Save();
        try
        {
            e.Graphics.SetClip(path);
            e.Graphics.DrawImage(Logo, tile);
        }
        finally
        {
            e.Graphics.Restore(state);
        }
        using var border = new Pen(Color.FromArgb(70, 76, 88), 1f);
        e.Graphics.DrawPath(border, path);
    }
}

internal enum AbyssStatusKind
{
    Success,
    Error,
    Warning,
    Info,
}

internal sealed class AbyssStatusIcon : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };

    private long _appearStart;

    public AbyssStatusIcon()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(58, 58);
        _timer.Tick += (_, _) => OnAnimationTick();
    }

    public AbyssStatusKind Kind { get; set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _appearStart = Environment.TickCount64;
        _timer.Start();
    }

    private void OnAnimationTick()
    {
        if (Environment.TickCount64 - _appearStart >= 520)
        {
            _timer.Stop();
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        double elapsed = Math.Clamp((Environment.TickCount64 - _appearStart) / 420.0, 0, 1);
        const double c1 = 1.70158;
        const double c3 = c1 + 1;
        double t = elapsed - 1;
        float scale = (float)(1 + c3 * t * t * t + c1 * t * t);
        if (scale < 0.05f)
        {
            scale = 0.05f;
        }
        GraphicsState state = e.Graphics.Save();
        try
        {
            e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
            e.Graphics.ScaleTransform(scale, scale);
            e.Graphics.TranslateTransform(-Width / 2f, -Height / 2f);

            Color color = Kind switch
            {
                AbyssStatusKind.Success => AbyssTheme.Green,
                AbyssStatusKind.Error => AbyssTheme.Red,
                AbyssStatusKind.Warning => AbyssTheme.Accent,
                _ => AbyssTheme.Blue,
            };
            Color bg = Kind switch
            {
                AbyssStatusKind.Success => Color.FromArgb(28, 63, 53),
                AbyssStatusKind.Error => Color.FromArgb(70, 38, 42),
                AbyssStatusKind.Warning => Color.FromArgb(68, 60, 30),
                _ => Color.FromArgb(32, 53, 76),
            };
            var circle = new RectangleF(2, 2, Width - 4, Height - 4);
            using (var brush = new SolidBrush(bg))
            {
                e.Graphics.FillEllipse(brush, circle);
            }
            using (var pen = new Pen(Color.FromArgb(120, color), 1.2f))
            {
                e.Graphics.DrawEllipse(pen, circle);
            }
            if (Kind == AbyssStatusKind.Success)
            {
                using var pen = new Pen(color, Math.Max(3f, Width * 0.065f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                float s = Width / 58f;
                e.Graphics.DrawLines(pen, new[] { new PointF(17f * s, 30f * s), new PointF(26f * s, 39f * s), new PointF(42f * s, 20f * s) });
            }
            else
            {
                using var font = AbyssTheme.Font(Width * 0.34f, FontStyle.Bold);
                string glyph = Kind == AbyssStatusKind.Error ? "!" : "i";
                TextRenderer.DrawText(e.Graphics, glyph, font, ClientRectangle, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
        finally
        {
            e.Graphics.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AbyssWindowButton : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };

    private bool _hover;

    private float _hoverAmount;

    public AbyssWindowButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(40, 34);
        Cursor = Cursors.Hand;
        _timer.Tick += (_, _) =>
        {
            float target = _hover && Enabled ? 1f : 0f;
            float next = _hoverAmount + (target - _hoverAmount) * 0.25f;
            if (Math.Abs(target - next) < 0.01f)
            {
                _hoverAmount = target;
                _timer.Stop();
            }
            else
            {
                _hoverAmount = next;
            }
            Invalidate();
        };
    }

    private void EnsureAnimation()
    {
        if (!_timer.Enabled)
        {
            _timer.Start();
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        EnsureAnimation();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        EnsureAnimation();
        base.OnMouseLeave(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        EnsureAnimation();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (_hoverAmount > 0.01f)
        {
            using GraphicsPath path = AbyssTheme.RoundedRectangle(new RectangleF(1, 1, Width - 2, Height - 2), 8f);
            using var brush = new SolidBrush(Color.FromArgb((int)(190 * _hoverAmount), 200, 64, 60));
            e.Graphics.FillPath(brush, path);
        }
        Color color = AbyssTheme.Lerp(AbyssTheme.Muted, Color.White, _hoverAmount);
        using var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float cx = Width / 2f, cy = Height / 2f, d = 5.2f;
        e.Graphics.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
        e.Graphics.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
