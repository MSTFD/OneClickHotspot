using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.Foundation.Metadata;

// WinForms suspends only the specified container, not its nested autosizing panels.
// Resume inside-out even when a layout or theme callback fails.
readonly struct LayoutBatch : IDisposable
{
    readonly Control outer, inner;
    // Parents before children; resumed in reverse.
    readonly List<Control> tree;

    public LayoutBatch(Control outer, Control inner = null)
    {
        this.outer = outer;
        this.inner = inner;
        tree = null;
        outer.SuspendLayout();
        inner?.SuspendLayout();
    }

    LayoutBatch(List<Control> tree)
    {
        outer = inner = null;
        this.tree = tree;
    }

    // The root and every nested container, so each lays out once as they resume.
    public static LayoutBatch Tree(Control root)
    {
        if (root == null) { return default; }
        var tree = new List<Control>();
        var pending = new Stack<Control>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var control = pending.Pop();
            tree.Add(control);
            control.SuspendLayout();
            for (int i = control.Controls.Count - 1; i >= 0; i--)
            {
                var child = control.Controls[i];
                if (child.Controls.Count > 0) { pending.Push(child); }
            }
        }
        return new LayoutBatch(tree);
    }

    public void Dispose()
    {
        if (tree != null)
        {
            // Deepest first, and every one even if a layout callback fails.
            Exception first = null;
            for (int i = tree.Count - 1; i >= 0; i--)
            {
                try { tree[i].ResumeLayout(true); }
                catch (Exception ex) { first ??= ex; }
            }
            if (first != null) { ExceptionDispatchInfo.Capture(first).Throw(); }
            return;
        }
        try { inner?.ResumeLayout(true); }
        finally { outer?.ResumeLayout(true); }
    }
}

// Content determines row heights; the window determines the available width. Spacing
// is on a 4 px grid.
static class UiLayout
{
    // Settings' Text size, 1 to 2.25, which WinForms' fonts don't follow by themselves.
    // Read before the fonts, which are made with it.
    internal static float Scale { get; } = TextScale();

    // Before the fonts below, which are made with it.
    static readonly bool HasVariableFont = DetectVariableFont();

    // Windows 11's type ramp: body, body strong and subtitle. Shared, so windows
    // opened again don't each make fonts.
    public static readonly Font Body = ScaledTypeface(10.5f, false, Scale);
    public static readonly Font Strong = ScaledTypeface(10.5f, true, Scale);
    public static readonly Font Title = ScaledTypeface(17, true, Scale);
    public static readonly Font Subtitle = ScaledTypeface(12, true, Scale);
    public static readonly Font Caption = ScaledTypeface(9.75f, false, Scale);

    internal static Font ScaledTypeface(float size, bool semibold, float scale) =>
        Typeface(size * scale, semibold);

    // The DPI of the screen at sign-in. GDI measures fonts in points with it, on every
    // monitor, so a window on another monitor needs fonts scaled by its DPI over this.
    internal static int SystemDpi { get; } = ReadSystemDpi();

    static int ReadSystemDpi()
    {
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) { return 96; }
        try
        {
            int dpi = GetDeviceCaps(dc, 90); // LOGPIXELSY
            return dpi <= 0 ? 96 : Math.Max(48, dpi);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    // The DPI of the monitor the window is on; Windows 10 1607 and later can say.
    internal static int WindowDpi(IntPtr handle)
    {
        if (handle == IntPtr.Zero) { return SystemDpi; }
        try
        {
            int dpi = (int)GetDpiForWindow(handle);
            return dpi == 0 ? SystemDpi : dpi;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException ||
            ex is DllNotFoundException)
        {
            return SystemDpi;
        }
    }

    internal static int ScalePixels(int pixelsAt96, int dpi) =>
        (int)Math.Round(pixelsAt96 * dpi / 96.0);

    // A tray icon's size at the DPI, at least 32 so it stays sharp when Windows shrinks it.
    internal static int SmallIconSize(int dpi)
    {
        int size;
        try
        {
            size = GetSystemMetricsForDpi(49, (uint)dpi); // SM_CXSMICON
        }
        catch (EntryPointNotFoundException)
        {
            size = SystemInformation.SmallIconSize.Width;
        }
        return Math.Max(32, size);
    }

    // The type ramp at one DPI. The shared one is the system DPI's, so a single monitor
    // makes no more fonts; another DPI's set is the window's own, to dispose.
    internal sealed class FontSet : IDisposable
    {
        public static readonly FontSet Shared = new FontSet(UiLayout.Body, UiLayout.Strong,
            UiLayout.Title, UiLayout.Subtitle, UiLayout.Caption, SystemDpi, false);

        public Font Body { get; }
        public Font Strong { get; }
        public Font Title { get; }
        public Font Subtitle { get; }
        public Font Caption { get; }
        public int Dpi { get; }
        public bool OwnsFonts { get; }

        internal FontSet(Font body, Font strong, Font title, Font subtitle, Font caption,
            int dpi, bool ownsFonts)
        {
            Body = body;
            Strong = strong;
            Title = title;
            Subtitle = subtitle;
            Caption = caption;
            Dpi = dpi;
            OwnsFonts = ownsFonts;
        }

        public static FontSet ForDpi(int dpi)
        {
            if (dpi == SystemDpi) { return Shared; }
            float scale = UiLayout.Scale * ((float)dpi / SystemDpi);
            return new FontSet(ScaledTypeface(10.5f, false, scale),
                ScaledTypeface(10.5f, true, scale), ScaledTypeface(17, true, scale),
                ScaledTypeface(12, true, scale), ScaledTypeface(9.75f, false, scale), dpi, true);
        }

        // The font of this set that matches one of the other's, or null.
        internal Font Match(Font font, FontSet other) =>
            ReferenceEquals(font, other.Body) ? Body :
            ReferenceEquals(font, other.Strong) ? Strong :
            ReferenceEquals(font, other.Title) ? Title :
            ReferenceEquals(font, other.Subtitle) ? Subtitle :
            ReferenceEquals(font, other.Caption) ? Caption : null;

        public void Dispose()
        {
            if (!OwnsFonts) { return; }
            Body.Dispose();
            Strong.Dispose();
            Title.Dispose();
            Subtitle.Dispose();
            Caption.Dispose();
        }
    }

    static float TextScale()
    {
        try
        {
            if (ApiInformation.IsTypePresent("Windows.UI.ViewManagement.UISettings"))
            {
                return Math.Max(1, Math.Min(2.25f, (float)TextScaleFactor()));
            }
        }
        catch (Exception)
        {
            // The usual size where Windows can't say.
        }
        return 1;
    }

    // Kept apart, so a WinRT type that can't load fails here, inside the try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double TextScaleFactor() =>
        new Windows.UI.ViewManagement.UISettings().TextScaleFactor;

    // GDI+ substitutes another family for one that isn't installed.
    static bool DetectVariableFont()
    {
        foreach (string name in new[] { "Segoe UI Variable Text", "Segoe UI Variable Text Semibold" })
        {
            using (var font = new Font(name, 10))
            {
                if (!font.Name.StartsWith("Segoe UI Variable", StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // Segoe UI Variable, or Segoe UI on Windows 10, which hasn't got it.
    public static Font Typeface(float size, bool semibold) => HasVariableFont ?
        new Font("Segoe UI Variable Text" + (semibold ? " Semibold" : ""), size) :
        new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", size);

    public static TableLayoutPanel Column(bool card = false)
    {
        TableLayoutPanel table = card ? new Card() : new TableLayoutPanel();
        table.AutoSize = true;
        table.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        table.Dock = DockStyle.Top;
        table.ColumnCount = 1;
        table.Margin = Padding.Empty;
        table.GrowStyle = TableLayoutPanelGrowStyle.AddRows;
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    public static Label Heading(string text, string icon)
    {
        var label = new HeadingLabel { Font = Subtitle };
        Text(label, text);
        label.Margin = new Padding(0, 0, 0, 10);
        label.Paint += (s, e) => Artwork.Glyph(e.Graphics, icon, Theme.Ink,
            new Rectangle(0, 0, label.Padding.Left * 3 / 4, label.Height));
        return label;
    }

    public static void Text(Label label, string text)
    {
        label.Text = text;
        label.AutoSize = true;
        label.Dock = DockStyle.Fill;
        label.Margin = Padding.Empty;
    }

    public static TableLayoutPanel Field(string caption, Control input)
    {
        var field = Column();
        var label = new Label();
        Text(label, caption);
        label.Font = Strong;
        label.Margin = new Padding(0, 0, 0, 3);
        input.AccessibleName = caption.Replace("&", "");
        input.Margin = Padding.Empty;
        input.AutoSize = true;
        if (input is TextBox edit)
        {
            // Keep the native edit (including its caret, IME, selection and password
            // support). The surrounding panel provides the inset and focus outline.
            edit.BorderStyle = BorderStyle.None;
            edit.Dock = DockStyle.Top;
            var frame = new EditFrame();
            frame.Controls.Add(edit);
            input = frame;
        }
        input.Dock = DockStyle.Top;
        input.Margin = new Padding(0, 0, 0, 6);
        field.Controls.Add(label);
        field.Controls.Add(input);
        return field;
    }

    public static void Button(Button button, string text, int width = 112)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(width, 32);
        button.Padding = new Padding(10, 1, 10, 1);
        button.Margin = Padding.Empty;
        button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        button.FlatStyle = button is ActionButton ? FlatStyle.Flat : FlatStyle.System;
    }

    public static void FitToScreen(Form form)
    {
        var area = Screen.FromControl(form).WorkingArea;
        form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, area.Width),
            Math.Min(form.MinimumSize.Height, area.Height));
        form.Size = new Size(Math.Min(form.Width, area.Width), Math.Min(form.Height, area.Height));
        form.Location = new Point(area.Left + (area.Width - form.Width) / 2,
            area.Top + (area.Height - form.Height) / 2);
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")]
    static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")]
    static extern int GetSystemMetricsForDpi(int index, uint dpi);
}

// A heading's glyph sits in its left padding, which follows the font, so the glyph keeps
// clear of the text at every DPI. Set again after scaling, which would compound it.
sealed class HeadingLabel : Label
{
    protected override void OnFontChanged(EventArgs e)
    {
        FitPadding();
        base.OnFontChanged(e);
    }

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        FitPadding();
    }

    // 28 px at 96 DPI for the subtitle font.
    void FitPadding()
    {
        int left = (int)Math.Round(28 * UiLayout.SystemDpi / 96.0 * Font.SizeInPoints /
            (12 * UiLayout.Scale));
        if (Padding.Left != left) { Padding = new Padding(left, 0, 0, 0); }
    }
}

// Per-Monitor V2 without an EXE.config, which the portable app hasn't got: WinForms on
// .NET Framework then leaves WM_DPICHANGED alone, so the form rescales itself.
class DpiForm : Form
{
    const int WM_DPICHANGED = 0x02E0;

    internal int CurrentDpi { get; private set; } = UiLayout.SystemDpi;
    internal UiLayout.FontSet Fonts { get; private set; } = UiLayout.FontSet.Shared;
    internal Action<int> Rescaled;
    // While fonts change and controls scale; listeners leave sizing to AfterDpiScale.
    protected bool IsScalingDpi { get; private set; }
    // The minimum size at 96 DPI; Empty for none.
    protected internal Size LogicalMinimumSize { get; set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dpi = UiLayout.WindowDpi(Handle);
        if (dpi != CurrentDpi) { ApplyDpi(dpi, null); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_DPICHANGED)
        {
            int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
            Rectangle? suggested = null;
            if (m.LParam != IntPtr.Zero)
            {
                var r = Marshal.PtrToStructure<RECT>(m.LParam);
                suggested = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            }
            ApplyDpi(newDpi, suggested);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    protected virtual LayoutBatch PauseDpiLayout() => LayoutBatch.Tree(this);

    internal void ApplyDpi(int newDpi, Rectangle? suggestedBounds)
    {
        if (IsDisposed || newDpi < 48 || newDpi > 480 || newDpi == CurrentDpi) { return; }
        float ratio = (float)newDpi / CurrentDpi;
        var nextFonts = UiLayout.FontSet.ForDpi(newDpi);
        var previousFonts = Fonts;
        var previousMinimum = MinimumSize;
        try
        {
            using var layout = PauseDpiLayout();
            AutoScaleMode = AutoScaleMode.None;
            // Cleared, so a minimum at the old DPI can't hold the window large while it shrinks.
            MinimumSize = Size.Empty;
            IsScalingDpi = true;
            BeforeDpiScale(newDpi);
            ChangeFonts(previousFonts, nextFonts);
            Scale(new SizeF(ratio, ratio));
            CurrentDpi = newDpi;
            Fonts = nextFonts;
            MinimumSize = LogicalMinimumSize == Size.Empty ? Size.Empty :
                new Size(UiLayout.ScalePixels(LogicalMinimumSize.Width, newDpi),
                    UiLayout.ScalePixels(LogicalMinimumSize.Height, newDpi));
            IsScalingDpi = false;
            AfterDpiScale(newDpi);
            Rescaled?.Invoke(newDpi);
        }
        finally
        {
            IsScalingDpi = false;
            if (ReferenceEquals(Fonts, nextFonts)) { previousFonts.Dispose(); }
            else
            {
                // A FontChanged or SizeChanged listener interrupted the swap.
                // A control may already reference a font from the new set.
                ChangeFonts(nextFonts, previousFonts);
                MinimumSize = previousMinimum;
                nextFonts.Dispose();
            }
        }
        if (suggestedBounds.HasValue && IsHandleCreated)
        {
            var r = suggestedBounds.Value;
            SetWindowPos(Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
                0x0004 | 0x0010); // SWP_NOZORDER | SWP_NOACTIVATE
        }
    }

    // Each control with a font of the old set gets the new set's. One inheriting its
    // parent's font is left to follow it.
    static void RemapFonts(Control parent, UiLayout.FontSet previous, UiLayout.FontSet next)
    {
        foreach (Control child in parent.Controls)
        {
            var font = child.Font;
            if (!ReferenceEquals(font, parent.Font))
            {
                var replacement = next.Match(font, previous);
                if (replacement != null) { child.Font = replacement; }
            }
            RemapFonts(child, previous, next);
        }
    }

    // Before scaling, with layout suspended and the minimum size cleared.
    protected virtual void BeforeDpiScale(int newDpi) { }

    void ChangeFonts(UiLayout.FontSet previous, UiLayout.FontSet next)
    {
        RemapFonts(this, previous, next);
        Font = next.Body;
        // Explicit fonts equal to their parent's become distinguishable after the parent changes.
        RemapFonts(this, previous, next);
    }

    // After scaling, before layout resumes: sizes that must be exact at the new DPI.
    protected virtual void AfterDpiScale(int newDpi) { }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { Fonts.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width,
        int height, uint flags);
}
