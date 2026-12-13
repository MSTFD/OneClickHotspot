using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// Draw the chrome around native controls. Sizes come from the scaled controls
// and fonts, so the same geometry works for startup DPI and offscreen layout.
static class Artwork
{
    public const string Settings = "\uE713", Devices = "\uE772", Power = "\uE7E8",
        Diagnose = "\uE90F", Save = "\uE74E", Refresh = "\uE72C";

    // The icon font at the pixel size last drawn, as Theme.Mark keeps its own.
    static readonly object glyphLock = new object();
    static Font glyphFont;
    static int glyphSize;

    public static void Glyph(Graphics g, string glyph, Color color, Rectangle area)
    {
        int size = Math.Max(1, area.Width - 2);
        lock (glyphLock)
        {
            if (glyphFont == null || glyphSize != size)
            {
                glyphFont?.Dispose();
                glyphFont = null;
                glyphSize = 0;
                glyphFont = new Font("Segoe MDL2 Assets", size, GraphicsUnit.Pixel);
                glyphSize = size;
            }
            TextRenderer.DrawText(g, glyph, glyphFont, area, color, TextFormatFlags.NoPadding |
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    internal static void Reset()
    {
        lock (glyphLock)
        {
            glyphFont?.Dispose();
            glyphFont = null;
            glyphSize = 0;
        }
    }

    public static void Box(Graphics g, Rectangle bounds, Color fill, Color stroke, int radius,
        float width = 1)
    {
        if (bounds.Width < 2 || bounds.Height < 2) { return; }
        var rect = new RectangleF(bounds.Left + width / 2, bounds.Top + width / 2,
            bounds.Width - width, bounds.Height - width);
        float d = Math.Min(2 * radius, Math.Min(rect.Width, rect.Height));
        if (d < 1) { return; }
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (var path = new GraphicsPath())
        using (var brush = new SolidBrush(fill))
        using (var pen = new Pen(stroke, width))
        {
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        g.Restore(state);
    }

    // A lock inside scan corners, drawn without any network data.
    public static void PrivateCode(Graphics g, Rectangle bounds)
    {
        int size = Math.Min(bounds.Width, bounds.Height);
        if (size < 12) { return; }
        var state = g.Save();
        g.Clear(Theme.Surface);
        g.TranslateTransform(bounds.Width / 2f, bounds.Height / 2f);
        g.ScaleTransform(size / 204f, size / 204f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var ink = Theme.Ink;
        using (var pen = new Pen(ink, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var wash = new SolidBrush(Theme.HighContrast ? Theme.Surface :
            Theme.Blend(ink, Theme.Surface, .09f)))
        {
            g.FillEllipse(wash, -57, -57, 114, 114);
            for (int side = 0; side < 4; side++)
            {
                g.DrawLine(pen, -68, -48, -68, -60);
                g.DrawArc(pen, -68, -68, 16, 16, 180, 90);
                g.DrawLine(pen, -60, -68, -48, -68);
                g.RotateTransform(90);
            }
            g.DrawArc(pen, -14, -29, 28, 28, 180, 180);
            g.DrawLine(pen, -14, -15, -14, -6);
            g.DrawLine(pen, 14, -15, 14, -6);
            Box(g, new Rectangle(-24, -8, 48, 36), ink, ink, 7);
            using (var key = new SolidBrush(Theme.Surface))
            {
                g.FillEllipse(key, -5, 3, 10, 10);
                g.FillRectangle(key, -2, 10, 4, 8);
            }
        }
        g.Restore(state);
    }

    // A transmitter with two rings of radio waves. Also used in the tray,
    // where it must remain recognizable at just 16 physical pixels, and where the shape
    // tells the states apart without color: waves when on, "!" for a problem, and one
    // hollow ring otherwise.
    public static void Beacon(Graphics g, Rectangle bounds, Color fill, Color ink,
        HotspotStatus state = HotspotStatus.On)
    {
        var saved = g.Save();
        float size = Math.Min(bounds.Width, bounds.Height);
        g.TranslateTransform(bounds.Left + bounds.Width / 2f, bounds.Top + bounds.Height / 2f);
        g.ScaleTransform(size / 48, size / 48);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var disc = new SolidBrush(fill))
        using (var dot = new SolidBrush(ink))
        using (var line = new Pen(ink, 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.FillEllipse(disc, -23, -23, 46, 46);
            if (state == HotspotStatus.On)
            {
                g.FillEllipse(dot, -4, -4, 8, 8);
                for (int r = 9; r <= 15; r += 6)
                {
                    g.DrawArc(line, -r, -r, r * 2, r * 2, -46, 92);
                    g.DrawArc(line, -r, -r, r * 2, r * 2, 134, 92);
                }
            }
            else if (state == HotspotStatus.Error)
            {
                g.FillRectangle(dot, -4, -16, 8, 20);
                g.FillEllipse(dot, -5, 8, 10, 10);
            }
            else
            {
                line.Width = 6;
                g.DrawEllipse(line, -11, -11, 22, 22);
            }
        }
        g.Restore(saved);
    }
}

sealed class Card : TableLayoutPanel
{
    public Card()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Parent == null || Theme.HighContrast)
        {
            base.OnPaintBackground(e);
            if (Theme.HighContrast)
            {
                // The colors match the window's, so only a border sets the card apart.
                e.Graphics.DrawRectangle(SystemPens.WindowFrame, 0, 0, Width - 1, Height - 1);
            }
            return;
        }
        e.Graphics.Clear(Parent.BackColor);
        Artwork.Box(e.Graphics, ClientRectangle, BackColor,
            Theme.Blend(ForeColor, BackColor, Theme.Dark ? .12f : .10f), Font.Height / 2);
    }
}

sealed class BannerLabel : Label
{
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent.BackColor);
        Artwork.Box(e.Graphics, ClientRectangle, BackColor,
            Theme.Blend(ForeColor, BackColor, .10f), Font.Height / 2);
    }
}

sealed class EditFrame : Panel
{
    public EditFrame()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10, 7, 10, 7);
    }

    protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
    protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        bool focus = ContainsFocus;
        Artwork.Box(e.Graphics, ClientRectangle, Theme.Field, Theme.Outline(focus),
            Font.Height / 3, focus ? 2 : 1);
    }
}

// Only the closed face of the drop-down is painted here. Its popup, selection,
// type-ahead and accessibility remain those of a WinForms DropDownList.
sealed class ChoiceBox : ComboBox
{
    readonly PointF[] chevron = new PointF[3];

    public ChoiceBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = Font.Height + 6;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer, true);
        Restyle();
    }

    public void Restyle()
    {
        SetStyle(ControlStyles.UserPaint, !Theme.HighContrast);
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        ItemHeight = Font.Height + Font.Height / 3;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index >= 0 && e.Index < Items.Count)
        {
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, e.Bounds,
                e.ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
        e.DrawFocusRectangle();
        base.OnDrawItem(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent.BackColor);
        var ink = Enabled ? ForeColor : Theme.Disabled;
        int unit = Font.Height;
        Artwork.Box(g, ClientRectangle, Theme.Field, Theme.Outline(Focused),
            unit / 3, Focused ? 2 : 1);
        var area = new Rectangle(unit / 2, 0, Math.Max(0, Width - 2 * unit), Height);
        TextRenderer.DrawText(g, Text, Font, area, ink, TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
            TextFormatFlags.EndEllipsis);
        float x = Width - .86f * unit, y = Height / 2f, r = .23f * unit;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(ink, unit / 12f) { LineJoin = LineJoin.Round })
        {
            chevron[0] = new PointF(x - r, y - r / 2);
            chevron[1] = new PointF(x, y + r / 2);
            chevron[2] = new PointF(x + r, y - r / 2);
            g.DrawLines(pen, chevron);
        }
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

// Keep Button's access keys, AcceptButton, default action, focus and automation.
// Windows draws the entire button in high contrast, and all UAC shield buttons.
sealed class ActionButton : Button
{
    readonly string glyph;
    bool hot, pressed;
    public bool Primary { get; }

    public ActionButton(string glyph = null, bool primary = false)
    {
        this.glyph = glyph;
        Primary = primary;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        DoubleBuffered = true;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var size = base.GetPreferredSize(proposedSize);
        if (FlatStyle == FlatStyle.System) { return size; }
        int width = TextRenderer.MeasureText(Text, Font).Width +
            (glyph != null ? Font.Height * 5 / 2 : Font.Height);
        return new Size(Math.Max(size.Width, width), size.Height);
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        pressed = e.Button == MouseButtons.Left;
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; base.OnMouseUp(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) { pressed = true; }
        base.OnKeyDown(e);
    }
    protected override void OnKeyUp(KeyEventArgs e) { pressed = false; base.OnKeyUp(e); }
    protected override void OnLostFocus(EventArgs e) { pressed = false; base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Theme.HighContrast) { base.OnPaint(e); return; }
        var g = e.Graphics;
        var fill = Primary && Enabled ? BackColor : Theme.Field;
        var text = Enabled ? ForeColor : Theme.Disabled;
        if (Enabled && (hot || pressed))
        {
            fill = Theme.Blend(text, fill, pressed ? .17f : .08f);
        }
        g.Clear(Parent is ResultList ? Theme.Surface : Parent.BackColor);
        Artwork.Box(g, ClientRectangle, fill, Primary && Enabled ? fill : Theme.Border,
            Font.Height / 3);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        if (!UseMnemonic) { flags |= TextFormatFlags.NoPrefix; }
        else if (!ShowKeyboardCues) { flags |= TextFormatFlags.HidePrefix; }
        var area = ClientRectangle;
        if (glyph != null)
        {
            int gap = Font.Height * 4 / 3;
            int x = (Width - TextRenderer.MeasureText(g, Text, Font).Width - gap) / 2;
            Artwork.Glyph(g, glyph, text, new Rectangle(x, 0, Font.Height, Height));
            area.X += gap;
            area.Width -= gap;
        }
        TextRenderer.DrawText(g, Text, Font, area, text, flags);
        if (Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4),
                text, fill);
        }
    }
}
